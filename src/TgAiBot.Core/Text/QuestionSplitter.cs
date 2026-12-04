using System.Text.RegularExpressions;

namespace TgAiBot.Core.Text;

/// <summary>
/// Splits a compound question into parts that are checked separately:
/// «Сколько бюджетных мест и сколько стоит обучение?» → «Сколько бюджетных мест», «сколько стоит обучение».
/// Splits on sentence ends and on «,», «и», «а также», «а» when the next clause starts with a question word.
/// A rule-based splitter is deterministic and free; parts without meaningful words are merged back.
/// </summary>
public static partial class QuestionSplitter
{
    public static IReadOnlyList<string> Split(string question, int maxParts)
    {
        ArgumentNullException.ThrowIfNull(question);
        var parts = new List<string>();
        foreach (var sentence in SentenceSeparator().Split(question))
        {
            parts.AddRange(ClauseSeparator().Split(sentence));
        }

        var cleaned = new List<string>();
        foreach (var raw in parts)
        {
            var part = raw.Trim().Trim(',', ';', '-', '—', ' ');
            if (part.Length == 0)
            {
                continue;
            }

            var meaningful = TextAnalyzer.Analyze(part).Any(t => !t.IsStopWord && !t.IsNumber && t.Surface.Length > 1);
            if (!meaningful && cleaned.Count > 0)
            {
                cleaned[^1] = cleaned[^1] + " " + part;
            }
            else if (!meaningful)
            {
                cleaned.Add(part); // merged into the next part below if possible
            }
            else if (cleaned.Count > 0 && !HasMeaningfulWords(cleaned[^1]))
            {
                cleaned[^1] = cleaned[^1] + " " + part;
            }
            else
            {
                cleaned.Add(part);
            }
        }

        if (cleaned.Count == 0)
        {
            return [question.Trim()];
        }

        while (cleaned.Count > Math.Max(1, maxParts))
        {
            cleaned[^2] = cleaned[^2] + ", " + cleaned[^1];
            cleaned.RemoveAt(cleaned.Count - 1);
        }

        return cleaned;
    }

    private static bool HasMeaningfulWords(string text) =>
        TextAnalyzer.Analyze(text).Any(t => !t.IsStopWord && !t.IsNumber && t.Surface.Length > 1);

    [GeneratedRegex(@"[?!;\n]+|(?<=[а-яё»""])\.\s+(?=[А-ЯЁA-Z])")]
    private static partial Regex SentenceSeparator();

    [GeneratedRegex(
        @"(?:\s*,\s*(?:(?:и|а также|а ещё|а еще|а|также|кроме того|плюс)\s+)?|\s+(?:и|а также|а ещё|а еще|а|кроме того|плюс)\s+)(?=(?:сколько|кем|кого|кому|чему|насколько|с кем|на кого|до какого|с какого|в каком|в какой|на какой|на каком|какой|какая|какое|какие|каких|каким|какую|каков|какова|каковы|кто|где|когда|почему|зачем|что|чем|куда|откуда|как|есть ли|можно ли|нужно ли|будет ли|бывает ли|правда ли|имеется ли)(?:\s|$|[,?]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClauseSeparator();
}
