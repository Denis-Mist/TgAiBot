using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TgAiBot.Core.Answering;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;
using TgAiBot.Core.KnowledgeBase;
using TgAiBot.Core.State;
using TgAiBot.Tests.Infrastructure;

namespace TgAiBot.Tests.Search;

public sealed class IncrementalIndexTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"tgaibot-inc-{Guid.NewGuid():N}");
    private readonly KnowledgeBaseOptions _options;
    private readonly SqliteKnowledgeStore _store;
    private readonly KnowledgeBaseProvider _provider;
    private readonly CountingExtractor _extractor = new(new MarkdownExtractor(NullLogger<MarkdownExtractor>.Instance));

    public IncrementalIndexTests()
    {
        _options = TestEnvironment.KnowledgeBaseOptions();
        _options.SourceDirectory = _folder;
        var options = Options.Create(_options);
        _store = new SqliteKnowledgeStore(options, NullLogger<SqliteKnowledgeStore>.Instance);
        IDocumentExtractor[] extractors = [_extractor, new DocxExtractor(NullLogger<DocxExtractor>.Instance)];
        var builder = new KnowledgeBaseBuilder(extractors, new Chunker(options), _store, options, NullLogger<KnowledgeBaseBuilder>.Instance);
        _provider = new KnowledgeBaseProvider(builder, _store, options, NullLogger<KnowledgeBaseProvider>.Instance);
    }

    /// <summary>Records which files were (re-)extracted.</summary>
    private sealed class CountingExtractor(IDocumentExtractor inner) : IDocumentExtractor
    {
        public List<string> Extracted { get; } = [];

        public bool CanHandle(string filePath) => inner.CanHandle(filePath);

        public Task<ExtractedDocument> ExtractAsync(string filePath, CancellationToken cancellationToken)
        {
            Extracted.Add(Path.GetFileName(filePath));
            return inner.ExtractAsync(filePath, cancellationToken);
        }
    }

    private Task Write(string name, string text) =>
        File.WriteAllTextAsync(Path.Combine(_folder, name), text, TestContext.Current.CancellationToken);

    private async Task<int> SearchCountAsync(string word) =>
        (await _store.SearchAsync($"\"{TgAiBot.Core.Text.TextAnalyzer.ToSearchText(word).Trim()}\"", 50, TestContext.Current.CancellationToken)).Count;

    [Fact]
    public async Task Only_added_changed_and_deleted_files_are_reindexed()
    {
        var ct = TestContext.Current.CancellationToken;
        var empty = await _provider.InitializeAsync(false, ct);
        Assert.Equal(0, empty.DocumentCount);
        Assert.Empty(_provider.Current.Chunks);
        Assert.True(Directory.Exists(_folder));

        await Write("a.md", "# A\nальфа первая версия");
        await Write("b.md", "# B\nбета");
        await Write("c.md", "# C\nгамма");
        var first = await _provider.InitializeAsync(false, ct);
        Assert.Equal((3, 0, 0), (first.Added, first.Updated, first.Removed));
        Assert.NotEqual(empty.Version, first.Version);
        Assert.Equal(["a.md", "b.md", "c.md"], _extractor.Extracted);

        _extractor.Extracted.Clear();
        var unchanged = await _provider.InitializeAsync(false, ct);
        Assert.False(unchanged.Rebuilt);
        Assert.Equal(first.Version, unchanged.Version);
        Assert.Empty(_extractor.Extracted);

        await Write("a.md", "# A\nальфа вторая версия");
        File.Delete(Path.Combine(_folder, "c.md"));
        await Write("d.md", "# D\nдельта");
        var second = await _provider.InitializeAsync(false, ct);

        Assert.Equal((1, 1, 1), (second.Added, second.Updated, second.Removed));
        Assert.Equal(["a.md", "d.md"], _extractor.Extracted);
        Assert.NotEqual(first.Version, second.Version);
        Assert.Equal(second.Version, _provider.Current.Version);
        Assert.Equal(3, second.DocumentCount);
        Assert.Equal(1, await SearchCountAsync("вторая"));
        Assert.Equal(0, await SearchCountAsync("первая"));
        Assert.Equal(0, await SearchCountAsync("гамма"));
        Assert.Equal(1, await SearchCountAsync("дельта"));
        Assert.Equal(1, await SearchCountAsync("бета"));
        Assert.Equal(["a.md", "b.md", "d.md"], _provider.Current.Chunks.Select(c => c.Chunk.SourceFile).Distinct().Order(StringComparer.Ordinal));

        _extractor.Extracted.Clear();
        var forced = await _provider.InitializeAsync(true, ct);
        Assert.True(forced.Rebuilt);
        Assert.Equal(second.Version, forced.Version);
        Assert.Equal(3, _extractor.Extracted.Count);
    }

    [Fact]
    public async Task Markdown_replaces_original_and_ranks_first()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_folder);
        File.Copy(TestEnvironment.BookletPath, Path.Combine(_folder, TestEnvironment.BookletName));
        await Write("z-notes.md", "# Заметки\nОбщежитие предоставляется иногородним.");
        var both = await _provider.InitializeAsync(false, ct);
        Assert.Equal(2, both.DocumentCount);
        Assert.Equal("z-notes.md", _provider.Current.Chunks[0].Chunk.SourceFile);

        await Write("booklet.md", $"---\nreplaces: {TestEnvironment.BookletName}\n---\nТекст буклета.");
        var replaced = await _provider.InitializeAsync(false, ct);
        Assert.Equal([TestEnvironment.BookletName], replaced.Replaced);
        Assert.Equal(1, replaced.Removed);
        Assert.DoesNotContain(_provider.Current.Chunks, c => c.Chunk.FileType == DocumentType.Docx);

        File.Delete(Path.Combine(_folder, "booklet.md"));
        var restored = await _provider.InitializeAsync(false, ct);
        Assert.Contains(_provider.Current.Chunks, c => c.Chunk.FileType == DocumentType.Docx);
        Assert.Empty(restored.Replaced);
    }

    [Fact]
    public async Task Empty_knowledge_base_answers_without_calling_the_model()
    {
        var ct = TestContext.Current.CancellationToken;
        await _provider.InitializeAsync(false, ct);
        var ai = new FakeAiService();
        var state = new BotStateStore(Options.Create(_options), TimeProvider.System);
        var retriever = new Retriever(_provider, _store, Options.Create(new SearchOptions()));
        var service = new AnswerService(_provider, retriever, ai, new MemoryCache(new MemoryCacheOptions()), state, new NoAdminAlerts(),
            Options.Create(new SearchOptions()), Options.Create(new AnsweringOptions()), Options.Create(new YandexAiOptions()),
            NullLogger<AnswerService>.Instance);

        var answer = await service.AnswerAsync("Сколько стоит обучение?", ct);

        Assert.Equal(AnswerKind.KnowledgeBaseEmpty, answer.Kind);
        Assert.Equal(AnswerTexts.KnowledgeBaseEmpty, answer.Text);
        Assert.Equal(0, ai.Calls);
    }

    [Fact]
    public async Task Debouncer_runs_once_after_a_burst_of_changes()
    {
        var time = new FakeTimeProvider();
        var runs = 0;
        using var debouncer = new Debouncer(TimeSpan.FromSeconds(2), _ => { runs++; return Task.CompletedTask; }, time);

        debouncer.Trigger();
        time.Advance(TimeSpan.FromSeconds(1));
        debouncer.Trigger();
        time.Advance(TimeSpan.FromSeconds(1.5));
        debouncer.Trigger();
        await Task.Yield();
        Assert.Equal(0, runs);

        time.Advance(TimeSpan.FromSeconds(2));
        await debouncer.Idle;
        Assert.Equal(1, runs);

        debouncer.Trigger();
        time.Advance(TimeSpan.FromSeconds(2));
        await debouncer.Idle;
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task Debouncer_survives_a_failing_action()
    {
        var time = new FakeTimeProvider();
        var runs = 0;
        using var debouncer = new Debouncer(TimeSpan.FromSeconds(1), _ =>
        {
            runs++;
            return runs == 1 ? throw new IOException("locked") : Task.CompletedTask;
        }, time);

        debouncer.Trigger();
        time.Advance(TimeSpan.FromSeconds(1));
        await debouncer.Idle;
        Assert.IsType<IOException>(debouncer.LastError);

        debouncer.Trigger();
        time.Advance(TimeSpan.FromSeconds(1));
        await debouncer.Idle;
        Assert.Equal(2, runs);
    }

    [Theory]
    [InlineData("/docs/guide.md", true)]
    [InlineData("/docs/booklet.docx", true)]
    [InlineData("/docs/~$booklet.docx", false)]
    [InlineData("/docs/.guide.md.swp", false)]
    [InlineData("/docs/image.png", false)]
    public void Watcher_ignores_temporary_and_unsupported_files(string path, bool relevant)
    {
        Assert.Equal(relevant, TgAiBot.Host.Infrastructure.DocumentWatcherService.IsRelevant(path));
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }

        File.Delete(_options.DatabasePath);
    }
}
