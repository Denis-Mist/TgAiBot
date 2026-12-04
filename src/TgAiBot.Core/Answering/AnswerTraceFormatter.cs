using System.Globalization;
using System.Text.RegularExpressions;
using TgAiBot.Core.State;

namespace TgAiBot.Core.Answering;

/// <summary>Formats <see cref="AnswerTrace"/> as short plain-text lines (Telegram footer for admins, CLI output).</summary>
public static partial class AnswerTraceFormatter
{
    private const int MaxSources = 6;

    /// <summary>
    /// The first line is always the tokens (the most important bit). Telegram's expandable blockquote
    /// shows only the first three lines when collapsed, so the tokens line is rendered <em>above</em>
    /// the quote by <c>ServiceInfoHtml</c> — it must stay first here too (CLI and tests).
    /// </summary>
    public static IReadOnlyList<string> Lines(AnswerTrace trace, AnswerKind kind)
    {
        ArgumentNullException.ThrowIfNull(trace);
        var lines = new List<string>
        {
            TokensLine(trace),
            $"Режим: {(trace.Mode == AnswerMode.Full ? "🧠 ИИ сразу" : "💰 Экономия ИИ")} · {trace.Route} · итог: {KindTitle(kind)}",
            "Модель: " + (trace.Model is null ? "не подключена" : ShortModel(trace.Model)),
        };

        var time = "Время: " + Seconds(trace.Elapsed);
        if (trace.ModelElapsed is { } model)
        {
            time += " (модель " + Seconds(model) + ")";
        }

        lines.Add(time);
        lines.Add($"Фрагменты: отправлено модели {trace.FragmentsSent} из {trace.FragmentsTotal}, найдено поиском {trace.FragmentsFound}");
        if (trace.Relevance is { } relevance)
        {
            lines.Add($"Релевантность поиска: {Cost(relevance)} (частей вопроса с ответом {trace.RelevantParts} из {trace.Parts})");
        }

        if (trace.MissingConcepts.Count > 0)
        {
            lines.Add("Не подтверждено документами: " + string.Join(", ", trace.MissingConcepts.Take(MaxSources)));
        }

        if (trace.FoundSources.Count > 0)
        {
            lines.Add("Найдено поиском: " + Sources(trace.FoundSources));
        }

        if (trace.CitedSources.Count > 0)
        {
            lines.Add("Источники ответа: " + Sources(trace.CitedSources));
        }

        lines.Add("Кэш ответов: " + (trace.FromCache ? "да" : "нет"));
        lines.Add("Проверка ответа: " + trace.Verification);
        if (trace.Error is { } error)
        {
            lines.Add("Ошибка модели: " + error);
        }

        return lines;
    }

    /// <summary>Always present. Spent tokens and cost, or an explicit zero with the reason the model was not billed.</summary>
    public static string TokensLine(AnswerTrace trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        if (trace.FromCache)
        {
            return "Токены: 0 — ответ из кэша (исходно " + Usage(trace) + ")";
        }

        if (trace.ModelCalled && trace.Error is null)
        {
            return "Токены: " + Usage(trace);
        }

        if (trace.ModelCalled && trace.Error is { } error)
        {
            var reason = "модель не ответила (" + error.Split(':', 2)[0] + ")";
            return HasUsage(trace) ? "Токены: " + Usage(trace) + " · " + reason : "Токены: 0 — " + reason;
        }

        return "Токены: 0 — модель не вызывалась (" + (trace.SkipReason ?? "причина не указана") + ")";
    }

    /// <summary>"вход 5210 (из кэша 0) · выход 67 · стоимость ≈ 2,61 ₽".</summary>
    public static string Usage(AnswerTrace trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        var line = "вход " + N(trace.InputTokens) + " (из кэша " + N(trace.CachedTokens) + ") · выход " + N(trace.OutputTokens);
        if (trace.ReasoningTokens is > 0)
        {
            line += " · рассуждения " + trace.ReasoningTokens.Value.ToString(CultureInfo.InvariantCulture);
        }

        return line + " · стоимость ≈ " + Cost(trace.CostRub) + " ₽";
    }

    /// <summary>Always a comma decimal, rounded half away from zero (2.605 → 2,61).</summary>
    internal static string Cost(double rub) =>
        Math.Round(rub, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture).Replace('.', ',');

    /// <summary>"gpt://b1g…/aliceai-llm/latest" → "aliceai-llm/latest" (the folder id is not shown).</summary>
    public static string ShortModel(string model) => ModelUriRegex().Replace(model, string.Empty);

    private static bool HasUsage(AnswerTrace trace) =>
        trace.InputTokens is not null || trace.OutputTokens is not null;

    private static string KindTitle(AnswerKind kind) => kind switch
    {
        AnswerKind.Generated => "ответ модели",
        AnswerKind.Fragments => "фрагменты документов",
        AnswerKind.NoInformation => "нет информации",
        _ => kind.ToString(),
    };

    private static string Sources(IReadOnlyList<string> sources) =>
        string.Join("; ", sources.Take(MaxSources)) + (sources.Count > MaxSources ? $" и ещё {sources.Count - MaxSources}" : string.Empty);

    /// <summary>Missing counts are shown as 0, not as a dash — the admin should always see numbers.</summary>
    private static string N(int? value) => (value ?? 0).ToString(CultureInfo.InvariantCulture);

    private static string Seconds(TimeSpan time) => time.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',') + " с";

    [GeneratedRegex(@"^\w+://[^/]+/")]
    private static partial Regex ModelUriRegex();
}
