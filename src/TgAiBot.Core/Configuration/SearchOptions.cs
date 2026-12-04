using System.ComponentModel.DataAnnotations;

namespace TgAiBot.Core.Configuration;

/// <summary>Retrieval and relevance settings.</summary>
public sealed class SearchOptions
{
    public const string SectionName = "Search";

    /// <summary>How many FTS5 candidates are taken before re-ranking.</summary>
    [Range(1, 500)]
    public int CandidateLimit { get; set; } = 40;

    /// <summary>
    /// Minimal weighted share of the question's key concepts that a fragment must contain (0..1).
    /// Below it the fragment is not considered an answer and the model is not called.
    /// </summary>
    [Range(0.05, 1.0)]
    public double RelevanceThreshold { get; set; } = 0.5;

    /// <summary>A concept found in at least this share of fragments is treated as generic (e.g. «программа»).</summary>
    [Range(0.05, 1.0)]
    public double GenericConceptDocumentRatio { get; set; } = 0.4;

    /// <summary>
    /// Weight (0.1..1) of a question word that is neither in the dictionary nor anywhere in the documents, relative to a
    /// dictionary concept. Such a word is usually a verb or filler («придётся», «берут», «вопросам»), not a missing topic;
    /// a missing topic that matters («общежитие», «ЕГЭ») is listed in the dictionary and keeps the full weight.
    /// </summary>
    [Range(0.1, 1.0)]
    public double UnknownWordWeight { get; set; } = 0.8;

    /// <summary>
    /// Extra fragments per question part that are added so that every key concept of the question is covered by
    /// some fragment (0 turns it off). They come on top of <see cref="MaxChunksPerQuestionPart"/>.
    /// </summary>
    [Range(0, 5)]
    public int MaxConceptCompletions { get; set; } = 2;

    /// <summary>Maximum fragments taken for one part of a question.</summary>
    [Range(1, 20)]
    public int MaxChunksPerQuestionPart { get; set; } = 4;

    /// <summary>Maximum fragments passed to the model for the whole question.</summary>
    [Range(1, 50)]
    public int MaxChunks { get; set; } = 8;

    /// <summary>Maximum total size of the fragments passed to the model, in characters.</summary>
    [Range(500, 100000)]
    public int MaxContextChars { get; set; } = 6000;

    /// <summary>Maximum number of parts a compound question is split into.</summary>
    [Range(1, 10)]
    public int MaxQuestionParts { get; set; } = 4;

    /// <summary>
    /// In economy mode, when local search finds nothing relevant for the question (or for every part of a compound
    /// question), send the whole knowledge base to the model instead of immediately returning the canonical
    /// «no information» reply. Turn this off to keep the cheaper «search only» behaviour.
    /// </summary>
    public bool EconomyFallbackToFull { get; set; } = true;
}
