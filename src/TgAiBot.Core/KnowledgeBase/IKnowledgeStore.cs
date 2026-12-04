using TgAiBot.Core.Documents;

namespace TgAiBot.Core.KnowledgeBase;

public readonly record struct FullTextHit(int ChunkId, double Bm25);

/// <summary>New or changed document with its fragments.</summary>
public sealed record DocumentUpdate(ExtractedDocument Document, string ContentHash, IReadOnlyList<KnowledgeChunk> Chunks);

/// <summary>Storage of the indexed fragments with full-text search.</summary>
public interface IKnowledgeStore
{
    Task<string?> GetVersionAsync(CancellationToken cancellationToken);

    Task<string?> GetMetaAsync(string key, CancellationToken cancellationToken);

    /// <summary>Indexed files and their content hashes (empty when there is no database yet).</summary>
    Task<IReadOnlyDictionary<string, string>> GetDocumentHashesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Removes the records of <paramref name="removed"/> and of every updated file, inserts the updated ones and writes
    /// <paramref name="meta"/> (version etc.) in one transaction. <paramref name="reset"/> builds a fresh database file instead.
    /// </summary>
    Task ApplyAsync(
        bool reset,
        IReadOnlyCollection<string> removed,
        IReadOnlyList<DocumentUpdate> updates,
        IReadOnlyDictionary<string, string> meta,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<KnowledgeChunk>> LoadChunksAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<FullTextHit>> SearchAsync(string matchExpression, int limit, CancellationToken cancellationToken);
}
