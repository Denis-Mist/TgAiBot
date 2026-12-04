using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using TgAiBot.Core.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;

namespace TgAiBot.Core.Documents;

/// <summary>
/// Extracts a PDF page by page. Source = «страница N», or «слайд N» when every page is a wide (≥16:9) landscape page,
/// i.e. the PDF is an exported presentation.
/// <list type="bullet">
/// <item>Text is split into layout blocks (columns are not mixed, reading order is restored); wrapped lines are joined.</item>
/// <item>Ruled tables (cell borders drawn as lines) are rebuilt row by row exactly like PPTX tables
/// («Header: value; …», rows of a university/competitor column are tagged as competitor data).</item>
/// <item>Repeated headers/footers (the same block on most pages) are dropped; private-use bullets become «•»;
/// e-mails and sites split by the PDF text layer («priem @ guu . ru») are glued back.</item>
/// </list>
/// A PDF carries no competitor markers: only tables with a «Вуз/Университет/Конкурент» column are tagged;
/// competitor data in running text of a PDF cannot be recognised (use a Markdown file with competitor markers).
/// </summary>
public sealed partial class PdfExtractor(ILogger<PdfExtractor> logger) : IDocumentExtractor
{
    /// <summary>Page ratio (width/height) from which a PDF is treated as a presentation (16:9 = 1.78; A4 landscape = 1.41).</summary>
    internal const double SlideAspectRatio = 1.7;

    public bool CanHandle(string filePath) =>
        string.Equals(Path.GetExtension(filePath), ".pdf", StringComparison.OrdinalIgnoreCase);

    public Task<ExtractedDocument> ExtractAsync(string filePath, CancellationToken cancellationToken)
    {
        var fileName = Path.GetFileName(filePath);
        var warnings = new List<string>();
        using var document = PdfDocument.Open(filePath);
        var pages = document.GetPages().ToList();
        var slides = pages.Count > 0 && pages.All(p => p.Width / p.Height >= SlideAspectRatio);
        var wordsByPage = pages.ToDictionary(p => p.Number, p => p.GetWords().Where(w => !string.IsNullOrWhiteSpace(w.Text)).ToList());
        var running = RunningWords(wordsByPage);
        var parsed = new List<PageContent>();
        foreach (var page in pages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            parsed.Add(ReadPage(page, wordsByPage[page.Number].Where(w => !running.Contains(Signature(w))).ToList(), slides));
        }

        var repeated = RepeatedBlocks(parsed);
        var units = new List<ContentUnit>();
        foreach (var page in parsed)
        {
            var location = new SourceLocation(fileName, DocumentType.Pdf, slides ? page.Number : null, slides ? null : page.Number, page.Title);
            var count = units.Count;
            foreach (var item in page.Items)
            {
                if (item.Rows is { } rows)
                {
                    units.AddRange(TableUnits.FromRows(rows, location));
                }
                else if (!repeated.Contains(Normalize(item.Text!)))
                {
                    units.Add(new ContentUnit(location, item.Text!, item.IsList ? ContentKind.List : ContentKind.Text));
                }
            }

            if (units.Count == count)
            {
                warnings.Add($"{(slides ? "slide" : "page")} {page.Number}: no text layer (scanned image?)");
            }
        }

        LogExtracted(logger, fileName, pages.Count, units.Count, slides ? "slides" : "pages");
        return Task.FromResult(new ExtractedDocument(
            fileName, DocumentType.Pdf, pages.Count, slides ? "pdf-slides" : "pdf-pages", units, warnings));
    }

    private sealed record Item(string? Text, bool IsList, List<List<string>>? Rows, double Top);

    private sealed record PageContent(int Number, string? Title, List<Item> Items);

    private static PageContent ReadPage(Page page, List<Word> words, bool slides)
    {
        var items = new List<Item>();
        var table = FindTable(page);
        var outside = words;
        if (table is { } grid)
        {
            var inside = words.Where(w => grid.Contains(w)).ToList();
            outside = [.. words.Except(inside)];
            var rows = grid.ToRows(inside);
            if (rows.Count > 0)
            {
                items.Add(new Item(null, false, rows, grid.Top));
            }
        }

        string? title = null;
        if (outside.Count > 0)
        {
            var blocks = ReadingOrder(outside, slides);
            var sizes = blocks.Select(FontSize).ToList();
            // A slide title: the top-most block, near the top of the page, set in the largest type of the page.
            var titleIndex = -1;
            if (slides && blocks.Count > 0)
            {
                var top = Enumerable.Range(0, blocks.Count).MaxBy(i => blocks[i].BoundingBox.Top);
                if (blocks[top].BoundingBox.Top >= page.Height * 0.75 && sizes[top] >= sizes.Max() * 0.9 &&
                    BlockText(blocks[top]).Text.Length is > 1 and <= 150)
                {
                    titleIndex = top;
                }
            }

            for (var i = 0; i < blocks.Count; i++)
            {
                var (text, isList) = BlockText(blocks[i]);
                if (text.Length <= 1)
                {
                    continue;
                }

                if (i == titleIndex)
                {
                    title = text.Replace('\n', ' ');
                    continue;
                }

                items.Add(new Item(text, isList, null, blocks[i].BoundingBox.Top));
            }
        }

        return new PageContent(page.Number, title, [.. items.OrderByDescending(i => i.Top)]);
    }

