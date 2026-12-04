using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.Logging;
using TgAiBot.Core.Text;
using WText = DocumentFormat.OpenXml.Wordprocessing.Text;

namespace TgAiBot.Core.Documents;

/// <summary>
/// Extracts a .docx document in reading order: headings build section titles, list items are kept as
/// bullet lines, text boxes are read once (mc:Fallback copies are ignored), tables are read row by row.
/// Page numbers are taken from Word layout markers via <see cref="DocxPageTracker"/>; when the markers
/// disagree the page is left empty and the section title is used as the source reference.
/// </summary>
public sealed class DocxExtractor(ILogger<DocxExtractor> logger) : IDocumentExtractor
{
    private const int PseudoHeadingLevel = 9;
    private const int MaxPseudoHeadingLength = 80;

    public bool CanHandle(string filePath) =>
        string.Equals(Path.GetExtension(filePath), ".docx", StringComparison.OrdinalIgnoreCase);

    public async Task<ExtractedDocument> ExtractAsync(string filePath, CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
        var fileName = Path.GetFileName(filePath);
        using var stream = new MemoryStream(bytes, writable: false);
        using var document = WordprocessingDocument.Open(stream, false);

        var body = document.MainDocumentPart?.Document?.Body
            ?? throw new InvalidDataException($"'{fileName}' does not contain a document body.");
        var styles = StyleInfo.Load(document.MainDocumentPart!.StyleDefinitionsPart?.Styles);
        var savedPageCount = ReadSavedPageCount(document);

        var blocks = FlattenBlocks(body).ToList();
        var pages = DocxPageTracker.Analyze(body, blocks, savedPageCount);
        var warnings = new List<string>();
        if (!pages.IsReliable)
        {
            warnings.Add($"Номера страниц не определены надёжно: {pages.Description}");
        }

        var units = new List<ContentUnit>();
        var seenTexts = new HashSet<string>(StringComparer.Ordinal);
        var main = new SectionBuilder(fileName, units, seenTexts);

        for (var i = 0; i < blocks.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int? page = pages.IsReliable ? pages.PageOfBlock[i] : null;
            switch (blocks[i])
            {
                case Paragraph paragraph:
                    main.SetPage(page);
                    AddParagraph(main, paragraph, styles);

                    // Text boxes anchored in the paragraph are separate reading flows.
                    foreach (var textBox in TextBoxes(paragraph))
                    {
                        var boxBuilder = new SectionBuilder(fileName, units, seenTexts);
                        boxBuilder.SetPage(page);
                        foreach (var boxParagraph in textBox.Descendants<Paragraph>())
                        {
                            AddParagraph(boxBuilder, boxParagraph, styles);
                        }

                        boxBuilder.Flush();
                    }

                    break;
                case Table table:
                    main.SetPage(page);
                    main.Flush();
                    foreach (var row in TableRows(table))
                    {
                        main.AddStandalone(row, ContentKind.TableRow);
                    }

                    break;
            }
        }

        main.Flush();
        logger.LogInformation(
            "DOCX {File}: {Units} content units, pages: {Pages} ({Method})",
            fileName, units.Count, pages.IsReliable ? pages.PageCount : null, pages.Description);
        return new ExtractedDocument(
            fileName, DocumentType.Docx, pages.IsReliable ? pages.PageCount : null, pages.Description, units,
            warnings);
    }

    /// <summary>Top-level paragraphs and tables in reading order (content controls are unwrapped).</summary>
    internal static IEnumerable<OpenXmlElement> FlattenBlocks(OpenXmlElement container)
    {
        foreach (var child in container.ChildElements)
        {
            switch (child)
            {
                case Paragraph or Table:
                    yield return child;
                    break;
                case SdtBlock sdt when sdt.SdtContentBlock is not null:
                    foreach (var nested in FlattenBlocks(sdt.SdtContentBlock))
                    {
                        yield return nested;
                    }

                    break;
            }
        }
    }

    private static void AddParagraph(SectionBuilder builder, Paragraph paragraph, StyleInfo styles)
    {
        var text = TextCleaner.CleanDocumentText(OwnText(paragraph));
        if (text.Length == 0)
        {
            return;
        }

        var properties = paragraph.ParagraphProperties;
        var isListItem = properties?.NumberingProperties?.NumberingId?.Val?.Value is > 0;
        var level = properties?.OutlineLevel?.Val?.Value is { } direct && direct < 9
            ? direct
            : styles.OutlineLevel(properties?.ParagraphStyleId?.Val?.Value);

        if (level is not null && !isListItem)
        {
            builder.StartSection(text.Replace('\n', ' '), level.Value);
        }
        else if (!isListItem && IsPseudoHeading(text))
        {
            builder.StartSection(text, PseudoHeadingLevel);
        }
        else
        {
            builder.AddLine(isListItem ? "• " + text.Replace("\n", " ", StringComparison.Ordinal) : text,
                isListItem);
        }
    }

    /// <summary>Short label lines like «Форма обучения:» or «Что мы получим?» act as headings.</summary>
    private static bool IsPseudoHeading(string text) =>
        text.Length <= MaxPseudoHeadingLength && !text.Contains('\n', StringComparison.Ordinal) &&
        (text.EndsWith(':') || text.EndsWith('?'));

