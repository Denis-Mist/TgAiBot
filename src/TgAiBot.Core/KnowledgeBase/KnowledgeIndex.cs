using TgAiBot.Core.Documents;
using TgAiBot.Core.Text;

namespace TgAiBot.Core.KnowledgeBase;

/// <summary>A fragment with its pre-computed stems.</summary>
public sealed record IndexedChunk(KnowledgeChunk Chunk, IReadOnlyList<string> Stems, IReadOnlySet<string> Numbers);

/// <summary>
/// Immutable in-memory view of the knowledge base used for concept matching and relevance scoring.
/// The corpus is small (tens of fragments), so exact concept matching over all fragments is cheap
/// and more reliable than relying only on FTS candidates.
/// </summary>
public sealed class KnowledgeIndex
{
    public KnowledgeIndex(string version, IReadOnlyList<KnowledgeChunk> chunks, SynonymDictionary dictionary)
    {
        Version = version;
        Dictionary = dictionary;
        Chunks = chunks
            .Select(c =>
            {
                var tokens = TextAnalyzer.Analyze(c.Text);
                return new IndexedChunk(
                    c, tokens.Select(t => t.Stem).ToArray(),
                    tokens.Where(t => t.IsNumber).Select(t => t.Surface).ToHashSet(StringComparer.Ordinal));
            })
            .ToList();
        ById = Chunks.ToDictionary(c => c.Chunk.Id);

        var programTokens = Chunks.Where(c => c.Chunk.Entity == ContentEntity.Program)
            .SelectMany(c => TextAnalyzer.Analyze(c.Chunk.Text))
            .ToList();
        var programSurfaces = programTokens.Select(t => t.Surface).ToHashSet(StringComparer.Ordinal);
        var programStems = programTokens.Select(t => t.Stem).ToHashSet(StringComparer.Ordinal);
        CompetitorAliases = Chunks
            .Where(c => c.Chunk.Entity == ContentEntity.Competitor && c.Chunk.EntityName is not null)
            .SelectMany(c => TextAnalyzer.Analyze(c.Chunk.EntityName))
            .Where(t => !t.IsStopWord && !t.IsNumber && t.Surface.Length >= 3)
            .Where(t => !programSurfaces.Contains(t.Surface) &&
                        !programStems.Any(p => TextAnalyzer.StemsMatch(p, t.Stem) || TextAnalyzer.StemsMatch(t.Stem, p)))
            .DistinctBy(t => t.Surface)
            .ToList();

        var programNumbers = Chunks.Where(c => c.Chunk.Entity == ContentEntity.Program).SelectMany(c => c.Numbers)
            .ToHashSet(StringComparer.Ordinal);
        CompetitorNumbers = Chunks
            .Where(c => c.Chunk.Entity == ContentEntity.Competitor)
            .SelectMany(c => c.Numbers)
            .Where(n => n.Length >= 3 && !programNumbers.Contains(n))
            .ToHashSet(StringComparer.Ordinal);
    }

    public string Version { get; }

    public SynonymDictionary Dictionary { get; }

    public IReadOnlyList<IndexedChunk> Chunks { get; }

    public IReadOnlyDictionary<int, IndexedChunk> ById { get; }

    /// <summary>Distinctive words of competitor names (e.g. «рэу», «плеханова», «мисис», «ранхигс»).</summary>
    public IReadOnlyList<AnalyzedToken> CompetitorAliases { get; }

    /// <summary>True when a question word names a competitor university.</summary>
    public bool IsCompetitorAlias(AnalyzedToken token) =>
        CompetitorAliases.Any(alias =>
            string.Equals(alias.Surface, token.Surface, StringComparison.Ordinal) ||
            (alias.Stem.Length >= 4 && TextAnalyzer.StemsMatch(token.Stem, alias.Stem)));

    /// <summary>Numbers that occur only in competitor rows (e.g. tuition fees).</summary>
    public IReadOnlySet<string> CompetitorNumbers { get; }
}
