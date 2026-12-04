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

    /// <summary>When the model is unavailable or its answer fails verification, show the found fragments verbatim.</summary>
    public bool FallbackToFragments { get; set; } = true;

    [Range(1, 10)]
    public int MaxFallbackFragments { get; set; } = 3;

    [Range(100, 3000)]
    public int FallbackFragmentChars { get; set; } = 700;

    public bool CacheEnabled { get; set; } = true;

    [Range(1, 60 * 24 * 30)]
    public int CacheTtlMinutes { get; set; } = 1440;
}
