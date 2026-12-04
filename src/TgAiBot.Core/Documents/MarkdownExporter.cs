using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TgAiBot.Core.Documents;

/// <summary>
/// Converts an extracted DOCX/PPTX/PDF document into a Markdown knowledge file in the bot's convention:
/// front matter (title/source/replaces), <c>&lt;!-- page: N --&gt;</c> / <c>&lt;!-- slide: N --&gt;</c> markers taken
/// only from what the extractor determined (never invented), headings from section titles, bullet lists,
/// GFM tables rebuilt from table rows and competitor blocks. Used to create editable templates.
/// </summary>
public static partial class MarkdownExporter
{
    public static string Export(ExtractedDocument document, string? title = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        var md = new StringBuilder();
        md.AppendLine("---")
            .Append("title: ").AppendLine(title ?? Path.GetFileNameWithoutExtension(document.FileName))
            .Append("source: ").AppendLine(document.FileName)
            .Append("replaces: ").AppendLine(document.FileName)
            .AppendLine("---")
            .AppendLine()
            .Append("<!-- Сгенерировано из «").Append(document.FileName).Append("» (").Append(document.PageDetection)
            .AppendLine("). Проверьте и отредактируйте текст; маркеры page/slide указывают страницы/слайды оригинала. -->")
            .AppendLine();

        string? marker = null;
        string? section = null;
        var units = document.Units;
        for (var i = 0; i < units.Count;)
        {
            var unit = units[i];
            var location = unit.Location;
            var newMarker = location.SlideNumber is { } slide ? $"slide: {slide}"
                : location.PageNumber is { } page ? $"page: {page}"
                : "page: none";
            if (newMarker != marker)
            {
                md.Append("<!-- ").Append(newMarker).AppendLine(" -->").AppendLine();
                marker = newMarker;
            }

            if (!string.IsNullOrWhiteSpace(location.SectionTitle) && location.SectionTitle != section)
            {
                section = location.SectionTitle;
                md.Append("## ").AppendLine(Inline(section)).AppendLine();
            }

            if (unit.Kind == ContentKind.TableRow)
            {
                var j = i;
                while (j < units.Count && units[j].Kind == ContentKind.TableRow && units[j].Location == location &&
                       units[j].Entity == unit.Entity)
                {
                    j++;
                }

                var rows = units.Skip(i).Take(j - i).ToList();
                if (unit.Entity == ContentEntity.Competitor)
                {
                    md.AppendLine("<!-- competitor -->").AppendLine();
                }

                AppendTable(md, rows);
                if (unit.Entity == ContentEntity.Competitor)
                {
                    md.AppendLine("<!-- /competitor -->").AppendLine();
                }

                i = j;
                continue;
            }

            var text = StripCompetitorPrefix(unit);
            if (unit.Entity == ContentEntity.Competitor)
            {
                md.Append("<!-- competitor").Append(unit.EntityName is { } n ? ": " + n : string.Empty).AppendLine(" -->").AppendLine();
            }

            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                md.AppendLine(line.StartsWith("• ", StringComparison.Ordinal) ? "- " + Inline(line[2..]) : Inline(line)).AppendLine();
            }

            if (unit.Entity == ContentEntity.Competitor)
            {
                md.AppendLine("<!-- /competitor -->").AppendLine();
            }

            i++;
        }

        return md.ToString().TrimEnd() + "\n";
    }

    private static void AppendTable(StringBuilder md, IReadOnlyList<ContentUnit> rows)
    {
        var parsed = rows.Select(r => ParsePairs(StripCompetitorPrefix(r))).ToList();
        if (parsed.Any(p => p is null || p.Count < 2))
        {
            foreach (var row in rows)
            {
                md.AppendLine(Inline(StripCompetitorPrefix(row))).AppendLine();
            }

            return;
        }

        var headers = new List<string>();
        foreach (var key in parsed.SelectMany(p => p!.Select(kv => kv.Key)).Where(k => !headers.Contains(k)))
        {
            headers.Add(key);
        }

        md.Append("| ").AppendJoin(" | ", headers.Select(Cell)).AppendLine(" |");
        md.Append('|').AppendJoin('|', headers.Select(_ => " --- ")).AppendLine("|");
        foreach (var row in parsed)
        {
            md.Append("| ").AppendJoin(" | ", headers.Select(h => Cell(row!.FirstOrDefault(kv => kv.Key == h).Value ?? string.Empty))).AppendLine(" |");
        }

        md.AppendLine();
    }

    /// <summary>Splits «Key: value; Key2: value2» back into pairs; null when the text is not in that form.</summary>
    internal static List<KeyValuePair<string, string>>? ParsePairs(string text)
    {
        var matches = PairStart().Matches(text);
        if (matches.Count == 0 || matches[0].Index != 0)
        {
            return null;
        }

        var pairs = new List<KeyValuePair<string, string>>();
        for (var i = 0; i < matches.Count; i++)
        {
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index - 2 : text.Length;
            pairs.Add(new(matches[i].Groups["key"].Value.Trim(), text[start..end].Trim()));
        }

        return pairs.Select(p => p.Key).Distinct(StringComparer.Ordinal).Count() == pairs.Count ? pairs : null;
    }

    private static string StripCompetitorPrefix(ContentUnit unit)
    {
        var text = unit.Text;
        if (unit.Entity != ContentEntity.Competitor || !text.StartsWith(PptxExtractor.CompetitorPrefix, StringComparison.Ordinal))
        {
            return text;
        }

        var rest = text[PptxExtractor.CompetitorPrefix.Length..];
        if (unit.EntityName is { } name && rest.StartsWith(": " + name + ". ", StringComparison.Ordinal))
        {
            return rest[(name.Length + 4)..];
        }

        return rest.TrimStart(':', '.', ' ');
    }

    private static string Cell(string text) => Inline(text).Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    /// <summary>Escapes characters that Markdown would otherwise treat as markup at the start of a line.</summary>
    private static string Inline(string text)
    {
        var line = text.Trim();
        if (line.StartsWith('#') || line.StartsWith('>') || line.StartsWith("<!--", StringComparison.Ordinal) ||
            line.StartsWith("---", StringComparison.Ordinal) || line.StartsWith('|'))
        {
            line = "\\" + line;
        }
        else if (OrderedListStart().IsMatch(line) || line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
        {
            line = string.Create(CultureInfo.InvariantCulture, $"\\{line}");
        }

        return line;
    }

    [GeneratedRegex(@"(?:^|(?<=; ))(?<key>[^:;\n]{1,80}): ")]
    private static partial Regex PairStart();

    [GeneratedRegex(@"^\d+[.)]\s")]
    private static partial Regex OrderedListStart();
}
