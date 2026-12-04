using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;
using TgAiBot.Core.Text;

namespace TgAiBot.Core.KnowledgeBase;

/// <summary>A fragment with its relevance for one question part.</summary>
public sealed record ScoredChunk(KnowledgeChunk Chunk, double Coverage, double Score);

/// <summary>Retrieval outcome for one part of a question.</summary>
public sealed record RetrievalResult(
    string Question,
    bool IsRelevant,
    IReadOnlyList<ScoredChunk> Chunks,
    double BestCoverage,
    IReadOnlyList<string> MissingConcepts,
    bool CompetitorsAllowed)
{
    public static RetrievalResult Empty(string question) => new(question, false, [], 0, [], false);
}

/// <summary>Finds fragments for one question part and decides whether they actually answer it.</summary>
public interface IRetriever
{
    /// <param name="allowCompetitors">
    /// Treat the question as one that may use competitor fragments even though this part names no other university
    /// (a follow-up part of a compound question: «Чем ГУУ лучше МИСИС и сколько стоит там обучение?»).
    /// </param>
    Task<RetrievalResult> RetrieveAsync(string question, CancellationToken cancellationToken, bool allowCompetitors = false);
}

/// <summary>
/// Concept-based retrieval with relevance gating.
/// 1. The question is mapped to concepts (synonym groups or single words, stemmed).
/// 2. Each concept gets an IDF weight over the fragments allowed for this question. A concept that occurs
///    nowhere (e.g. «общежитие») gets the maximal weight — it is the main point of the question and is missing.
///    Very common concepts («программа», «ГУУ») are generic and do not count as evidence.
/// 3. Coverage of a fragment = weighted share of key concepts it contains. Only fragments with
///    coverage ≥ RelevanceThreshold are relevant; if none, the model is not called.
/// 4. Competitor rows are excluded unless the question mentions competitors (a name, «другие вузы», or a
///    number that only appears in competitor rows) — GUU questions are never answered with competitor data.
/// 5. FTS5 BM25 ranks fragments with equal coverage.
/// </summary>
public sealed class Retriever(
    IKnowledgeBaseProvider knowledgeBase,
    IKnowledgeStore store,
    IOptions<SearchOptions> options) : IRetriever
{
    public async Task<RetrievalResult> RetrieveAsync(string question, CancellationToken cancellationToken, bool allowCompetitors = false)
    {
        ArgumentNullException.ThrowIfNull(question);
        var index = knowledgeBase.Current;
        var settings = options.Value;
        var query = QueryAnalyzer.Analyze(question, index.Dictionary);
        if (query.IsEmpty)
        {
            return RetrievalResult.Empty(question);
        }

        var competitorsAllowed = allowCompetitors || MentionsCompetitors(query, index);
        var allowed = index.Chunks
            .Where(c => competitorsAllowed || c.Chunk.Entity != ContentEntity.Competitor)
            .ToList();
        if (allowed.Count == 0)
        {
            return RetrievalResult.Empty(question);
        }

        // Concept weights over the allowed fragments.
        var weighted = query.Concepts
            .Select(concept =>
            {
                var df = allowed.Count(c => QueryAnalyzer.ContainsConcept(c.Stems, concept));
                var weight = Math.Log(1 + (allowed.Count / (df + 0.5)));
                if (!concept.FromDictionary && df == 0)
                {
                    weight *= settings.UnknownWordWeight; // probably a verb or filler, see SearchOptions.UnknownWordWeight
                }

                var generic = concept.IsGeneric || (double)df / allowed.Count >= settings.GenericConceptDocumentRatio;
                return (Concept: concept, Weight: weight, Generic: generic && !concept.IsCompetitorTrigger);
            })
            .ToList();

        var keyConcepts = weighted.Where(w => !w.Generic).ToList();
        if (keyConcepts.Count == 0)
        {
            keyConcepts = weighted; // only general words («расскажи о программе»): judge by them
        }

        var totalWeight = keyConcepts.Sum(k => k.Weight);
        var bm25 = await FullTextScoresAsync(query, settings.CandidateLimit, cancellationToken).ConfigureAwait(false);
        var bestBm25 = bm25.Count == 0 ? 0 : bm25.Values.Min();

        // Term specificity: within a concept, a rare phrase («кадровые позиции») is stronger evidence
        // than a frequent word («работа»). Used only to rank fragments with equal coverage.
        var maxIdf = Math.Log(1 + (allowed.Count / 0.5));
        var termIdf = keyConcepts
            .SelectMany(k => k.Concept.Terms)
            .Distinct()
            .ToDictionary(t => t, t => Math.Log(1 + (allowed.Count / (allowed.Count(c => QueryAnalyzer.ContainsTerm(c.Stems, t)) + 0.5))));

        var scored = allowed
            .Select(c =>
            {
                double matched = 0;
                double specificity = 0;
                foreach (var key in keyConcepts)
                {
                    var best = key.Concept.Terms.Where(t => QueryAnalyzer.ContainsTerm(c.Stems, t))
                        .Select(t => termIdf[t]).DefaultIfEmpty(-1).Max();
                    if (best >= 0)
                    {
                        matched += key.Weight;
                        specificity += best / maxIdf;
                    }
                }

                var coverage = totalWeight <= 0 ? 0 : matched / totalWeight;
                var textScore = bm25.TryGetValue(c.Chunk.Id, out var s) && bestBm25 < 0 ? s / bestBm25 : 0;
                var numberScore = query.Numbers.Count == 0
                    ? 0
                    : (double)query.Numbers.Count(c.Numbers.Contains) / query.Numbers.Count;
                // Markdown is the primary, hand-edited format: on equal evidence its fragments win.
                var markdownBonus = c.Chunk.FileType == DocumentType.Markdown ? MarkdownPriorityBonus : 0;
                var score = coverage + (0.3 * specificity / keyConcepts.Count) + (0.1 * textScore) + (0.2 * numberScore) + markdownBonus;
                return new ScoredChunk(c.Chunk, coverage, score);
            })
            .Where(s => s.Coverage > 0)
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Chunk.Id)
            .ToList();

        var bestCoverage = scored.Count == 0 ? 0 : scored.Max(s => s.Coverage);
        var relevant = scored
            .Where(s => s.Coverage >= settings.RelevanceThreshold - 1e-9)
            .Take(settings.MaxChunksPerQuestionPart)
            .ToList();
        relevant = CompleteConcepts(relevant, scored, keyConcepts.Select(k => k.Concept).ToList(), settings, index);

        var missing = keyConcepts
            .Where(k => !relevant.Any(r => QueryAnalyzer.ContainsConcept(index.ById[r.Chunk.Id].Stems, k.Concept)))
            .Select(k => k.Concept.Description)
            .ToList();

        return new RetrievalResult(question, relevant.Count > 0, relevant, bestCoverage, missing, competitorsAllowed);
    }

    /// <summary>
    /// A question that lists several aspects without question words («форма обучения, срок и контакты приёмной комиссии»)
    /// stays one part, and the best fragments may all cover the same aspect. For every key concept that none of the
    /// chosen fragments contains, the best fragment that does is added right after the first one (at most
    /// <see cref="SearchOptions.MaxConceptCompletions"/> extra fragments). Only runs when the part is already relevant.
    /// </summary>
    private static List<ScoredChunk> CompleteConcepts(
        List<ScoredChunk> relevant, List<ScoredChunk> scored, List<QueryConcept> keyConcepts, SearchOptions settings, KnowledgeIndex index)
    {
        if (relevant.Count == 0 || settings.MaxConceptCompletions <= 0)
        {
            return relevant;
        }

        var result = new List<ScoredChunk>(relevant);
        var added = 0;
        foreach (var concept in keyConcepts)
        {
            if (added >= settings.MaxConceptCompletions ||
                result.Any(r => QueryAnalyzer.ContainsConcept(index.ById[r.Chunk.Id].Stems, concept)))
            {
                continue;
            }

            var extra = scored.FirstOrDefault(c =>
                result.All(r => r.Chunk.Id != c.Chunk.Id) && QueryAnalyzer.ContainsConcept(index.ById[c.Chunk.Id].Stems, concept));
            if (extra is not null)
            {
                result.Insert(Math.Min(1 + added, result.Count), extra);
                added++;
            }
        }

        return result;
    }

    private static bool MentionsCompetitors(QueryAnalysis query, KnowledgeIndex index) =>
        query.Concepts.Any(c => c.IsCompetitorTrigger) ||
        query.ContentTokens.Any(index.IsCompetitorAlias) ||
        query.Numbers.Any(index.CompetitorNumbers.Contains);

    private async Task<Dictionary<int, double>> FullTextScoresAsync(
        QueryAnalysis query, int limit, CancellationToken cancellationToken)
    {
        var expression = BuildMatchExpression(query);
        var hits = await store.SearchAsync(expression, limit, cancellationToken).ConfigureAwait(false);
        return hits.ToDictionary(h => h.ChunkId, h => h.Bm25);
    }

    /// <summary>FTS5 expression: concepts joined by OR, each term as a phrase of (prefix) stems.</summary>
    internal const double MarkdownPriorityBonus = 0.05;

    internal static string BuildMatchExpression(QueryAnalysis query)
    {
        var terms = query.Concepts
            .SelectMany(c => c.Terms)
            .Select(term => term.Length == 1
                ? Token(term[0])
                : "(" + string.Join(" AND ", term.Select(Token)) + ")")
            .Distinct(StringComparer.Ordinal);
        return string.Join(" OR ", terms);

        static string Token(string stem) =>
            "\"" + stem.Replace("\"", string.Empty, StringComparison.Ordinal) + "\"" + (stem.Length >= 4 ? "*" : string.Empty);
    }
}
