using System.Text.RegularExpressions;

namespace TgAiBot.Core.Text;

/// <summary>A token of analyzed text.</summary>
public readonly record struct AnalyzedToken(string Surface, string Stem, bool IsStopWord, bool IsNumber);

/// <summary>Normalization, tokenization and stemming shared by indexing and querying.</summary>
public static partial class TextAnalyzer
{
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
    /// Two stems are considered the same word when equal, or when the shorter one (at least 4 letters)
    /// is a prefix of the longer one (компенсирует неточность лёгкого стеммера: «бюджет» / «бюджетн»).
    /// </summary>
    public static bool StemsMatch(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return true;
        }

        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        return shorter.Length >= 4 && !char.IsDigit(shorter[0]) &&
               longer.StartsWith(shorter, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex TokenRegex();
}
