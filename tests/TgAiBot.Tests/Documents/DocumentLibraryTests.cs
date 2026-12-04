using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Ai;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;
using TgAiBot.Core.KnowledgeBase;
using TgAiBot.Tests.Infrastructure;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace TgAiBot.Tests.Documents;

public sealed class DocumentLibraryTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"tgaibot-docs-{Guid.NewGuid():N}");
    private readonly KnowledgeBaseOptions _options;
    private readonly DocumentLibrary _library;
    private readonly KnowledgeBaseProvider _provider;

    public DocumentLibraryTests()
    {
        _options = TestEnvironment.KnowledgeBaseOptions();
        _options.SourceDirectory = _folder;
        _options.SeedDirectory = TestEnvironment.SourceDirectory;
        var options = Options.Create(_options);
        IDocumentExtractor[] extractors =
        [
            new PptxExtractor(options, NullLogger<PptxExtractor>.Instance),
            new DocxExtractor(NullLogger<DocxExtractor>.Instance),
            new PdfExtractor(NullLogger<PdfExtractor>.Instance),
        ];
        var store = new SqliteKnowledgeStore(options, NullLogger<SqliteKnowledgeStore>.Instance);
        var builder = new KnowledgeBaseBuilder(extractors, new Chunker(options), store, options, NullLogger<KnowledgeBaseBuilder>.Instance);
        _provider = new KnowledgeBaseProvider(builder, store, options, NullLogger<KnowledgeBaseProvider>.Instance);
        _library = new DocumentLibrary(_provider, extractors, options, NullLogger<DocumentLibrary>.Instance);
    }

    [Fact]
    public async Task Working_folder_is_seeded_and_documents_can_be_added_and_deleted()
    {
        var initial = await _provider.InitializeAsync(false, TestContext.Current.CancellationToken);
        Assert.Equal(2, initial.DocumentCount);
        Assert.Equal(2, _library.List().Count);

        await using var pdf = new MemoryStream(CreatePdf("Dormitory is provided to all non-resident students."));
        var added = await _library.AddAsync("../Правила общежития.pdf", pdf, TestContext.Current.CancellationToken);

        Assert.Equal("Правила общежития.pdf", added.FileName);
        Assert.False(added.Replaced);
        Assert.Equal(3, added.Build.DocumentCount);
        var chunk = Assert.Single(_provider.Current.Chunks, c => c.Chunk.Location.DocumentType == DocumentType.Pdf).Chunk;
        Assert.Equal("«Правила общежития.pdf», страница 1", chunk.Location.ToDisplayString());
        Assert.Contains("non-resident", chunk.Text, StringComparison.Ordinal);

        var afterDelete = await _library.DeleteAsync("Правила общежития.pdf", TestContext.Current.CancellationToken);
        Assert.Equal(2, afterDelete.DocumentCount);
    }

    [Fact]
    public async Task Invalid_uploads_are_rejected()
    {
        await _provider.InitializeAsync(false, TestContext.Current.CancellationToken);
        Assert.NotNull(_library.Precheck("notes.txt", 10));
        Assert.NotNull(_library.Precheck("big.pdf", 30L * 1024 * 1024));
        Assert.Null(_library.Precheck("ok.docx", 1000));

        await using var garbage = new MemoryStream([1, 2, 3, 4]);
        await Assert.ThrowsAsync<DocumentRejectedException>(() => _library.AddAsync("broken.docx", garbage, TestContext.Current.CancellationToken));
        Assert.Equal(2, _library.List().Count);
    }

    [Fact]
    public async Task Last_document_cannot_be_deleted()
    {
        await _provider.InitializeAsync(false, TestContext.Current.CancellationToken);
        await _library.DeleteAsync(TestEnvironment.BookletName, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<DocumentRejectedException>(() =>
            _library.DeleteAsync(TestEnvironment.PresentationName, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(HttpStatusCode.PaymentRequired, "", true)]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":\"Billing account is not active\"}", true)]
    [InlineData(HttpStatusCode.TooManyRequests, "{\"error\":\"quota exceeded\"}", true)]
    [InlineData(HttpStatusCode.TooManyRequests, "{\"error\":\"rate limit\"}", false)]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":\"permission denied\"}", false)]
    public void Billing_errors_are_recognized(HttpStatusCode status, string body, bool expected)
    {
        Assert.Equal(expected, YandexAiService.IsBillingProblem(status, body));
    }

    private static byte[] CreatePdf(string text)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        page.AddText(text, 12, new UglyToad.PdfPig.Core.PdfPoint(50, 700), font);
        return builder.Build();
    }

    public void Dispose()
    {
        _library.Dispose();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }

        File.Delete(_options.DatabasePath);
    }
}
