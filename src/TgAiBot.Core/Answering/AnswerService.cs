using System.Diagnostics;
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
/// <item><b>Economy</b> («Экономия ИИ»): local search with a relevance threshold first; only the relevant fragments
/// are sent. If nothing is relevant and <c>Search:EconomyFallbackToFull</c> is on (the default), the question is
/// retried with the whole knowledge base (same as full mode). Otherwise the canonical «no information» reply is
/// returned without calling the model.</item>
/// </list>
/// In both modes the answer is verified (citations, numbers, e-mails, links); an unverified answer, a failed or
/// unconfigured model falls back to fragments shown verbatim. Sources are kept for the admin service info; verified answers are cached.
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

    public async Task<AnswerResult> AnswerAsync(string question, CancellationToken cancellationToken, AnswerMode? mode = null)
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

        var started = Stopwatch.GetTimestamp();
        await state.RecordQuestionAsync(cancellationToken).ConfigureAwait(false);
        var selectedMode = mode ?? await state.GetModeAsync(cancellationToken).ConfigureAwait(false);
        var trace = new AnswerTrace
        {
            Mode = selectedMode,
            Model = ai.IsConfigured ? ai.ModelId : null,
            FragmentsTotal = knowledgeBase.Current.Chunks.Count,
        };
        if (SourceQuestionDetector.IsSourceQuestion(question))
        {
            trace.Route = "без модели: вопрос об источниках";
            trace.SkipReason = "вопрос об источниках";
            trace.Elapsed = Stopwatch.GetElapsedTime(started);
            return new AnswerResult(AnswerTexts.SourcesNotShown, AnswerKind.Generated) { Trace = trace };
        }

        var full = selectedMode == AnswerMode.Full ? FullContext() : null;
        if (selectedMode == AnswerMode.Full && full is null)
        {
            LogFullContextTooLarge(logger, _answering.MaxFullContextChars);
        }

        var result = full is not null && ai.IsConfigured
            ? await AnswerWithFullContextAsync(question, full.Value, trace, cancellationToken).ConfigureAwait(false)
            : await AnswerWithSearchAsync(question, selectedMode, trace, cancellationToken).ConfigureAwait(false);
        trace.Elapsed = Stopwatch.GetElapsedTime(started);
        trace.FromCache = result.FromCache;
        return result with { Trace = trace };
    }

    internal const string EconomyFallbackRoute = "эконом: не найдено → полный режим";

    private async Task<AnswerResult> AnswerWithFullContextAsync(
        string question, (IReadOnlyList<ContextFragment> Fragments, string Prompt) full, AnswerTrace trace, CancellationToken cancellationToken,
        IReadOnlyList<RetrievalResult>? parts = null)
    {
        // Local search is cheap; in this mode it only feeds the service information and the fallback.
        parts ??= await RetrieveAsync(question, trace, cancellationToken).ConfigureAwait(false);
        trace.Route = "модель, вся база";
        trace.FragmentsSent = full.Fragments.Count;
        var cacheKey = CacheKey(AnswerMode.Full, question);
        if (TryGetCached(cacheKey, trace) is { } cached)
        {
            return cached;
        }

        var messages = PromptBuilder.BuildFull(question, full.Prompt);
        var completion = await CallModelAsync(messages, trace, cancellationToken).ConfigureAwait(false);
        if (completion.Error is { } error)
        {
            return FallbackAfterSearch(parts, HeaderFor(error), trace);
        }

        var grounding = GroundingValidator.Validate(completion.Text!, full.Fragments, question, _answering.RequireCitations);
        if (!grounding.IsValid && IsMissingCitations(grounding))
        {
            (grounding, var retryError) = await RetryForCitationsAsync(messages, completion.Text!, full.Fragments, question, trace, cancellationToken)
                .ConfigureAwait(false);
            if (retryError is { } failed)
            {
                return FallbackAfterSearch(parts, HeaderFor(failed), trace);
            }
        }

        if (!grounding.IsValid)
        {
            LogRejected(logger, grounding.Reason ?? "unknown");
            trace.Verification = "отклонён: " + grounding.Reason;
            return FallbackAfterSearch(parts, AnswerTexts.AnswerRejected, trace);
        }

        MarkVerified(trace, grounding, full.Fragments);
        return Store(cacheKey, AnswerComposer.Compose(grounding.Text, full.Fragments), trace);
    }

    private async Task<AnswerResult> AnswerWithSearchAsync(string question, AnswerMode mode, AnswerTrace trace, CancellationToken cancellationToken)
    {
        var parts = await RetrieveAsync(question, trace, cancellationToken).ConfigureAwait(false);
        if (parts.All(p => !p.IsRelevant))
        {
            // Compound questions fall back only when every part missed — a partial hit stays on found fragments.
            if (mode == AnswerMode.Economy && _search.EconomyFallbackToFull && ai.IsConfigured
                && FullContext() is { } full)
            {
                var result = await AnswerWithFullContextAsync(question, full, trace, cancellationToken, parts)
                    .ConfigureAwait(false);
                trace.Route = EconomyFallbackRoute;
                return result;
            }

            trace.Route = "без модели: в документах не найдено";
            trace.SkipReason = "в документах не найдено";
            return new AnswerResult(AnswerTexts.NoInformation + ".", AnswerKind.NoInformation);
        }

        var fragments = ContextBuilder.Build(parts, _search);
        var missingParts = parts.Where(p => !p.IsRelevant).Select(p => p.Question).ToList();
        if (!ai.IsConfigured)
        {
            trace.Route = "без модели: модель не подключена";
            trace.SkipReason = "модель не подключена";
            return Fallback(AnswerTexts.NotConfigured, fragments, missingParts);
        }

        trace.Route = "модель, найденные фрагменты";
        trace.FragmentsSent = fragments.Count;
        var cacheKey = CacheKey(mode, question);
        if (TryGetCached(cacheKey, trace) is { } cached)
        {
            return cached;
        }

        var messages = PromptBuilder.Build(question, parts, fragments);
        var completion = await CallModelAsync(messages, trace, cancellationToken).ConfigureAwait(false);
        if (completion.Error is { } error)
        {
            return Fallback(HeaderFor(error), fragments, missingParts);
        }

        var grounding = GroundingValidator.Validate(completion.Text!, fragments, question, _answering.RequireCitations);
        if (!grounding.IsValid && IsMissingCitations(grounding))
        {
            (grounding, var retryError) = await RetryForCitationsAsync(messages, completion.Text!, fragments, question, trace, cancellationToken)
                .ConfigureAwait(false);
            if (retryError is { } failed)
            {
                return Fallback(HeaderFor(failed), fragments, missingParts);
            }
        }

        if (!grounding.IsValid)
        {
            LogRejected(logger, grounding.Reason ?? "unknown");
            trace.Verification = "отклонён: " + grounding.Reason;
            return Fallback(AnswerTexts.AnswerRejected, fragments, missingParts);
        }

        MarkVerified(trace, grounding, fragments);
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

        return Store(cacheKey, AnswerComposer.Compose(text, fragments), trace);
    }

    private static void MarkVerified(AnswerTrace trace, GroundingResult grounding, IReadOnlyList<ContextFragment> fragments)
    {
        if (!trace.Verification.StartsWith("пройдена", StringComparison.Ordinal))
        {
            trace.Verification = "пройдена";
        }

        var byNumber = fragments.ToDictionary(f => f.Number);
        trace.CitedSources = [.. grounding.CitedNumbers.Where(byNumber.ContainsKey)
            .Select(n => byNumber[n].Chunk.Location.ToDisplayString()).Distinct()];
    }

    /// <summary>When the model cannot be used in the default mode, show what local search found (or the canonical reply).</summary>
    private AnswerResult FallbackAfterSearch(IReadOnlyList<RetrievalResult> parts, string header, AnswerTrace trace)
    {
        if (parts.All(p => !p.IsRelevant))
        {
            return new AnswerResult(AnswerTexts.NoInformation + ".", AnswerKind.NoInformation);
        }

        return Fallback(header, ContextBuilder.Build(parts, _search), [.. parts.Where(p => !p.IsRelevant).Select(p => p.Question)]);
    }

    private async Task<List<RetrievalResult>> RetrieveAsync(string question, AnswerTrace trace, CancellationToken cancellationToken)
    {
        var parts = new List<RetrievalResult>();
        foreach (var part in QuestionSplitter.Split(question, _search.MaxQuestionParts))
        {
            parts.Add(await retriever.RetrieveAsync(part, cancellationToken).ConfigureAwait(false));
        }

        // Follow-up parts («…и сколько стоит там обучение?») do not repeat the name of the other university:
        // when one part is about competitors, the parts that found nothing are searched again with competitors allowed.
        if (parts.Any(p => p.CompetitorsAllowed) && parts.Any(p => !p.IsRelevant && !p.CompetitorsAllowed))
        {
            for (var i = 0; i < parts.Count; i++)
            {
                if (!parts[i].IsRelevant && !parts[i].CompetitorsAllowed)
                {
                    parts[i] = await retriever.RetrieveAsync(parts[i].Question, cancellationToken, allowCompetitors: true).ConfigureAwait(false);
                }
            }
        }

        LogRetrieval(logger, parts.Count, parts.Count(p => p.IsRelevant), parts.Max(p => p.BestCoverage));
        var found = parts.Where(p => p.IsRelevant).SelectMany(p => p.Chunks).DistinctBy(c => c.Chunk.Id).ToList();
        trace.Parts = parts.Count;
        trace.RelevantParts = parts.Count(p => p.IsRelevant);
        trace.Relevance = parts.Max(p => p.BestCoverage);
        trace.FragmentsFound = found.Count;
        trace.MissingConcepts = [.. parts.SelectMany(p => p.MissingConcepts).Distinct(StringComparer.OrdinalIgnoreCase)];
        trace.FoundSources = [.. found.Select(c => c.Chunk.Location.ToDisplayString()).Distinct()];
        return parts;
    }

    private async Task<(string? Text, AiErrorKind? Error)> CallModelAsync(
        IReadOnlyList<ChatMessage> messages, AnswerTrace trace, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        trace.ModelCalled = true;
        try
        {
            var completion = await ai.CompleteAsync(messages, cancellationToken).ConfigureAwait(false);
            var cost = aiOptions.Value.EstimateCostRub(completion.PromptTokens, completion.CompletionTokens, completion.CachedTokens);
            trace.ModelElapsed = Stopwatch.GetElapsedTime(started);
            trace.InputTokens = Add(trace.InputTokens, completion.PromptTokens);
            trace.CachedTokens = Add(trace.CachedTokens, completion.CachedTokens);
            trace.OutputTokens = Add(trace.OutputTokens, completion.CompletionTokens);
            trace.ReasoningTokens = Add(trace.ReasoningTokens, completion.ReasoningTokens);
            trace.CostRub += cost;
            await state.RecordAiCallAsync(completion.PromptTokens, completion.CompletionTokens, cost, failed: false, cancellationToken)
                .ConfigureAwait(false);
            return (completion.Text, null);
        }
        catch (AiServiceException ex)
        {
            trace.ModelElapsed = Stopwatch.GetElapsedTime(started);
            trace.Error = ex.Kind + ": " + ex.Message;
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

    private bool IsMissingCitations(GroundingResult grounding) =>
        _answering.RetryOnMissingCitations && grounding.Reason == GroundingValidator.NoCitationsReason;

    /// <summary>
    /// The answer had no fragment markers [n] (often a correct «the number is not stated» remark). Ask the model once to
    /// repeat it with markers; the repeated answer goes through the same verification.
    /// </summary>
    private async Task<(GroundingResult Grounding, AiErrorKind? Error)> RetryForCitationsAsync(
        IReadOnlyList<ChatMessage> messages, string previous, IReadOnlyList<ContextFragment> fragments, string question,
        AnswerTrace trace, CancellationToken cancellationToken)
    {
        LogRetryForCitations(logger);
        var retryMessages = new List<ChatMessage>(messages)
        {
            ChatMessage.Assistant(previous),
            ChatMessage.User(PromptBuilder.CitationReminder),
        };
        var retry = await CallModelAsync(retryMessages, trace, cancellationToken).ConfigureAwait(false);
        if (retry.Error is { } error)
        {
            return (new GroundingResult(false, string.Empty, [], "retry failed"), error);
        }

        var grounding = GroundingValidator.Validate(retry.Text!, fragments, question, _answering.RequireCitations);
        if (grounding.IsValid)
        {
            trace.Verification = "пройдена после повторного запроса";
        }

        return (grounding, null);
    }

    private static int? Add(int? total, int? value) => value is null ? total : (total ?? 0) + value;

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

    private sealed record CachedAnswer(
        string Text, int? InputTokens, int? CachedTokens, int? OutputTokens, int? ReasoningTokens,
        double CostRub, IReadOnlyList<string> CitedSources);

    private AnswerResult? TryGetCached(string key, AnswerTrace trace)
    {
        if (!_answering.CacheEnabled || !cache.TryGetValue(key, out CachedAnswer? cached) || cached is null)
        {
            return null;
        }

        trace.FromCache = true;
        trace.Verification = "пройдена (ответ из кэша)";
        trace.SkipReason = "ответ из кэша";
        trace.InputTokens = cached.InputTokens;
        trace.CachedTokens = cached.CachedTokens;
        trace.OutputTokens = cached.OutputTokens;
        trace.ReasoningTokens = cached.ReasoningTokens;
        trace.CostRub = cached.CostRub;
        trace.CitedSources = cached.CitedSources;
        return new AnswerResult(cached.Text, AnswerKind.Generated, FromCache: true);
    }

    private AnswerResult Store(string key, string answer, AnswerTrace trace)
    {
        if (_answering.CacheEnabled)
        {
            cache.Set(key, new CachedAnswer(
                answer, trace.InputTokens, trace.CachedTokens, trace.OutputTokens, trace.ReasoningTokens,
                trace.CostRub, trace.CitedSources), TimeSpan.FromMinutes(_answering.CacheTtlMinutes));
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Model answer had no fragment markers; asking once more")]
    private static partial void LogRetryForCitations(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Language model call failed ({Kind}): {Reason}")]
    private static partial void LogModelFailed(ILogger logger, AiErrorKind kind, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Model answer rejected by verification: {Reason}")]
    private static partial void LogRejected(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Knowledge base exceeds {Limit} characters; sending only found fragments")]
    private static partial void LogFullContextTooLarge(ILogger logger, int limit);
}
