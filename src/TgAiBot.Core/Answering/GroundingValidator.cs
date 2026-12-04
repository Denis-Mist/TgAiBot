using System.Text.RegularExpressions;

namespace TgAiBot.Core.Answering;

public sealed record GroundingResult(bool IsValid, string Text, IReadOnlyList<int> CitedNumbers, string? Reason);

/// <summary>
/// Checks a model answer against the context before it is shown:
/// citation markers must point to existing fragments (unknown ones are removed), every number, e-mail and link
/// must occur in the fragments or in the question, and (optionally) the answer must cite at least one fragment
/// unless it is the canonical «no information» reply.
/// </summary>
public static partial class GroundingValidator
{
    private const int MaxClarificationLength = 300;

    public const string NoCitationsReason = "the answer cites no fragment";

    public static GroundingResult Validate(
        string answer, IReadOnlyList<ContextFragment> fragments, string question, bool requireCitations)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(fragments);
        ArgumentNullException.ThrowIfNull(question);
        var known = fragments.Select(f => f.Number).ToHashSet();
        var cited = new List<int>();
        var text = MarkerRegex().Replace(answer, match =>
        {
            var numbers = match.Groups[1].Value
                .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
                .Select(n => int.TryParse(n, out var value) ? value : -1)
                .Where(known.Contains)
                .Distinct()
                .ToList();
            cited.AddRange(numbers.Where(n => !cited.Contains(n)));
            return numbers.Count == 0 ? string.Empty : "[" + string.Join(", ", numbers) + "]";
        });
        text = SpaceBeforePunctuationRegex().Replace(text, "$1").Trim();

        if (text.Length == 0)
        {
            return new GroundingResult(false, text, cited, "empty answer");
        }

        var evidence = string.Join("\n", fragments.Select(f => f.Chunk.Text)) + "\n" + question;
        var withoutMarkers = MarkerRegex().Replace(text, " ");

        var (fullNumbers, numberRuns) = CollectNumbers(evidence);
        foreach (Match number in NumberRegex().Matches(withoutMarkers))
        {
            var digits = DigitsOnly(number.Value);
            var runs = DigitRunRegex().Matches(number.Value).Select(m => m.Value);
            if (!fullNumbers.Contains(digits) && !runs.All(numberRuns.Contains))
            {
                return new GroundingResult(false, text, cited, $"number '{number.Value}' is not in the documents");
            }
        }

        foreach (Match link in LinkRegex().Matches(withoutMarkers))
        {
            var value = link.Value.TrimEnd('.', ',', ';', ':', ')', '»', '"');
            if (!evidence.Contains(value, StringComparison.OrdinalIgnoreCase))
            {
                return new GroundingResult(false, text, cited, $"link or e-mail '{value}' is not in the documents");
            }
        }

        var isNoInformation = text.Contains(AnswerTexts.NoInformation, StringComparison.OrdinalIgnoreCase);
        var isClarification = text.StartsWith(AnswerTexts.ClarifyPrefix, StringComparison.OrdinalIgnoreCase) && text.Length <= MaxClarificationLength;
        if (requireCitations && cited.Count == 0 && !isNoInformation && !isClarification)
        {
            return new GroundingResult(false, text, cited, NoCitationsReason);
        }

        if (string.Equals(text, AnswerTexts.NoInformation, StringComparison.OrdinalIgnoreCase))
        {
            text = AnswerTexts.NoInformation + ".";
        }

        return new GroundingResult(true, text, cited, null);
    }

    private static (HashSet<string> Full, HashSet<string> Runs) CollectNumbers(string evidence)
    {
        var full = new HashSet<string>(StringComparer.Ordinal);
        var runs = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match number in NumberRegex().Matches(evidence))
        {
            full.Add(DigitsOnly(number.Value));
        }

        foreach (Match run in DigitRunRegex().Matches(evidence))
        {
            runs.Add(run.Value);
        }

        return (full, runs);
    }

    private static string DigitsOnly(string value) => new([.. value.Where(char.IsDigit)]);

    [GeneratedRegex(@"\[\s*(\d+(?:\s*[,;]\s*\d+)*)\s*\]")]
    private static partial Regex MarkerRegex();

    [GeneratedRegex(@"\d+(?:[ \u00A0.,:\-]\d+)*")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex DigitRunRegex();

    [GeneratedRegex(@"[\w.+\-]+@[\w\-]+(?:\.[\w\-]+)+|(?:https?://|www\.)[^\s<>()«»""]+|\b[\w\-]+\.(?:ru|com|org|net|рф|su)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"\s+([.,;:!?])")]
    private static partial Regex SpaceBeforePunctuationRegex();
}
