using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Text;
using A = DocumentFormat.OpenXml.Drawing;

namespace TgAiBot.Core.Documents;

/// <summary>
/// Extracts slides of a .pptx presentation. Slide numbers come from the slide order in presentation.xml
/// (sldIdLst), i.e. they match the numbers the user sees in PowerPoint. Tables are extracted row by row,
/// shapes are ordered top-to-bottom, left-to-right. Speaker notes are skipped unless enabled.
/// </summary>
public sealed class PptxExtractor(IOptions<KnowledgeBaseOptions> options, ILogger<PptxExtractor> logger)
    : IDocumentExtractor
{
    private const string CompetitorPrefix = "Конкурент (другой вуз, не ГУУ)";
    private const int MaxCaptionLength = 60;
    private const long MaxCaptionGap = 1_500_000; // EMU, about 4 cm

    public bool CanHandle(string filePath) =>
        string.Equals(Path.GetExtension(filePath), ".pptx", StringComparison.OrdinalIgnoreCase);

    public async Task<ExtractedDocument> ExtractAsync(string filePath, CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
        var fileName = Path.GetFileName(filePath);
        using var stream = new MemoryStream(bytes, writable: false);
        using var document = PresentationDocument.Open(stream, false);

        var presentationPart = document.PresentationPart
            ?? throw new InvalidDataException($"'{fileName}' does not contain a presentation part.");
        var slideIds = presentationPart.Presentation?.SlideIdList?.Elements<SlideId>().ToList() ?? [];

        var units = new List<ContentUnit>();
        var warnings = new List<string>();
        var slideNumber = 0;
        foreach (var slideId in slideIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            slideNumber++;
            var relationshipId = slideId.RelationshipId?.Value;
            if (relationshipId is null || presentationPart.GetPartById(relationshipId) is not SlidePart slidePart)
            {
                warnings.Add($"Слайд {slideNumber}: не найдена часть слайда.");
                continue;
            }

            var slide = slidePart.Slide;
            if (slide?.Show is { } show && !show.Value)
            {
                warnings.Add($"Слайд {slideNumber} скрыт и не индексируется.");
                continue;
            }

            ExtractSlide(fileName, slideNumber, slidePart, units, warnings);
        }

        logger.LogInformation(
            "PPTX {File}: {Slides} slides, {Units} content units extracted", fileName, slideNumber, units.Count);
        return new ExtractedDocument(fileName, DocumentType.Pptx, slideNumber, "slides", units, warnings);
    }

    private void ExtractSlide(
        string fileName, int slideNumber, SlidePart slidePart, List<ContentUnit> units, List<string> warnings)
    {
        var tree = slidePart.Slide?.CommonSlideData?.ShapeTree;
        if (tree is null)
        {
            return;
        }

        var items = new List<SlideItem>();
        CollectItems(tree, 0, 0, 0, 0, items);

        var title = items.Where(i => i.IsTitle && i.Text is not null).Select(i => i.Text!).FirstOrDefault();
        var ordered = items
            .Select((item, index) => (item, index))
            .OrderBy(x => x.item.Y)
            .ThenBy(x => x.item.X)
            .ThenBy(x => x.index)
            .Select(x => x.item)
            .ToList();

        title ??= ordered.FirstOrDefault(i => i.Text is not null && !IsNoise(i.Text))?.Text;
        var location = new SourceLocation(fileName, DocumentType.Pptx, slideNumber, null, title);

        var textItems = ordered
            .Where(i => i.Text is not null && !i.IsTitle && !IsNoise(i.Text) && i.Text != title)
            .ToList();
        var captions = PairCaptions(textItems);

        foreach (var item in ordered)
        {
            if (item.Table is not null)
            {
                units.AddRange(ExtractTable(item.Table, location));
                continue;
            }

            if (!textItems.Contains(item) || captions.ConsumedBodies.Contains(item))
            {
                continue;
            }

            var text = captions.Bodies.TryGetValue(item, out var body) ? $"{item.Text}: {body.Text}" : item.Text!;
            units.Add(new ContentUnit(location, text, ContentKind.Text));
        }

        if (options.Value.IncludeSpeakerNotes)
        {
            var notes = TextCleaner.CleanDocumentText(
                ParagraphsText(slidePart.NotesSlidePart?.NotesSlide?.Descendants<A.Paragraph>() ?? []));
            if (notes.Length > 0)
            {
                units.Add(new ContentUnit(location with { SectionTitle = $"{title} (заметки докладчика)" }, notes,
                    ContentKind.Text));
            }
        }

        if (items.Any(i => i.IsPicture))
        {
            warnings.Add($"Слайд {slideNumber}: содержит изображения (текст в изображениях не извлекается).");
        }
    }

    private static IEnumerable<ContentUnit> ExtractTable(A.Table table, SourceLocation location)
    {
        var rows = table.Elements<A.TableRow>()
            .Select(r => r.Elements<A.TableCell>()
                .Select(c => TextCleaner.CleanDocumentText(ParagraphsText(c.Descendants<A.Paragraph>()))
                    .Replace('\n', ' '))
                .ToList())
            .Where(cells => cells.Any(c => c.Length > 0))
            .ToList();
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
                    location, $"{CompetitorPrefix}: {competitor}. {text}", ContentKind.TableRow,
                    ContentEntity.Competitor, competitor);
            }
            else
            {
                yield return new ContentUnit(location, text, ContentKind.TableRow);
            }
        }
    }

    /// <summary>
    /// Slides often use a short caption shape («Для кого», «Отличие») above a separate text shape.
    /// Each short caption is paired with the nearest text shape below it that overlaps it horizontally,
    /// so the caption and its content end up in one line instead of being scattered by reading order.
    /// </summary>
    private static (Dictionary<SlideItem, SlideItem> Bodies, HashSet<SlideItem> ConsumedBodies) PairCaptions(
        List<SlideItem> items)
    {
        var bodies = new Dictionary<SlideItem, SlideItem>();
        var consumed = new HashSet<SlideItem>();
        foreach (var caption in items)
        {
            if (consumed.Contains(caption) || !caption.HasGeometry || caption.Text!.Length > MaxCaptionLength ||
                caption.Text.Contains('\n', StringComparison.Ordinal) || caption.Text.EndsWith('.'))
            {
                continue;
            }

            var captionBottom = caption.Y + caption.Height;
            var best = items
                .Where(other => !ReferenceEquals(other, caption) && other.HasGeometry && !consumed.Contains(other) &&
                                !bodies.ContainsKey(other) &&
                                other.Y >= captionBottom - (caption.Height / 2) &&
                                HorizontalOverlap(caption, other) >= 0.5)
                .OrderBy(other => other.Y - captionBottom)
                .FirstOrDefault();
            if (best is null || best.Y - captionBottom > MaxCaptionGap)
            {
                continue;
            }

            bodies[caption] = best;
            consumed.Add(best);
        }

        return (bodies, consumed);
    }

    private static double HorizontalOverlap(SlideItem a, SlideItem b)
    {
        var overlap = Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X);
        var narrower = Math.Min(a.Width, b.Width);
        return overlap <= 0 || narrower <= 0 ? 0 : (double)overlap / narrower;
    }

    /// <summary>Shape numbers like "1", "2" used as decorations carry no information.</summary>
    private static bool IsNoise(string text) => text.Length <= 3 && text.All(char.IsDigit);

    private static void CollectItems(
        OpenXmlCompositeElement container, long offsetX, long offsetY, long childOffsetX, long childOffsetY,
        List<SlideItem> items)
    {
        foreach (var element in container.ChildElements)
        {
            switch (element)
            {
                case Shape shape:
                {
                    var placeholder = shape.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties
                        ?.GetFirstChild<PlaceholderShape>();
                    var isTitle = placeholder?.Type?.Value is { } type &&
                                  (type == PlaceholderValues.Title || type == PlaceholderValues.CenteredTitle);
                    var text = shape.TextBody is null
                        ? string.Empty
                        : TextCleaner.CleanDocumentText(ParagraphsText(shape.TextBody.Elements<A.Paragraph>()));
                    var (x, y) = Position(shape.ShapeProperties?.Transform2D?.Offset, offsetX, offsetY,
                        childOffsetX, childOffsetY, isTitle);
                    var extents = shape.ShapeProperties?.Transform2D?.Extents;
                    items.Add(new SlideItem(x, y, text.Length > 0 ? text : null, null, isTitle, false)
                    {
                        Width = extents?.Cx?.Value ?? 0,
                        Height = extents?.Cy?.Value ?? 0,
                    });
                    break;
                }

                case GraphicFrame frame:
                {
                    var table = frame.Graphic?.GraphicData?.GetFirstChild<A.Table>();
                    if (table is not null)
                    {
                        var (x, y) = Position(frame.Transform?.Offset, offsetX, offsetY, childOffsetX,
                            childOffsetY, false);
                        items.Add(new SlideItem(x, y, null, table, false, false));
                    }

                    break;
                }

                case Picture picture:
                {
                    var (x, y) = Position(picture.ShapeProperties?.Transform2D?.Offset, offsetX, offsetY,
                        childOffsetX, childOffsetY, false);
                    items.Add(new SlideItem(x, y, null, null, false, true));
                    break;
                }

                case GroupShape group:
                {
                    var transform = group.GroupShapeProperties?.TransformGroup;
                    var (gx, gy) = Position(transform?.Offset, offsetX, offsetY, childOffsetX, childOffsetY, false);
                    CollectItems(group, gx, gy, transform?.ChildOffset?.X?.Value ?? 0,
                        transform?.ChildOffset?.Y?.Value ?? 0, items);
                    break;
                }
            }
        }
    }

    private static (long X, long Y) Position(
        A.Offset? offset, long offsetX, long offsetY, long childOffsetX, long childOffsetY, bool isTitle)
    {
        if (offset?.X is null || offset.Y is null)
        {
            // Placeholders may inherit their position from the layout: titles go first, others keep tree order.
            return isTitle ? (0, 0) : (long.MaxValue / 2, long.MaxValue / 2);
        }

        return (offsetX + offset.X.Value - childOffsetX, offsetY + offset.Y.Value - childOffsetY);
    }

    private static string ParagraphsText(IEnumerable<A.Paragraph> paragraphs) =>
        string.Join('\n', paragraphs.Select(ParagraphText));

    private static string ParagraphText(A.Paragraph paragraph)
    {
        var parts = new List<string>();
        foreach (var child in paragraph.ChildElements)
        {
            switch (child)
            {
                case A.Run run:
                    parts.Add(run.Text?.Text ?? string.Empty);
                    break;
                case A.Field field:
                    parts.Add(field.Text?.Text ?? string.Empty);
                    break;
                case A.Break:
                    parts.Add("\n");
                    break;
            }
        }

        return string.Concat(parts);
    }

    private sealed record SlideItem(long X, long Y, string? Text, A.Table? Table, bool IsTitle, bool IsPicture)
    {
        public long Width { get; init; }

        public long Height { get; init; }

        public bool HasGeometry => Width > 0 && Height > 0 && X < long.MaxValue / 4;
    }
}
