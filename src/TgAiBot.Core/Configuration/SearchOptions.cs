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
}
