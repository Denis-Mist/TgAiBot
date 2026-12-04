using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.ExtendedProperties;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using WText = DocumentFormat.OpenXml.Wordprocessing.Text;
using TgAiBot.Tests.Infrastructure;

namespace TgAiBot.Tests.Documents;

public class DocxPageTrackerTests
{
    [Fact]
    public async Task Pages_are_assigned_when_hard_breaks_markers_and_saved_count_agree()
    {
        var path = CreateDocx(savedPages: 2, renderedMarker: true);
        try
        {
            var document = await TestEnvironment.Docx().ExtractAsync(path, TestContext.Current.CancellationToken);

            Assert.Equal(2, document.PageCount);
            Assert.Equal(1, Assert.Single(document.Units, u => u.Text.Contains("Первая", StringComparison.Ordinal)).Location.PageNumber);
            Assert.Equal(2, Assert.Single(document.Units, u => u.Text.Contains("Вторая", StringComparison.Ordinal)).Location.PageNumber);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Pages_are_omitted_when_saved_page_count_disagrees()
    {
        var path = CreateDocx(savedPages: 5, renderedMarker: true);
        try
        {
            var document = await TestEnvironment.Docx().ExtractAsync(path, TestContext.Current.CancellationToken);

            Assert.Null(document.PageCount);
            Assert.StartsWith("signals-disagree", document.PageDetection, StringComparison.Ordinal);
            Assert.NotEmpty(document.Warnings);
            Assert.All(document.Units, u => Assert.Null(u.Location.PageNumber));
            var unit = Assert.Single(document.Units, u => u.Text.Contains("Вторая", StringComparison.Ordinal));
            Assert.Equal("«test.docx», раздел «Раздел два»",
                unit.Location.ToDisplayString().Replace(Path.GetFileName(path), "test.docx", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Pages_are_omitted_without_any_word_layout_information()
    {
        var path = CreateDocx(savedPages: null, renderedMarker: false);
        try
        {
            var document = await TestEnvironment.Docx().ExtractAsync(path, TestContext.Current.CancellationToken);

            Assert.Null(document.PageCount);
            Assert.All(document.Units, u => Assert.Null(u.Location.PageNumber));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Pages_are_assigned_from_saved_count_when_word_did_not_write_markers()
    {
        var path = CreateDocx(savedPages: 2, renderedMarker: false);
        try
        {
            var document = await TestEnvironment.Docx().ExtractAsync(path, TestContext.Current.CancellationToken);

            Assert.Equal(2, document.PageCount);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string CreateDocx(int? savedPages, bool renderedMarker)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tgaibot-{Guid.NewGuid():N}.docx");
        using (var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            var secondPageRun = new Run();
            if (renderedMarker)
            {
                secondPageRun.Append(new LastRenderedPageBreak());
            }

            secondPageRun.Append(new WText("Раздел два"));

            main.Document = new Document(new Body(
                Heading("Раздел один"),
                new Paragraph(new Run(new WText("Первая страница"))),
                new Paragraph(new Run(new Break { Type = BreakValues.Page })),
                new Paragraph(new ParagraphProperties(new OutlineLevel { Val = 0 }), secondPageRun),
                new Paragraph(new Run(new WText("Вторая страница"))),
                new SectionProperties()));

            if (savedPages is not null)
            {
                var app = document.AddExtendedFilePropertiesPart();
                app.Properties = new Properties(new Pages(savedPages.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
        }

        return path;
    }

    private static Paragraph Heading(string text) =>
        new(new ParagraphProperties(new OutlineLevel { Val = 0 }), new Run(new WText(text)));
}
