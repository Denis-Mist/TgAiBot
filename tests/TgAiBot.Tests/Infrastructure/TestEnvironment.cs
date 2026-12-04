using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;

namespace TgAiBot.Tests.Infrastructure;

/// <summary>Paths and factories shared by tests. The two real source documents are copied to the test output.</summary>
internal static class TestEnvironment
{
    public const string PresentationName = "Презентации_ОП_для раздатки.pptx";
    public const string BookletName = "Менеджмент_организации_буклет2027.docx";

    public static string SourceDirectory => Path.Combine(AppContext.BaseDirectory, "knowledge", "source");

    public static string SynonymsPath => Path.Combine(AppContext.BaseDirectory, "knowledge", "synonyms.json");

    public static string PresentationPath => Path.Combine(SourceDirectory, PresentationName);

    public static string BookletPath => Path.Combine(SourceDirectory, BookletName);

    public static KnowledgeBaseOptions KnowledgeBaseOptions(bool includeNotes = false) => new()
    {
        SourceDirectory = SourceDirectory,
        SynonymsPath = SynonymsPath,
        DatabasePath = Path.Combine(Path.GetTempPath(), $"tgaibot-test-{Guid.NewGuid():N}.db"),
        StateDatabasePath = Path.Combine(Path.GetTempPath(), $"tgaibot-state-{Guid.NewGuid():N}.db"),
        SeedDirectory = null,
        IncludeSpeakerNotes = includeNotes,
    };

    public static PptxExtractor Pptx(bool includeNotes = false) =>
        new(Options.Create(KnowledgeBaseOptions(includeNotes)), NullLogger<PptxExtractor>.Instance);

    public static DocxExtractor Docx() => new(NullLogger<DocxExtractor>.Instance);

    public static Task<ExtractedDocument> ExtractPresentationAsync(bool includeNotes = false) =>
        Pptx(includeNotes).ExtractAsync(PresentationPath, TestContext.Current.CancellationToken);

    public static Task<ExtractedDocument> ExtractBookletAsync() =>
        Docx().ExtractAsync(BookletPath, TestContext.Current.CancellationToken);
}
