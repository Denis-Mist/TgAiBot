using System.ComponentModel.DataAnnotations;

namespace TgAiBot.Core.Configuration;

/// <summary>Where the source documents live and how the knowledge base is built.</summary>
public sealed class KnowledgeBaseOptions
{
    public const string SectionName = "KnowledgeBase";

    /// <summary>
    /// The documents folder (.md is the primary format; .docx/.pptx/.pdf/.txt are supported). Empty on a fresh install:
    /// administrators upload files through the Telegram admin panel. Watched for changes.
    /// Relative paths are resolved against the application folder.
    /// </summary>
    [Required]
    public string SourceDirectory { get; set; } = "data/documents";


    /// <summary>SQLite file with bot settings (answer mode), statistics and alert state.</summary>
    [Required]
    public string StateDatabasePath { get; set; } = "data/bot.db";

    /// <summary>Maximum size of an uploaded document. The Telegram Bot API downloads files up to 20 MB.</summary>
    [Range(1024, 20 * 1024 * 1024)]
    public long MaxUploadBytes { get; set; } = 20 * 1024 * 1024;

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

    /// <summary>Reindex automatically when files in the documents folder change.</summary>
    public bool WatchForChanges { get; set; } = true;

    /// <summary>Quiet period after the last file change before reindexing (debounce).</summary>
    [Range(100, 600000)]
    public int WatchDebounceMilliseconds { get; set; } = 2000;
}