    private static IReadOnlyList<TextBlock> ReadingOrder(List<Word> words, bool slides)
    {
        try
        {
            if (!slides)
            {
                // Documents (booklets): columns are separated by whitespace valleys; blocks come in reading order.
                return RecursiveXYCut.Instance.GetBlocks(words);
            }

            var blocks = DocstrumBoundingBoxes.Instance.GetBlocks(words);
            return [.. UnsupervisedReadingOrderDetector.Instance.Get(blocks)];
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IndexOutOfRangeException)
        {
            // Layout analysis can fail on degenerate pages: fall back to simple top-down, left-right lines.
            return [new TextBlock(LinesOf(words))];
        }
    }

    private static List<TextLine> LinesOf(List<Word> words)
    {
        var lines = new List<TextLine>();
        foreach (var group in GroupLines(words))
        {
            lines.Add(new TextLine(group));
        }

        return lines;
    }

    private static double FontSize(TextBlock block)
    {
        var sizes = block.TextLines.SelectMany(l => l.Words).SelectMany(w => w.Letters).Select(l => l.PointSize).ToList();
        return sizes.Count == 0 ? 0 : sizes.Average();
    }

    /// <summary>Joins wrapped lines of a block into paragraphs; bullet lines start a new «• item» line.</summary>
    private static (string Text, bool IsList) BlockText(TextBlock block)
    {
        var lines = new List<string>();
        var isList = false;
        foreach (var raw in block.TextLines.Select(l => l.Text))
        {
            var line = TextCleaner.CleanDocumentText(raw);
            if (line.Length == 0)
            {
                continue;
            }

            var bullet = line.Length > 0 && IsBullet(line[0]);
            if (bullet)
            {
                if (line[1..].Trim().Length == 0)
                {
                    continue; // a bullet glyph on its own (the item text is a separate block)
                }

                isList = true;
                lines.Add("• " + line[1..].TrimStart());
            }
            else if (lines.Count > 0 && ContinuesLine(lines[^1], line))
            {
                lines[^1] += " " + line;
            }
            else
            {
                lines.Add(line);
            }
        }

        return (FixSpacing(string.Join('\n', lines)), isList);
    }

    private static bool IsBullet(char c) => c is '\uf0b7' or '\uf0a7' or '\uf0d8' or '\uf076' or '\u2022' or '●' or '▪' or '■';

    /// <summary>A wrapped line continues the previous one when it starts in lower case or the previous one ends with a comma/hyphen.</summary>
    private static bool ContinuesLine(string previous, string line) =>
        char.IsLower(line[0]) || previous.EndsWith(',') || previous.EndsWith('-');

    /// <summary>Glues back e-mails and sites that the PDF text layer splits into separately positioned words.</summary>
    internal static string FixSpacing(string text)
    {
        text = EmailSplit().Replace(text, m => Whitespace().Replace(m.Value, string.Empty));
        text = WwwSplit().Replace(text, m => Whitespace().Replace(m.Value, string.Empty));
        return DomainSplit().Replace(text, "$1.$2");
    }

    /// <summary>Text plus rounded position: the same word at the same place on many pages is a running header/footer.</summary>
    private static string Signature(Word word) =>
        FormattableString.Invariant($"{word.Text}|{Math.Round(word.BoundingBox.Left / 4)}|{Math.Round(word.BoundingBox.Bottom / 4)}");

    private static HashSet<string> RunningWords(Dictionary<int, List<Word>> wordsByPage)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (wordsByPage.Count < 4)
        {
            return result;
        }

        foreach (var group in wordsByPage.Values.SelectMany(w => w.Select(Signature).Distinct()).GroupBy(s => s))
        {
            if (group.Count() >= Math.Max(3, wordsByPage.Count / 2.0))
            {
                result.Add(group.Key);
            }
        }

