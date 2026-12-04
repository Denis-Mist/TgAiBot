namespace TgAiBot.Core.Documents;

public enum DocumentType
{
    Pptx,
    Docx,
    Pdf,
    Markdown,
}

public enum ContentKind
{
    Text,
    List,
    TableRow,
}

/// <summary>Whom the content is about. Competitor data must never be presented as GUU data.</summary>
public enum ContentEntity
{
    Program,
    Competitor,
}

/// <summary>Where a piece of content comes from. Page/slide are null when they cannot be determined reliably.</summary>
public sealed record SourceLocation(
    string DocumentName,
    DocumentType DocumentType,
    int? SlideNumber,
    int? PageNumber,
    string? SectionTitle)
{
    /// <summary>Human readable reference, e.g. «file.docx», страница 1.</summary>
    public string ToDisplayString()
    {
        var name = $"«{DocumentName}»";
        if (SlideNumber is { } slide)
        {
            return $"{name}, слайд {slide}";
        }

        if (PageNumber is { } page)
        {
            return $"{name}, страница {page}";
        }

        return string.IsNullOrWhiteSpace(SectionTitle) ? name : $"{name}, раздел «{SectionTitle}»";
    }
}

/// <summary>An atomic piece of extracted content (paragraph group, list, table row) with its location.</summary>
public sealed record ContentUnit(
    SourceLocation Location,
    string Text,
    ContentKind Kind,
    ContentEntity Entity = ContentEntity.Program,
    string? EntityName = null);

/// <summary>Result of extracting one document.</summary>
public sealed record ExtractedDocument(
    string FileName,
    DocumentType DocumentType,
    int? PageCount,
    string PageDetection,
    IReadOnlyList<ContentUnit> Units,
    IReadOnlyList<string> Warnings);

/// <summary>A searchable fragment of the knowledge base.</summary>
public sealed record KnowledgeChunk(
    int Id,
    SourceLocation Location,
    string Text,
    ContentKind Kind,
    ContentEntity Entity,
    string? EntityName,
    int Ordinal,
    string? FileName = null,
    DocumentType? FileType = null)
{
    /// <summary>The indexed file the fragment comes from (an .md file may cite another original document).</summary>
    public string SourceFile => FileName ?? Location.DocumentName;
}
