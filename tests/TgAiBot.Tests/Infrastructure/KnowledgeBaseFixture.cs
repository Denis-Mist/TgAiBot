using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;
using TgAiBot.Core.KnowledgeBase;

namespace TgAiBot.Tests.Infrastructure;

/// <summary>Builds the real knowledge base from the two source documents once per test class.</summary>
public sealed class KnowledgeBaseFixture : IAsyncLifetime
{
    public KnowledgeBaseOptions KnowledgeOptions { get; } = TestEnvironment.KnowledgeBaseOptions();

    public SearchOptions SearchOptions { get; } = new();

    public SqliteKnowledgeStore Store { get; private set; } = null!;

    public KnowledgeBaseProvider Provider { get; private set; } = null!;

    public KnowledgeBaseBuilder Builder { get; private set; } = null!;

    public Retriever Retriever { get; private set; } = null!;

    public KnowledgeBuildResult BuildResult { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var options = Options.Create(KnowledgeOptions);
        Store = new SqliteKnowledgeStore(options, NullLogger<SqliteKnowledgeStore>.Instance);
        IDocumentExtractor[] extractors =
        [
            new MarkdownExtractor(NullLogger<MarkdownExtractor>.Instance),
            new PptxExtractor(options, NullLogger<PptxExtractor>.Instance),
            new DocxExtractor(NullLogger<DocxExtractor>.Instance),
        ];
        Builder = new KnowledgeBaseBuilder(extractors, new Chunker(options), Store, options,
            NullLogger<KnowledgeBaseBuilder>.Instance);
        Provider = new KnowledgeBaseProvider(Builder, Store, options, NullLogger<KnowledgeBaseProvider>.Instance);
        BuildResult = await Provider.InitializeAsync(forceRebuild: false, CancellationToken.None);
        Retriever = new Retriever(Provider, Store, Options.Create(SearchOptions));
    }

    public ValueTask DisposeAsync()
    {
        File.Delete(KnowledgeOptions.DatabasePath);
        return ValueTask.CompletedTask;
    }
}
