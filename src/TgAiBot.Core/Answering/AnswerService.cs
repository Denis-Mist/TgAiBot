using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Ai;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.KnowledgeBase;
using TgAiBot.Core.State;
using TgAiBot.Core.Text;

namespace TgAiBot.Core.Answering;

/// <summary>
/// The answer pipeline. Two modes (switched by an administrator, stored in <see cref="IBotState"/>):
/// <list type="bullet">
/// <item><b>Full</b> (default): the whole knowledge base — numbered fragments with their sources — is the stable system
/// message and the question goes to the model directly. If the base grows beyond <c>MaxFullContextChars</c>,
/// only locally found fragments are sent (hybrid fallback).</item>
/// <item><b>Economy</b> («Экономия ИИ»): local search with a relevance threshold first; nothing relevant — canonical
/// «no information» reply without calling the model; otherwise only the relevant fragments are sent.</item>
/// </list>
/// In both modes the answer is verified (citations, numbers, e-mails, links); an unverified answer, a failed or
/// unconfigured model falls back to fragments shown verbatim. Sources are listed; verified answers are cached.
/// </summary>
public sealed partial class AnswerService(
    IKnowledgeBaseProvider knowledgeBase,
    IRetriever retriever,
    IAiService ai,
    IMemoryCache cache,
    IBotState state,
    IAdminAlerts alerts,
    IOptions<SearchOptions> searchOptions,
    IOptions<AnsweringOptions> answeringOptions,
    IOptions<YandexAiOptions> aiOptions,
    ILogger<AnswerService> logger) : IAnswerService
{
    private readonly SearchOptions _search = searchOptions.Value;
    private readonly AnsweringOptions _answering = answeringOptions.Value;
    private (string Version, IReadOnlyList<ContextFragment> Fragments, string Prompt)? _full;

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

        if (knowledgeBase.Current.Chunks.Count == 0)
        {
            return new AnswerResult(AnswerTexts.KnowledgeBaseEmpty, AnswerKind.KnowledgeBaseEmpty);
        }

        await state.RecordQuestionAsync(cancellationToken).ConfigureAwait(false);
        var mode = await state.GetModeAsync(cancellationToken).ConfigureAwait(false);
        var full = mode == AnswerMode.Full ? FullContext() : null;
        if (mode == AnswerMode.Full && full is null)
        {
            LogFullContextTooLarge(logger, _answering.MaxFullContextChars);
        }

        if (full is not null && ai.IsConfigured)
        {
            return await AnswerWithFullContextAsync(question, full.Value, cancellationToken).ConfigureAwait(false);
        }

        return await AnswerWithSearchAsync(question, mode, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AnswerResult> AnswerWithFullContextAsync(
        string question, (IReadOnlyList<ContextFragment> Fragments, string Prompt) full, CancellationToken cancellationToken)
    {
        var cacheKey = CacheKey(AnswerMode.Full, question);
        if (TryGetCached(cacheKey) is { } cached)
        {
            return cached;
        }

        var completion = await CallModelAsync(PromptBuilder.BuildFull(question, full.Prompt), cancellationToken).ConfigureAwait(false);
        if (completion.Error is { } error)
        {
            return await FallbackAfterSearchAsync(question, HeaderFor(error), cancellationToken).ConfigureAwait(false);
        }

        var grounding = GroundingValidator.Validate(completion.Text!, full.Fragments, question, _answering.RequireCitations);
        if (!grounding.IsValid)
        {
            LogRejected(logger, grounding.Reason ?? "unknown");
            return await FallbackAfterSearchAsync(question, AnswerTexts.AnswerRejected, cancellationToken).ConfigureAwait(false);
        }

        return Store(cacheKey, AnswerComposer.Compose(grounding.Text, full.Fragments));
    }

    private async Task<AnswerResult> AnswerWithSearchAsync(string question, AnswerMode mode, CancellationToken cancellationToken)
    {
        var parts = await RetrieveAsync(question, cancellationToken).ConfigureAwait(false);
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

        var cacheKey = CacheKey(mode, question);
        if (TryGetCached(cacheKey) is { } cached)
        {
            return cached;
        }

        var completion = await CallModelAsync(PromptBuilder.Build(question, parts, fragments), cancellationToken).ConfigureAwait(false);
        if (completion.Error is { } error)
        {
            return Fallback(HeaderFor(error), fragments, missingParts);
        }

        var grounding = GroundingValidator.Validate(completion.Text!, fragments, question, _answering.RequireCitations);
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

        return Store(cacheKey, AnswerComposer.Compose(text, fragments));
    }

    /// <summary>When the model cannot be used in the default mode, show what local search finds (or the canonical reply).</summary>
    private async Task<AnswerResult> FallbackAfterSearchAsync(string question, string header, CancellationToken cancellationToken)
    {
        var parts = await RetrieveAsync(question, cancellationToken).ConfigureAwait(false);
        if (parts.All(p => !p.IsRelevant))
        {
            return new AnswerResult(AnswerTexts.NoInformation + ".", AnswerKind.NoInformation);
        }

        return Fallback(header, ContextBuilder.Build(parts, _search), [.. parts.Where(p => !p.IsRelevant).Select(p => p.Question)]);
    }

    private async Task<List<RetrievalResult>> RetrieveAsync(string question, CancellationToken cancellationToken)
    {
        var parts = new List<RetrievalResult>();
        foreach (var part in QuestionSplitter.Split(question, _search.MaxQuestionParts))
        {
            parts.Add(await retriever.RetrieveAsync(part, cancellationToken).ConfigureAwait(false));
        }

        LogRetrieval(logger, parts.Count, parts.Count(p => p.IsRelevant), parts.Max(p => p.BestCoverage));
        return parts;
    }

    private async Task<(string? Text, AiErrorKind? Error)> CallModelAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken)
    {
        try
        {
            var completion = await ai.CompleteAsync(messages, cancellationToken).ConfigureAwait(false);
            var cost = aiOptions.Value.EstimateCostRub(completion.PromptTokens, completion.CompletionTokens);
            await state.RecordAiCallAsync(completion.PromptTokens, completion.CompletionTokens, cost, failed: false, cancellationToken)
                .ConfigureAwait(false);
            return (completion.Text, null);
        }
        catch (AiServiceException ex)
        {
            LogModelFailed(logger, ex.Kind, ex.Message);
            await state.RecordAiCallAsync(null, null, 0, failed: true, cancellationToken).ConfigureAwait(false);
            if (ex.Kind is AiErrorKind.PaymentRequired or AiErrorKind.Unauthorized)
            {
                await alerts.AlertAsync(
                    "ai-" + ex.Kind,
                    ex.Kind == AiErrorKind.PaymentRequired
                        ? "⚠️ Yandex AI Studio отклоняет запросы из-за оплаты или квоты. Проверьте баланс платёжного аккаунта. Пока бот отвечает фрагментами документов."
                        : "⚠️ Yandex AI Studio отклоняет API-ключ (401/403). Проверьте YANDEX_API_KEY, YANDEX_FOLDER_ID и роль ai.languageModels.user.",
                    cancellationToken).ConfigureAwait(false);
            }

            return (null, ex.Kind);
        }
    }

    private static string HeaderFor(AiErrorKind error) => error switch
    {
        AiErrorKind.NotConfigured => AnswerTexts.NotConfigured,
        AiErrorKind.PaymentRequired or AiErrorKind.Unauthorized => AnswerTexts.ModelPaymentProblem,
        _ => AnswerTexts.ModelUnavailable,
    };

    /// <summary>All fragments of the knowledge base (built once per index version), or null when they exceed the limit.</summary>
    private (IReadOnlyList<ContextFragment> Fragments, string Prompt)? FullContext()
    {
        var index = knowledgeBase.Current;
        var full = _full;
        if (full is null || full.Value.Version != index.Version)
        {
            var fragments = index.Chunks.Select((c, i) => new ContextFragment(i + 1, c.Chunk)).ToList();
            full = (index.Version, fragments, PromptBuilder.BuildKnowledgeSystemPrompt(fragments));
            _full = full;
        }

        return full.Value.Fragments.Sum(f => f.Chunk.Text.Length) > _answering.MaxFullContextChars
            ? null
            : (full.Value.Fragments, full.Value.Prompt);
    }

    private AnswerResult? TryGetCached(string key) =>
        _answering.CacheEnabled && cache.TryGetValue(key, out string? cached) && cached is not null
            ? new AnswerResult(cached, AnswerKind.Generated, FromCache: true)
            : null;

    private AnswerResult Store(string key, string answer)
    {
        if (_answering.CacheEnabled)
        {
            cache.Set(key, answer, TimeSpan.FromMinutes(_answering.CacheTtlMinutes));
        }

        return new AnswerResult(answer, AnswerKind.Generated);
    }

    private AnswerResult Fallback(string header, IReadOnlyList<ContextFragment> fragments, IReadOnlyList<string> missingParts)
    {
        if (!_answering.FallbackToFragments || fragments.Count == 0)
        {
            return new AnswerResult(AnswerTexts.NoInformation + ".", AnswerKind.NoInformation);
        }

        var text = AnswerComposer.ComposeFragments(
            header, fragments, _answering.MaxFallbackFragments, _answering.FallbackFragmentChars, missingParts);
        return new AnswerResult(text, AnswerKind.Fragments);
    }

    private string CacheKey(AnswerMode mode, string question) =>
        string.Join('|', "answer", mode, knowledgeBase.Current.Version, PromptBuilder.Version, ai.ModelId,
            string.Join(' ', TextAnalyzer.Analyze(question).Where(t => !t.IsStopWord).Select(t => t.Stem)));

    [LoggerMessage(Level = LogLevel.Information, Message = "Retrieval: {Parts} part(s), {Relevant} relevant, best coverage {Coverage:F2}")]
    private static partial void LogRetrieval(ILogger logger, int parts, int relevant, double coverage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Language model call failed ({Kind}): {Reason}")]
    private static partial void LogModelFailed(ILogger logger, AiErrorKind kind, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Model answer rejected by verification: {Reason}")]
    private static partial void LogRejected(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Knowledge base exceeds {Limit} characters; sending only found fragments")]
    private static partial void LogFullContextTooLarge(ILogger logger, int limit);
}
