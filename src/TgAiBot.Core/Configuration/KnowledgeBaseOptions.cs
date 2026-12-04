using System.ComponentModel.DataAnnotations;

namespace TgAiBot.Core.Configuration;

/// <summary>Where the source documents live and how the knowledge base is built.</summary>
public sealed class KnowledgeBaseOptions
{
    public const string SectionName = "KnowledgeBase";

    /// <summary>Folder with the source .pptx/.docx files. Relative paths are resolved against the application folder.</summary>
    [Required]
    public string SourceDirectory { get; set; } = "knowledge/source";

    /// <summary>SQLite database file with the indexed fragments.</summary>
    [Required]
    public string DatabasePath { get; set; } = "data/knowledge.db";

    /// <summary>JSON dictionary of synonyms / concepts used for query expansion.</summary>
    [Required]
    public string SynonymsPath { get; set; } = "knowledge/synonyms.json";

    /// <summary>Speaker notes of presentations are template instructions, not facts. Off by default.</summary>
    public bool IncludeSpeakerNotes { get; set; }

    /// <summary>Maximum size of one fragment in characters.</summary>
    [Range(200, 20000)]
    public int MaxChunkChars { get; set; } = 1500;
}
