using System.ComponentModel.DataAnnotations;

namespace TgAiBot.Core.Configuration;

/// <summary>Answer pipeline settings.</summary>
public sealed class AnsweringOptions
{
    public const string SectionName = "Answering";

    [Range(10, 4000)]
    public int MaxQuestionLength { get; set; } = 1000;

    /// <summary>An answer of the model that cites no fragment is treated as unconfirmed.</summary>
    public bool RequireCitations { get; set; } = true;

    /// <summary>
    /// When the model answer is rejected only because it has no fragment markers [n], ask the model once more to add them
    /// (instead of showing raw fragments). Costs one more model call in those rare cases.
    /// </summary>
    public bool RetryOnMissingCitations { get; set; } = true;

    /// <summary>When the model is unavailable or its answer fails verification, show the found fragments verbatim.</summary>
    public bool FallbackToFragments { get; set; } = true;

    [Range(1, 10)]
    public int MaxFallbackFragments { get; set; } = 3;

    [Range(100, 3000)]
    public int FallbackFragmentChars { get; set; } = 700;

    /// <summary>
    /// In the default mode the whole knowledge base is sent to the model. When it grows beyond this size,
    /// only the fragments found by local search are sent (hybrid fallback).
    /// </summary>
    [Range(1000, 400000)]
    public int MaxFullContextChars { get; set; } = 60000;

    public bool CacheEnabled { get; set; } = true;

    [Range(1, 60 * 24 * 30)]
    public int CacheTtlMinutes { get; set; } = 1440;
}
