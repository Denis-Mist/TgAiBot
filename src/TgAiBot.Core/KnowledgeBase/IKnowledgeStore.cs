using TgAiBot.Core.Documents;

namespace TgAiBot.Core.KnowledgeBase;

/// <summary>A full-text hit: fragment id and its BM25 score (SQLite: lower is better).</summary>
public readonly record struct FullTextHit(int ChunkId, double Bm25);

/// <summary>Persistent storage of fragments with full-text search.</summary>
public interface IKnowledgeStore
{
    Task<string?> GetVersionAsync(CancellationToken cancellationToken);

    Task RebuildAsync(
        IReadOnlyList<ExtractedDocument> documents,
        IReadOnlyList<KnowledgeChunk> chunks,
        string version,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<KnowledgeChunk>> LoadChunksAsync(CancellationToken cancellationToken);

    /// <summary>Runs an FTS5 MATCH expression built from stems.</summary>
    Task<IReadOnlyList<FullTextHit>> SearchAsync(string matchExpression, int limit, CancellationToken cancellationToken);
}
