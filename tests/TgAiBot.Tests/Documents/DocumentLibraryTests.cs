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
        var options = Options.Create(_options);
        IDocumentExtractor[] extractors =
        [
            new MarkdownExtractor(NullLogger<MarkdownExtractor>.Instance),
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
    public async Task Knowledge_base_starts_empty_and_documents_can_be_added_and_deleted_one_by_one()
    {
        var ct = TestContext.Current.CancellationToken;
        var initial = await _provider.InitializeAsync(false, ct);
        Assert.Equal(0, initial.DocumentCount);
        Assert.Empty(_provider.Current.Chunks);
        Assert.Empty(_library.List());

        // Several uploads in a row, each confirmed separately.
        foreach (var path in new[] { TestEnvironment.BookletPath, TestEnvironment.PresentationPath })
        {
            await using var file = File.OpenRead(path);
            var result = await _library.AddAsync(Path.GetFileName(path), file, ct);
            Assert.False(result.Replaced);
            Assert.True(result.TextBlocks > 0);
        }

        await using var pdf = new MemoryStream(CreatePdf("Dormitory is provided to all non-resident students."));
        var added = await _library.AddAsync("../Правила общежития.pdf", pdf, ct);

        Assert.Equal("Правила общежития.pdf", added.FileName);
        Assert.Equal(3, added.Build.DocumentCount);
        Assert.Equal(1, added.Build.Added);
        var chunk = Assert.Single(_provider.Current.Chunks, c => c.Chunk.Location.DocumentType == DocumentType.Pdf).Chunk;
        Assert.Equal("«Правила общежития.pdf», страница 1", chunk.Location.ToDisplayString());
        Assert.Contains("non-resident", chunk.Text, StringComparison.Ordinal);

        // Every document can be deleted, including the last one.
        foreach (var document in _library.List())
        {
            await _library.DeleteAsync(document.FileName, ct);
        }

        Assert.Empty(_library.List());
        Assert.Empty(_provider.Current.Chunks);
    }

    [Fact]
    public async Task Markdown_upload_replaces_its_original_in_the_index()
    {
        var ct = TestContext.Current.CancellationToken;
        await _provider.InitializeAsync(false, ct);
        await using (var docx = File.OpenRead(TestEnvironment.BookletPath))
        {
            await _library.AddAsync(TestEnvironment.BookletName, docx, ct);
        }

        Assert.All(_provider.Current.Chunks, c => Assert.Equal(DocumentType.Docx, c.Chunk.FileType));

        var markdown = $"""
            ---
            title: Буклет
            replaces: {TestEnvironment.BookletName}
            ---
            <!-- source: {TestEnvironment.BookletName}, page: 2 -->
            ## Стоимость
            Стоимость обучения — 999 999 рублей в год.
            """;
        await using var md = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(markdown));
        var result = await _library.AddAsync("буклет.md", md, ct);

        Assert.Equal([TestEnvironment.BookletName], result.Build.Replaced);
        Assert.Equal(1, result.Build.DocumentCount);
        var chunk = Assert.Single(_provider.Current.Chunks).Chunk;
        Assert.Equal(DocumentType.Markdown, chunk.FileType);
        Assert.Equal("буклет.md", chunk.SourceFile);
        Assert.Equal($"«{TestEnvironment.BookletName}», страница 2", chunk.Location.ToDisplayString());
        Assert.True(_library.List().Single(d => d.FileName == TestEnvironment.BookletName).IsReplaced);
    }

    [Fact]
    public async Task Invalid_uploads_are_rejected()
    {
        await _provider.InitializeAsync(false, TestContext.Current.CancellationToken);
        Assert.NotNull(_library.Precheck("program.exe", 10));
        Assert.NotNull(_library.Precheck("big.pdf", 30L * 1024 * 1024));
        Assert.Null(_library.Precheck("ok.docx", 1000));
        Assert.Null(_library.Precheck("notes.md", 1000));
        Assert.Null(_library.Precheck("notes.txt", 1000));

        await using var garbage = new MemoryStream([1, 2, 3, 4]);
        await Assert.ThrowsAsync<DocumentRejectedException>(() => _library.AddAsync("broken.docx", garbage, TestContext.Current.CancellationToken));
        Assert.Empty(_library.List());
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
