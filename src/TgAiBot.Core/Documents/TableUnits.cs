using TgAiBot.Core.Text;

namespace TgAiBot.Core.Documents;

/// <summary>
/// Turns table rows into searchable units shared by all extractors (PPTX, PDF): every row becomes one unit
/// «Header: value; Header: value», rows of a table with a university/competitor column are tagged as competitor data.
/// </summary>
internal static class TableUnits
{
    public static IEnumerable<ContentUnit> FromRows(List<List<string>> rows, SourceLocation location)
    {
        if (rows.Count == 0)
        {
            yield break;
        }

        var header = rows[0];
        var competitorColumn = header.FindIndex(h =>
            TextAnalyzer.Normalize(h) is var n && (n == "вуз" || n.Contains("университет", StringComparison.Ordinal)
                                                   || n.Contains("конкурент", StringComparison.Ordinal)));

        if (rows.Count == 1)
        {
            yield return new ContentUnit(location, string.Join("; ", header), ContentKind.TableRow);
            yield break;
        }

        foreach (var row in rows.Skip(1))
        {
            var pairs = new List<string>();
            for (var i = 0; i < row.Count; i++)
            {
                if (row[i].Length == 0)
                {
                    continue;
                }

                var name = i < header.Count && header[i].Length > 0 ? header[i] : $"Столбец {i + 1}";
                pairs.Add($"{name}: {row[i]}");
            }

            if (pairs.Count == 0)
            {
                continue;
            }

            var text = string.Join("; ", pairs);
            if (competitorColumn >= 0 && competitorColumn < row.Count && row[competitorColumn].Length > 0)
            {
                var competitor = row[competitorColumn];
                yield return new ContentUnit(
                    location, $"{PptxExtractor.CompetitorPrefix}: {competitor}. {text}", ContentKind.TableRow,
                    ContentEntity.Competitor, competitor);
            }
            else
            {
                yield return new ContentUnit(location, text, ContentKind.TableRow);
            }
        }
    }
}
