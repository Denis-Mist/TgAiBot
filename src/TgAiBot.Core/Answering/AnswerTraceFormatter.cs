using System.Globalization;
using System.Text.RegularExpressions;
using TgAiBot.Core.State;

namespace TgAiBot.Core.Answering;

/// <summary>Formats <see cref="AnswerTrace"/> as short plain-text lines (Telegram footer for admins, CLI output).</summary>
public static partial class AnswerTraceFormatter
{
    private const int MaxSources = 6;

    public static IReadOnlyList<string> Lines(AnswerTrace trace, AnswerKind kind)
    {
        ArgumentNullException.ThrowIfNull(trace);
        var c = CultureInfo.InvariantCulture;
        var lines = new List<string>
        {
            $"Режим: {(trace.Mode == AnswerMode.Full ? "🧠 ИИ сразу" : "💰 Экономия ИИ")} · {trace.Route} · итог: {KindTitle(kind)}",
            "Модель: " + (trace.Model is null ? "не подключена" : ShortModel(trace.Model)),
        };

        if (trace.FromCache)
        {
            lines.Add("Токены: 0 — ответ из кэша, модель не вызывалась");
        }
        else if (trace.ModelCalled && trace.Error is null)
        {
            var tokens = $"Токены: вход {N(trace.InputTokens)} (из кэша промпта {N(trace.CachedTokens)}), выход {N(trace.OutputTokens)}";
            if (trace.ReasoningTokens is > 0)
            {
                tokens += $" (рассуждения {trace.ReasoningTokens})";
            }

            lines.Add(tokens);
            lines.Add("Стоимость: ≈" + trace.CostRub.ToString("0.00", c) + " ₽");
        }
        else if (!trace.ModelCalled)
        {
            lines.Add("Токены: 0 — модель не вызывалась");
        }

        var time = "Время: " + Seconds(trace.Elapsed);
        if (trace.ModelElapsed is { } model)
        {
            time += " (модель " + Seconds(model) + ")";
        }

        lines.Add(time);
        lines.Add($"Фрагменты: отправлено модели {trace.FragmentsSent} из {trace.FragmentsTotal}, найдено поиском {trace.FragmentsFound}");
        if (trace.Relevance is { } relevance)
        {
            lines.Add($"Релевантность поиска: {relevance.ToString("0.00", c)} (частей вопроса с ответом {trace.RelevantParts} из {trace.Parts})");
        }

        if (trace.FoundSources.Count > 0)
        {
            lines.Add("Найдено: " + Sources(trace.FoundSources));
        }

        if (trace.CitedSources.Count > 0)
        {
            lines.Add("Цитирует: " + Sources(trace.CitedSources));
        }

        lines.Add("Кэш ответов: " + (trace.FromCache ? "да" : "нет"));
        lines.Add("Проверка ответа: " + trace.Verification);
        if (trace.Error is { } error)
        {
            lines.Add("Ошибка модели: " + error);
        }

        return lines;
    }

    /// <summary>"gpt://b1g…/aliceai-llm/latest" → "aliceai-llm/latest" (the folder id is not shown).</summary>
    public static string ShortModel(string model) => ModelUriRegex().Replace(model, string.Empty);

    private static string KindTitle(AnswerKind kind) => kind switch
    {
        AnswerKind.Generated => "ответ модели",
        AnswerKind.Fragments => "фрагменты документов",
        AnswerKind.NoInformation => "нет информации",
        _ => kind.ToString(),
    };

    private static string Sources(IReadOnlyList<string> sources) =>
        string.Join("; ", sources.Take(MaxSources)) + (sources.Count > MaxSources ? $" и ещё {sources.Count - MaxSources}" : string.Empty);

    private static string N(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "—";

    private static string Seconds(TimeSpan time) => time.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " с";

    [GeneratedRegex(@"^\w+://[^/]+/")]
    private static partial Regex ModelUriRegex();
}
