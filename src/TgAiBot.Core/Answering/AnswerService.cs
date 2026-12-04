using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Ai;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.KnowledgeBase;
using TgAiBot.Core.Text;

namespace TgAiBot.Core.Answering;

/// <summary>
/// The answer pipeline:
/// 1. the question is split into parts and each part is searched separately;
/// 2. when no part has relevant fragments the canonical «no information» reply is returned and the model is NOT called;
/// 3. otherwise the numbered fragments go to the model with strict rules;
/// 4. the answer is verified (citations, numbers, links); a rejected answer, a failed or unconfigured model
///    falls back to the fragments shown verbatim — the bot never answers from outside the documents;
/// 5. parts without information get the canonical reply; sources are listed; good answers are cached.
/// </summary>
public sealed partial class AnswerService(
    IKnowledgeBaseProvider knowledgeBase,
    IRetriever retriever,
    IAiService ai,
    IMemoryCache cache,
    IOptions<SearchOptions> searchOptions,
    IOptions<AnsweringOptions> answeringOptions,
    ILogger<AnswerService> logger) : IAnswerService
{
    private readonly SearchOptions _search = searchOptions.Value;
    private readonly AnsweringOptions _answering = answeringOptions.Value;

    public async Task<AnswerResult> AnswerAsync(string question, CancellationToken cancellationToken)
    {
        question = (question ?? string.Empty).Trim();
        if (question.Length == 0)
        {
            return new AnswerResult(AnswerTexts.EmptyQuestion, AnswerKind.InvalidQuestion);
        }

        if (question.Length > _answering.MaxQuestionLength)
        {
            return new AnswerResult(AnswerTexts.TooLong(_answering.MaxQuestionLength), AnswerKind.InvalidQuestion);
        }

        if (!knowledgeBase.IsReady)
        {
            return new AnswerResult(AnswerTexts.NotReady, AnswerKind.NotReady);
        }

        var parts = new List<RetrievalResult>();
        foreach (var part in QuestionSplitter.Split(question, _search.MaxQuestionParts))
        {
            parts.Add(await retriever.RetrieveAsync(part, cancellationToken).ConfigureAwait(false));
        }

        LogRetrieval(logger, parts.Count, parts.Count(p => p.IsRelevant), parts.Max(p => p.BestCoverage));
        if (parts.All(p => !p.IsRelevant))
        {
            return new AnswerResult(AnswerTexts.NoInformation + ".", AnswerKind.NoInformation);
        }

        var fragments = ContextBuilder.Build(parts, _search);
        var missingParts = parts.Where(p => !p.IsRelevant).Select(p => p.Question).ToList();

        if (!ai.IsConfigured)
        {
            return Fallback(AnswerTexts.NotConfigured, fragments, missingParts);
        }

        var cacheKey = CacheKey(question);
        if (_answering.CacheEnabled && cache.TryGetValue(cacheKey, out string? cached) && cached is not null)
        {
            return new AnswerResult(cached, AnswerKind.Generated, FromCache: true);
        }

        AiCompletion completion;
        try
        {
            completion = await ai.CompleteAsync(PromptBuilder.Build(question, parts, fragments), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AiServiceException ex)
        {
            LogModelFailed(logger, ex.Kind, ex.Message);
            return Fallback(AnswerTexts.ModelUnavailable, fragments, missingParts);
        }

        var grounding = GroundingValidator.Validate(completion.Text, fragments, question, _answering.RequireCitations);
        if (!grounding.IsValid)
        {
            LogRejected(logger, grounding.Reason ?? "unknown");
            return Fallback(AnswerTexts.AnswerRejected, fragments, missingParts);
        }

        var text = grounding.Text;
        if (missingParts.Count > 0 && !text.Contains(AnswerTexts.NoInformation, StringComparison.OrdinalIgnoreCase))
        {
            var builder = new StringBuilder(text);
            foreach (var part in missingParts)
            {
                builder.AppendLine().AppendLine().Append('«').Append(part).Append("»: ").Append(AnswerTexts.NoInformation).Append('.');
            }

            text = builder.ToString();
        }

        var answer = AnswerComposer.Compose(text, fragments);
        if (_answering.CacheEnabled)
        {
            cache.Set(cacheKey, answer, TimeSpan.FromMinutes(_answering.CacheTtlMinutes));
        }

        return new AnswerResult(answer, AnswerKind.Generated);
    }

    private AnswerResult Fallback(string header, IReadOnlyList<ContextFragment> fragments, IReadOnlyList<string> missingParts)
    {
        if (!_answering.FallbackToFragments)
        {
            return new AnswerResult(AnswerTexts.NoInformation + ".", AnswerKind.NoInformation);
        }

        var text = AnswerComposer.ComposeFragments(
            header, fragments, _answering.MaxFallbackFragments, _answering.FallbackFragmentChars, missingParts);
        return new AnswerResult(text, AnswerKind.Fragments);
    }

    private string CacheKey(string question) =>
        string.Join('|', "answer", knowledgeBase.Current.Version, PromptBuilder.Version, ai.ModelId,
            string.Join(' ', TextAnalyzer.Analyze(question).Where(t => !t.IsStopWord).Select(t => t.Stem)));

    [LoggerMessage(Level = LogLevel.Information, Message = "Retrieval: {Parts} part(s), {Relevant} relevant, best coverage {Coverage:F2}")]
    private static partial void LogRetrieval(ILogger logger, int parts, int relevant, double coverage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Language model call failed ({Kind}): {Reason}")]
    private static partial void LogModelFailed(ILogger logger, AiErrorKind kind, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Model answer rejected by verification: {Reason}")]
    private static partial void LogRejected(ILogger logger, string reason);
}
