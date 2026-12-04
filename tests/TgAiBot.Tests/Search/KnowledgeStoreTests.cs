using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Documents;
using TgAiBot.Core.KnowledgeBase;
using TgAiBot.Core.Text;
using TgAiBot.Tests.Infrastructure;

namespace TgAiBot.Tests.Search;

public sealed class KnowledgeStoreTests : IDisposable
{
    private readonly TgAiBot.Core.Configuration.KnowledgeBaseOptions _options = TestEnvironment.KnowledgeBaseOptions();

    [Fact]
    public async Task Index_is_built_once_and_reused_until_forced()
    {
        var builder = CreateBuilder(out var store);
        var first = await builder.EnsureBuiltAsync(force: false, TestContext.Current.CancellationToken);
        var second = await builder.EnsureBuiltAsync(force: false, TestContext.Current.CancellationToken);
        var forced = await builder.EnsureBuiltAsync(force: true, TestContext.Current.CancellationToken);

        Assert.True(first.Rebuilt);
        Assert.Equal(2, first.DocumentCount);
        Assert.True(first.ChunkCount > 10);
        Assert.False(second.Rebuilt);
        Assert.Equal(first.Version, second.Version);
        Assert.True(forced.Rebuilt);
        Assert.Equal(first.Version, await store.GetVersionAsync(TestContext.Current.CancellationToken));

        var chunks = await store.LoadChunksAsync(TestContext.Current.CancellationToken);
        Assert.Equal(first.ChunkCount, chunks.Count);
        Assert.All(chunks, c => Assert.False(string.IsNullOrWhiteSpace(c.Text)));
    }

    [Fact]
    public async Task Missing_database_has_no_version()
    {
        var store = new SqliteKnowledgeStore(Options.Create(_options), NullLogger<SqliteKnowledgeStore>.Instance);
        Assert.Null(await store.GetVersionAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Full_text_search_finds_stems_with_prefix()
    {
        var builder = CreateBuilder(out var store);
        await builder.EnsureBuiltAsync(force: false, TestContext.Current.CancellationToken);
        var dictionary = SynonymDictionary.Parse("""{"concepts":[]}""");
        var query = QueryAnalyzer.Analyze("бюджетные места", dictionary);

        var hits = await store.SearchAsync(Retriever.BuildMatchExpression(query), 10, TestContext.Current.CancellationToken);

        Assert.NotEmpty(hits);
    }

    [Fact]
    public void Match_expression_quotes_terms_and_uses_prefixes()
    {
        var dictionary = SynonymDictionary.Parse("""{"concepts":[{"name":"address","terms":["адрес","станция метро"]}]}""");
        var query = QueryAnalyzer.Analyze("Какой адрес \"ГУУ\"?", dictionary);

        var expression = Retriever.BuildMatchExpression(query);

        Assert.Contains("\"адрес\"*", expression, StringComparison.Ordinal);
        Assert.Contains("(\"станц\"* AND \"метр\"*)", expression, StringComparison.Ordinal);
        Assert.Contains("\"гу\"", expression, StringComparison.Ordinal);
        Assert.DoesNotContain("\"\"", expression, StringComparison.Ordinal);
    }

    private KnowledgeBaseBuilder CreateBuilder(out SqliteKnowledgeStore store)
    {
        var options = Options.Create(_options);
        store = new SqliteKnowledgeStore(options, NullLogger<SqliteKnowledgeStore>.Instance);
        IDocumentExtractor[] extractors =
        [
            new PptxExtractor(options, NullLogger<PptxExtractor>.Instance),
            new DocxExtractor(NullLogger<DocxExtractor>.Instance),
        ];
        return new KnowledgeBaseBuilder(extractors, new Chunker(options), store, options, NullLogger<KnowledgeBaseBuilder>.Instance);
    }

    public void Dispose()
    {
        if (File.Exists(_options.DatabasePath))
        {
            File.Delete(_options.DatabasePath);
        }
    }
}
