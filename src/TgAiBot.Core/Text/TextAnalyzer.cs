using System.Text.RegularExpressions;

namespace TgAiBot.Core.Text;

/// <summary>A token of analyzed text.</summary>
public readonly record struct AnalyzedToken(string Surface, string Stem, bool IsStopWord, bool IsNumber);

/// <summary>Normalization, tokenization and stemming shared by indexing and querying.</summary>
public static partial class TextAnalyzer
{
    private const int MaxShortPatternLength = 5;
    private const int MaxShortPatternGrowth = 3;

    /// <summary>Lower case, "ё" → "е".</summary>
    public static string Normalize(string text) =>
        text.ToLowerInvariant().Replace('ё', 'е');

    public static IReadOnlyList<AnalyzedToken> Analyze(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var normalized = Normalize(text);
        var result = new List<AnalyzedToken>();
        foreach (Match match in TokenRegex().Matches(normalized))
        {
            var surface = match.Value;
            var isNumber = surface.All(char.IsDigit);
            var isStop = !isNumber && StopWords.IsStopWord(surface);
            var stem = isNumber ? surface : RussianStemmer.Stem(surface);
            result.Add(new AnalyzedToken(surface, stem, isStop, isNumber));
        }

        return result;
    }

    /// <summary>Space separated stems of all tokens; this is what is stored in the full-text index.</summary>
    public static string ToSearchText(string? text) =>
        string.Join(' ', Analyze(text).Select(t => t.Stem));

    /// <summary>
    /// True when a stem from the text (<paramref name="candidate"/>) matches a stem we look for (<paramref name="pattern"/>):
    /// equal, or the pattern (at least 4 letters) is a prefix of the candidate. Compensates for the light stemmer
    /// («бюджет» finds «бюджетн»), but never the other way round, so «проходят» is not taken for «проходной».
    /// </summary>
    public static bool StemsMatch(string candidate, string pattern)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(pattern);
        if (string.Equals(candidate, pattern, StringComparison.Ordinal))
        {
            return true;
        }

        // A short pattern may only grow by a few letters: «форм» (форма) must not match «формирован» (формирование).
        return pattern.Length >= 4 && !char.IsDigit(pattern[0]) &&
               candidate.StartsWith(pattern, StringComparison.Ordinal) &&
               (pattern.Length > MaxShortPatternLength || candidate.Length - pattern.Length <= MaxShortPatternGrowth);
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex TokenRegex();
}
