namespace TgAiBot.Core.Documents;

/// <summary>Extracts structured content from one document format.</summary>
public interface IDocumentExtractor
{
    bool CanHandle(string filePath);

    Task<ExtractedDocument> ExtractAsync(string filePath, CancellationToken cancellationToken);
}
