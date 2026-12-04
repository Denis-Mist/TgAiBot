using System.Text.Json;
using System.Text.Json.Serialization;

namespace TgAiBot.Core.Text;

/// <summary>
/// A concept from the synonym dictionary; each term is a sequence of stems.
/// <see cref="Terms"/> are searched for in the documents; <see cref="RecognitionTerms"/> (terms and
/// query-only terms marked with "~" in JSON, e.g. «~сколько стоит») are used to recognize the concept in a question.
/// </summary>
public sealed record ConceptDefinition(
    string Name,
    string Description,
    bool IsGeneric,
    bool IsCompetitorTrigger,
    IReadOnlyList<string[]> Terms,
    IReadOnlyList<string[]> RecognitionTerms);

/// <summary>
/// Domain dictionary of concepts (synonym groups) loaded from JSON. Lets the search understand
/// paraphrases: «дневное отделение» ≈ «очная форма», «сколько времени учиться» ≈ «срок обучения».
/// </summary>
public sealed class SynonymDictionary
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public SynonymDictionary(IEnumerable<ConceptDefinition> concepts)
    {
        Concepts = concepts.ToList();
        MaxTermLength = Concepts.SelectMany(c => c.RecognitionTerms).Select(t => t.Length).DefaultIfEmpty(1).Max();
    }

    public static SynonymDictionary Empty { get; } = new([]);

    public IReadOnlyList<ConceptDefinition> Concepts { get; }

    public int MaxTermLength { get; }

    public static async Task<SynonymDictionary> LoadAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var file = await JsonSerializer.DeserializeAsync<DictionaryFile>(stream, JsonOptions, cancellationToken)
                       .ConfigureAwait(false)
                   ?? throw new InvalidDataException($"Synonym dictionary '{path}' is empty.");
        return FromFile(file, path);
    }

    public static SynonymDictionary Parse(string json)
    {
        var file = JsonSerializer.Deserialize<DictionaryFile>(json, JsonOptions)
                   ?? throw new InvalidDataException("Synonym dictionary is empty.");
        return FromFile(file, "<inline>");
    }

    private static SynonymDictionary FromFile(DictionaryFile file, string source)
    {
        var concepts = new List<ConceptDefinition>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in file.Concepts ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry.Name) || !names.Add(entry.Name))
            {
                throw new InvalidDataException($"Synonym dictionary '{source}': concept name is empty or duplicated ('{entry.Name}').");
            }

            var rawTerms = entry.Terms ?? [];
            var terms = Stems(rawTerms.Where(t => !t.StartsWith('~')));
            var recognition = Stems(rawTerms.Select(t => t.TrimStart('~')));
            if (terms.Count == 0)
            {
                throw new InvalidDataException($"Synonym dictionary '{source}': concept '{entry.Name}' has no searchable terms.");
            }

            concepts.Add(new ConceptDefinition(
                entry.Name, entry.Description ?? entry.Name, entry.Generic, entry.Competitor, terms, recognition));
        }

        return new SynonymDictionary(concepts);
    }

    private static List<string[]> Stems(IEnumerable<string> terms) =>
        terms.Select(term => TextAnalyzer.Analyze(term).Select(t => t.Stem).ToArray())
            .Where(stems => stems.Length > 0)
            .ToList();

    private sealed class DictionaryFile
    {
        [JsonPropertyName("concepts")]
        public List<DictionaryEntry>? Concepts { get; set; }
    }

    private sealed class DictionaryEntry
    {
        public string Name { get; set; } = string.Empty;

        public string? Description { get; set; }

        public bool Generic { get; set; }

        public bool Competitor { get; set; }

        public List<string>? Terms { get; set; }
    }
}