    /// <summary>Text of the paragraph itself, without text boxes and without mc:Fallback duplicates.</summary>
    internal static string OwnText(Paragraph paragraph)
    {
        var sb = new StringBuilder();
        foreach (var element in paragraph.Descendants())
        {
            if (element is not (WText or TabChar or Break or CarriageReturn) || IsInsideTextBoxOrFallback(element,
                    paragraph))
            {
                continue;
            }

            switch (element)
            {
                case WText t:
                    sb.Append(t.Text);
                    break;
                case TabChar:
                    sb.Append(' ');
                    break;
                case Break br when br.Type?.Value != BreakValues.Page && br.Type?.Value != BreakValues.Column:
                case CarriageReturn:
                    sb.Append('\n');
                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>Text box contents anchored in the paragraph; copies inside mc:Fallback are skipped.</summary>
    internal static IEnumerable<TextBoxContent> TextBoxes(Paragraph paragraph) =>
        paragraph.Descendants<TextBoxContent>()
            .Where(box => !box.Ancestors<AlternateContentFallback>().Any())
            .Where(box => !box.Ancestors<TextBoxContent>().Any());

    private static bool IsInsideTextBoxOrFallback(OpenXmlElement element, OpenXmlElement root)
    {
        for (var parent = element.Parent; parent is not null && !ReferenceEquals(parent, root); parent = parent.Parent)
        {
            if (parent is TextBoxContent or AlternateContentFallback)
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> TableRows(Table table)
    {
        var rows = table.Elements<TableRow>()
            .Select(r => r.Elements<TableCell>()
                .Select(c => TextCleaner.CleanDocumentText(string.Join('\n',
                    c.Elements<Paragraph>().Select(OwnText))).Replace('\n', ' '))
                .ToList())
            .Where(cells => cells.Any(c => c.Length > 0))
            .ToList();
        if (rows.Count == 0)
        {
            yield break;
        }

        var header = rows[0];
        if (rows.Count == 1)
        {
            yield return string.Join("; ", header);
            yield break;
        }

        foreach (var row in rows.Skip(1))
        {
            var pairs = row
                .Select((value, i) => (value, name: i < header.Count && header[i].Length > 0 ? header[i] : $"Столбец {i + 1}"))
                .Where(x => x.value.Length > 0)
                .Select(x => $"{x.name}: {x.value}");
            yield return string.Join("; ", pairs);
        }
    }

    private static int? ReadSavedPageCount(WordprocessingDocument document)
    {
        var pages = document.ExtendedFilePropertiesPart?.Properties?.Pages?.Text;
        return int.TryParse(pages, out var value) && value > 0 ? value : null;
    }

    /// <summary>Accumulates paragraphs under the current heading path into content units.</summary>
    private sealed class SectionBuilder(string fileName, List<ContentUnit> units, HashSet<string> seenTexts)
    {
        private readonly List<(int Level, string Title)> _headings = [];
        private readonly List<string> _lines = [];
        private bool _hasList;
        private int? _page;
        private int? _sectionPage;

        public void SetPage(int? page)
        {
            if (page != _page && _lines.Count > 0)
            {
                Flush();
            }

            _page = page;
        }

        public void StartSection(string title, int level)
        {
            Flush();
            _headings.RemoveAll(h => h.Level >= level);
            _headings.Add((level, title));
        }

        public void AddLine(string line, bool isListItem)
        {
            if (_lines.Count == 0)
            {
                _sectionPage = _page;
            }

            _lines.Add(line);
            _hasList |= isListItem;
        }

        public void AddStandalone(string text, ContentKind kind)
        {
            Emit(text, kind, _page);
        }

        public void Flush()
        {
            if (_lines.Count > 0)
            {
                Emit(string.Join('\n', _lines), _hasList ? ContentKind.List : ContentKind.Text, _sectionPage);
            }

            _lines.Clear();
            _hasList = false;
        }

        private void Emit(string text, ContentKind kind, int? page)
        {
            var title = _headings.Count == 0 ? null : string.Join(" / ", _headings.Select(h => h.Title));
            var key = (title ?? string.Empty) + "\u0001" + text;
            if (!seenTexts.Add(key))
            {
                return; // the same text box can be stored twice (mc:Choice + VML); keep one copy
            }

            units.Add(new ContentUnit(new SourceLocation(fileName, DocumentType.Docx, null, page, title), text, kind));
        }
    }

    /// <summary>Outline levels of paragraph styles (heading 1..9), following basedOn chains.</summary>
    private sealed class StyleInfo
    {
        private readonly Dictionary<string, Style> _styles;

        private StyleInfo(Dictionary<string, Style> styles) => _styles = styles;

        public static StyleInfo Load(Styles? styles) =>
            new(styles?.Elements<Style>()
                    .Where(s => s.StyleId?.Value is not null)
                    .GroupBy(s => s.StyleId!.Value!)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal)
                ?? new Dictionary<string, Style>(StringComparer.Ordinal));

        public int? OutlineLevel(string? styleId)
        {
            for (var depth = 0; styleId is not null && depth < 10; depth++)
            {
                if (!_styles.TryGetValue(styleId, out var style))
                {
                    return null;
                }

                if (style.StyleParagraphProperties?.OutlineLevel?.Val?.Value is { } level && level < 9)
                {
                    return level;
                }

                var name = style.StyleName?.Val?.Value;
                if (name is not null && name.StartsWith("heading ", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(name.AsSpan(8), out var number) && number is >= 1 and <= 9)
                {
                    return number - 1;
                }

                styleId = style.BasedOn?.Val?.Value;
            }

            return null;
        }
    }
}
