using System.Text;
using System.Text.RegularExpressions;

namespace TgAiBot.Core.Answering;

/// <summary>
/// Final formatting: fragment numbers are replaced by source numbers (one per slide/page) and the list of sources is
/// appended. Also formats the verbatim-fragments fallback.
/// </summary>
public static partial class AnswerComposer
{
    public static string Compose(string answer, IReadOnlyList<ContextFragment> fragments)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(fragments);
        var byNumber = fragments.ToDictionary(f => f.Number);
        var sources = new List<string>();

        var text = MarkerRegex().Replace(answer, match =>
        {
            var numbers = match.Groups[1].Value
                .Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)
                .Select(n => int.Parse(n, System.Globalization.CultureInfo.InvariantCulture))
                .Where(byNumber.ContainsKey)
                .Select(n =>
                {
                    var source = byNumber[n].Chunk.Location.ToDisplayString();
                    var index = sources.IndexOf(source);
                    if (index < 0)
                    {
                        sources.Add(source);
                        index = sources.Count - 1;
                    }

                    return index + 1;
                })
                .Distinct()
                .Order()
                .ToList();
            return numbers.Count == 0 ? string.Empty : "[" + string.Join(", ", numbers) + "]";
        });
        text = DuplicateMarkerRegex().Replace(text, "$1");

        if (sources.Count == 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.TrimEnd()).AppendLine().AppendLine().AppendLine(AnswerTexts.SourcesHeader);
        for (var i = 0; i < sources.Count; i++)
        {
            builder.Append('[').Append(i + 1).Append("] ").AppendLine(sources[i]);
        }

        return builder.ToString().TrimEnd();
    }

    public static string ComposeFragments(
        string header, IReadOnlyList<ContextFragment> fragments, int maxFragments, int maxChars, IEnumerable<string> missingParts)
    {
        ArgumentNullException.ThrowIfNull(fragments);
        ArgumentNullException.ThrowIfNull(missingParts);
        var builder = new StringBuilder(header).AppendLine();
        foreach (var fragment in fragments.Take(maxFragments))
        {
            builder.AppendLine()
                .Append('—').Append(' ').Append(fragment.Chunk.Location.ToDisplayString()).AppendLine(":")
                .AppendLine(Shorten(fragment.Chunk.Text, maxChars));
        }

        foreach (var part in missingParts)
        {
            builder.AppendLine().Append('«').Append(part).Append("»: ").Append(AnswerTexts.NoInformation).AppendLine(".");
        }

        return builder.ToString().TrimEnd();
    }

    private static string Shorten(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }

        var cut = text.LastIndexOf(' ', maxChars);
        return text[..(cut > maxChars / 2 ? cut : maxChars)].TrimEnd() + "…";
    }

    [GeneratedRegex(@"\[(\d+(?:, ?\d+)*)\]")]
    private static partial Regex MarkerRegex();

    [GeneratedRegex(@"(\[\d+(?:, \d+)*\])(?:\s*\1)+")]
    private static partial Regex DuplicateMarkerRegex();
}
