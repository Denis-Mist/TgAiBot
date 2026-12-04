using Microsoft.Extensions.Logging;
using TgAiBot.Core.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace TgAiBot.Core.Documents;

/// <summary>Extracts text of a PDF page by page (source = «страница N»). Pages without a text layer produce a warning.</summary>
public sealed partial class PdfExtractor(ILogger<PdfExtractor> logger) : IDocumentExtractor
{
    public bool CanHandle(string filePath) =>
        string.Equals(Path.GetExtension(filePath), ".pdf", StringComparison.OrdinalIgnoreCase);

    public Task<ExtractedDocument> ExtractAsync(string filePath, CancellationToken cancellationToken)
    {
        var fileName = Path.GetFileName(filePath);
        var units = new List<ContentUnit>();
        var warnings = new List<string>();
        using var document = PdfDocument.Open(filePath);
        foreach (var page in document.GetPages())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = TextCleaner.CleanDocumentText(ContentOrderTextExtractor.GetText(page));
            var paragraphs = text.Split(["\n\n", "\r\n\r\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(p => p.Length > 1)
                .ToList();
            if (paragraphs.Count == 0)
            {
                warnings.Add($"page {page.Number}: no text layer (scanned image?)");
                continue;
            }

            var location = new SourceLocation(fileName, DocumentType.Pdf, null, page.Number, null);
            units.AddRange(paragraphs.Select(p => new ContentUnit(location, p, ContentKind.Text)));
        }

        LogExtracted(logger, fileName, document.NumberOfPages, units.Count);
        return Task.FromResult(new ExtractedDocument(fileName, DocumentType.Pdf, document.NumberOfPages, "pdf-pages", units, warnings));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{File}: {Pages} pages, {Units} text blocks")]
    private static partial void LogExtracted(ILogger logger, string file, int pages, int units);
}
