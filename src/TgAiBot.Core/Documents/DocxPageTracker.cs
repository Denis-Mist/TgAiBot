using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Wordprocessing;
using WText = DocumentFormat.OpenXml.Wordprocessing.Text;

namespace TgAiBot.Core.Documents;

/// <summary>Result of page detection for a .docx document.</summary>
public sealed record DocxPageMap(bool IsReliable, int? PageCount, IReadOnlyList<int> PageOfBlock, string Description);

/// <summary>
/// Determines physical pages of a .docx without rendering it.
/// OpenXML has no pages; we combine three independent signals:
/// 1) hard breaks — section breaks of type nextPage/oddPage/evenPage, page breaks, pageBreakBefore;
/// 2) w:lastRenderedPageBreak markers that Word writes when saving (where Word actually started pages);
/// 3) the page count Word saved in docProps/app.xml.
/// Pages are trusted only when the signals agree; otherwise no page numbers are produced.
/// (Rendering via LibreOffice was rejected: with substituted fonts it produced 4 pages instead of 2
/// for the booklet and mixed up overlapping text boxes.)
/// </summary>
public static class DocxPageTracker
{
    public static DocxPageMap Analyze(Body body, IReadOnlyList<OpenXmlElement> blocks, int? savedPageCount)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(blocks);

        var sections = SectionStartTypes(body);
        var pageOfBlock = new int[blocks.Count];
        var structuralBreakBlocks = new List<int>();
        var renderedBreakBlocks = new List<int>();

        var page = 1;
        var sectionIndex = 0;
        var pendingBreak = false;
        var hasContentOnPage = false;

        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            var hasContent = HasRuns(block);

            if (block is Paragraph { ParagraphProperties.PageBreakBefore: { } pbb } &&
                (pbb.Val is null || pbb.Val.Value))
            {
                pendingBreak = true;
            }

            if (pendingBreak && hasContent)
            {
                if (hasContentOnPage)
                {
                    page++;
                    structuralBreakBlocks.Add(i);
                }

                pendingBreak = false;
                hasContentOnPage = false;
            }

            pageOfBlock[i] = page;
            if (hasContent)
            {
                hasContentOnPage = true;
            }

            if (block.Descendants<LastRenderedPageBreak>().Any() && hasContentOnPage && i > 0)
            {
                renderedBreakBlocks.Add(i);
            }

            // Explicit page breaks inside the paragraph: following content goes to the next page.
            if (block.Descendants<Break>().Any(b => b.Type?.Value == BreakValues.Page))
            {
                pendingBreak = true;
            }

            if (block is Paragraph { ParagraphProperties.SectionProperties: not null })
            {
                sectionIndex++;
                if (sectionIndex < sections.Count && StartsNewPage(sections[sectionIndex]))
                {
                    pendingBreak = true;
                }
            }
        }

        var structuralPages = page;
        renderedBreakBlocks = renderedBreakBlocks.Distinct().ToList();

        var countAgrees = savedPageCount is null || savedPageCount == structuralPages;
        var markersAgree = renderedBreakBlocks.Count == 0
            ? savedPageCount is not null
            : renderedBreakBlocks.SequenceEqual(structuralBreakBlocks);

        var description =
            $"structural={structuralPages}, saved={savedPageCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"}, " +
            $"renderedBreaks=[{string.Join(',', renderedBreakBlocks)}], hardBreaks=[{string.Join(',', structuralBreakBlocks)}]";

        return countAgrees && markersAgree
            ? new DocxPageMap(true, structuralPages, pageOfBlock, "word-layout-markers; " + description)
            : new DocxPageMap(false, null, pageOfBlock, "signals-disagree; " + description);
    }

    /// <summary>Start types of all sections in document order (the last section is described by body/sectPr).</summary>
    private static List<SectionMarkValues?> SectionStartTypes(Body body)
    {
        var result = new List<SectionMarkValues?>();
        foreach (var sectPr in body.Descendants<SectionProperties>())
        {
            result.Add(sectPr.GetFirstChild<SectionType>()?.Val?.Value);
        }

        return result;
    }

    /// <summary>A section without w:type starts on a new page (OOXML default nextPage).</summary>
    private static bool StartsNewPage(SectionMarkValues? type) =>
        type is null || type == SectionMarkValues.NextPage || type == SectionMarkValues.OddPage ||
        type == SectionMarkValues.EvenPage;

    private static bool HasRuns(OpenXmlElement block) =>
        block.Descendants<WText>().Any(t => !string.IsNullOrWhiteSpace(t.Text)) ||
        block.Descendants<Drawing>().Any();
}
