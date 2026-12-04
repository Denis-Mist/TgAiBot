using TgAiBot.Core.Text;

namespace TgAiBot.Core.KnowledgeBase;

/// <summary>A concept found in a question: a dictionary concept or a single meaningful word.</summary>
public sealed record QueryConcept(
    string Key,
    string Description,
    bool IsGeneric,
    bool IsCompetitorTrigger,
    bool FromDictionary,
    IReadOnlyList<string[]> Terms);

/// <summary>The analyzed form of one question part.</summary>
public sealed record QueryAnalysis(
    string Text,
    IReadOnlyList<QueryConcept> Concepts,
    IReadOnlyList<string> Numbers,
    IReadOnlyList<AnalyzedToken> ContentTokens)
{
    public bool IsEmpty => Concepts.Count == 0;
}

/// <summary>Maps a question to concepts using the synonym dictionary (longest phrase first).</summary>
public static class QueryAnalyzer
{
    public static QueryAnalysis Analyze(string text, SynonymDictionary dictionary)
    {
        ArgumentNullException.ThrowIfNull(dictionary);
        var tokens = TextAnalyzer.Analyze(text);
        var concepts = new List<QueryConcept>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var numbers = new List<string>();
        var contentTokens = new List<AnalyzedToken>();

        var i = 0;
        while (i < tokens.Count)
        {
            var (concept, length) = LongestDictionaryMatch(tokens, i, dictionary);
            if (concept is not null)
            {
                if (keys.Add("d:" + concept.Name))
                {
                    concepts.Add(new QueryConcept("d:" + concept.Name, concept.Description, concept.IsGeneric,
                        concept.IsCompetitorTrigger, true, concept.Terms));
                }

                contentTokens.AddRange(tokens.Skip(i).Take(length).Where(t => !t.IsStopWord));
                i += length;
                continue;
            }

            var token = tokens[i];
            if (token.IsNumber)
            {
                numbers.Add(token.Surface);
            }
            else if (!token.IsStopWord && token.Surface.Length > 1 && keys.Add("w:" + token.Stem))
            {
                concepts.Add(new QueryConcept("w:" + token.Stem, token.Surface, false, false, false, WordTerms(token.Stem)));
                contentTokens.Add(token);
            }

            i++;
        }

        return new QueryAnalysis(text, concepts, numbers, contentTokens);
    }

    /// <summary>
    /// Search forms of a single word. Long stems also get a one-letter-shorter form, because the light stemmer
    /// leaves derivational suffixes on colloquial forms («Плехановке» → «плехановк» must find «Плеханова»).
    /// </summary>
    private static string[][] WordTerms(string stem) =>
        stem.Length >= MinStemForTruncation ? [[stem], [stem[..^1]]] : [[stem]];

    private const int MinStemForTruncation = 8;

    /// <summary>True when the term occurs in the stem sequence as a contiguous phrase.</summary>
    public static bool ContainsTerm(IReadOnlyList<string> stems, string[] term)
    {
        for (var start = 0; start + term.Length <= stems.Count; start++)
        {
            var matched = true;
            for (var k = 0; k < term.Length; k++)
            {
                if (!TextAnalyzer.StemsMatch(stems[start + k], term[k]))
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
            {
                return true;
            }
        }

        return false;
    }

    public static bool ContainsConcept(IReadOnlyList<string> stems, QueryConcept concept) =>
        concept.Terms.Any(term => ContainsTerm(stems, term));

    private static (ConceptDefinition? Concept, int Length) LongestDictionaryMatch(
        IReadOnlyList<AnalyzedToken> tokens, int start, SynonymDictionary dictionary)
    {
        ConceptDefinition? best = null;
        var bestLength = 0;
        foreach (var concept in dictionary.Concepts)
        {
            foreach (var term in concept.RecognitionTerms)
            {
                if (term.Length <= bestLength || start + term.Length > tokens.Count)
                {
                    continue;
                }

                var matched = true;
                for (var k = 0; k < term.Length; k++)
                {
                    var token = tokens[start + k];
                    if (!TextAnalyzer.StemsMatch(token.Stem, term[k]))
                    {
                        matched = false;
                        break;
                    }
                }

                if (matched)
                {
                    best = concept;
                    bestLength = term.Length;
                }
            }
        }

        return (best, bestLength);
    }
}