        return result;
    }

    private static string Normalize(string text) => Whitespace().Replace(text, " ").Trim().ToLowerInvariant();

    /// <summary>Blocks repeated on most pages (running headers/footers, slide numbers' captions).</summary>
    private static HashSet<string> RepeatedBlocks(List<PageContent> pages)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (pages.Count < 4)
        {
            return result;
        }

        var counts = pages
            .SelectMany(p => p.Items.Where(i => i.Text is not null).Select(i => Normalize(i.Text!)).Distinct())
            .GroupBy(t => t)
            .Where(g => g.Count() >= Math.Max(3, pages.Count / 2.0));
        foreach (var group in counts)
        {
            result.Add(group.Key);
        }

        return result;
    }

    // ----- ruled tables -----

    private sealed record Grid(double[] Xs, double[] Ys)
    {
        public double Top => Ys[0];

        public bool Contains(Word word)
        {
            var c = word.BoundingBox.Centroid;
            return c.X >= Xs[0] - 2 && c.X <= Xs[^1] + 2 && c.Y >= Ys[^1] - 2 && c.Y <= Ys[0] + 2;
        }

        public List<List<string>> ToRows(List<Word> words)
        {
            var cells = new List<Word>[Ys.Length - 1, Xs.Length - 1];
            foreach (var word in words)
            {
                var c = word.BoundingBox.Centroid;
                var row = Math.Clamp(Array.FindLastIndex(Ys, y => y >= c.Y), 0, Ys.Length - 2);
                var column = Math.Clamp(Array.FindLastIndex(Xs, x => x <= c.X), 0, Xs.Length - 2);
                (cells[row, column] ??= []).Add(word);
            }

            var rows = new List<List<string>>();
            for (var r = 0; r < Ys.Length - 1; r++)
            {
                var row = new List<string>();
                for (var c = 0; c < Xs.Length - 1; c++)
                {
                    var text = cells[r, c] is { } list
                        ? string.Join(' ', GroupLines(list).Select(l => string.Join(' ', l.Select(w => w.Text))))
                        : string.Empty;
                    row.Add(FixSpacing(TextCleaner.CleanDocumentText(text).Replace('\n', ' ')));
                }

                if (row.Any(cell => cell.Length > 0))
                {
                    rows.Add(row);
                }
            }

            return rows;
        }
    }

    /// <summary>Finds a table whose cell borders are drawn as horizontal and vertical lines (at least 2 columns, 2 rows).</summary>
    private static Grid? FindTable(Page page)
    {
        var horizontal = new List<double>();
        var vertical = new List<double>();
        foreach (var path in page.Paths)
        {
            if (path.GetBoundingRectangle() is not { } box)
            {
                continue;
            }

            var width = box.Right - box.Left;
            var height = box.Top - box.Bottom;
            if (height <= 2 && width >= 40 && width < page.Width * 0.98)
            {
                horizontal.Add(box.Bottom);
            }
            else if (width <= 2 && height >= 20 && height < page.Height * 0.98)
            {
                vertical.Add(box.Left);
            }
        }

        var ys = Cluster(horizontal).OrderDescending().ToArray();
        var xs = Cluster(vertical).Order().ToArray();
        return ys.Length >= 3 && xs.Length >= 3 ? new Grid(xs, ys) : null;
    }

    private static List<double> Cluster(List<double> values)
    {
        var result = new List<double>();
        foreach (var value in values.Order())
        {
            if (result.Count == 0 || value - result[^1] > 2)
            {
                result.Add(value);
            }
        }

        return result;
    }

    private static List<List<Word>> GroupLines(List<Word> words)
    {
        var lines = new List<List<Word>>();
        foreach (var word in words.OrderByDescending(w => w.BoundingBox.Centroid.Y).ThenBy(w => w.BoundingBox.Left))
        {
            var line = lines.FirstOrDefault(l => Math.Abs(l[0].BoundingBox.Centroid.Y - word.BoundingBox.Centroid.Y) < Math.Max(2, word.BoundingBox.Height * 0.5));
            if (line is null)
            {
                lines.Add([word]);
            }
            else
            {
                line.Add(word);
            }
        }

        return [.. lines.Select(l => l.OrderBy(w => w.BoundingBox.Left).ToList())];
    }

    [GeneratedRegex(@"[a-z0-9_\-]+(?:\s*\.\s*[a-z0-9_\-]+)*\s*@\s*[a-z0-9\-]+(?:\s*\.\s*[a-z0-9\-]+)+")]
    private static partial Regex EmailSplit();

    [GeneratedRegex(@"\bwww\s*\.\s*[a-z0-9\-]+(?:\s*\.\s*[a-z0-9\-]+)+")]
    private static partial Regex WwwSplit();

    [GeneratedRegex(@"\b([a-z0-9\-]+)\s*\.\s*(ru|com|org|net|su|рф)\b")]
    private static partial Regex DomainSplit();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [LoggerMessage(Level = LogLevel.Information, Message = "{File}: {Pages} {Kind}, {Units} text blocks")]
    private static partial void LogExtracted(ILogger logger, string file, int pages, int units, string kind);
}
