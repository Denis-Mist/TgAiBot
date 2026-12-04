using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Text;

namespace TgAiBot.Core.KnowledgeBase;

/// <summary>Gives access to the currently loaded knowledge base.</summary>
public interface IKnowledgeBaseProvider
{
    bool IsReady { get; }

    /// <summary>The loaded index. Throws when the knowledge base is not loaded yet.</summary>
    KnowledgeIndex Current { get; }
}

/// <summary>Builds (if needed) and loads the knowledge base and the synonym dictionary.</summary>
public sealed class KnowledgeBaseProvider(
    KnowledgeBaseBuilder builder,
    IKnowledgeStore store,
    IOptions<KnowledgeBaseOptions> options,
    ILogger<KnowledgeBaseProvider> logger) : IKnowledgeBaseProvider
{
    private volatile KnowledgeIndex? _current;

    public bool IsReady => _current is not null;

    public KnowledgeIndex Current =>
        _current ?? throw new InvalidOperationException("Knowledge base is not loaded yet.");

    public async Task<KnowledgeBuildResult> InitializeAsync(bool forceRebuild, CancellationToken cancellationToken)
    {
        var build = await builder.EnsureBuiltAsync(forceRebuild, cancellationToken).ConfigureAwait(false);
        var dictionary = await SynonymDictionary
            .LoadAsync(PathResolver.Resolve(options.Value.SynonymsPath), cancellationToken).ConfigureAwait(false);
        var chunks = await store.LoadChunksAsync(cancellationToken).ConfigureAwait(false);
        _current = new KnowledgeIndex(build.Version, chunks, dictionary);
        logger.LogInformation(
            "Knowledge base loaded: {Chunks} fragments, {Concepts} dictionary concepts, version {Version}",
            chunks.Count, dictionary.Concepts.Count, build.Version);
        return build;
    }
}
