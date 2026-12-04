using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;

namespace TgAiBot.Core.KnowledgeBase;

/// <summary>Outcome of an index update.</summary>
public sealed record KnowledgeBuildResult(
    bool Rebuilt,
    string Version,
    int DocumentCount,
    int ChunkCount,
    int Added = 0,
    int Updated = 0,
    int Removed = 0,
    IReadOnlyList<string>? ReplacedFiles = null)
{
    public IReadOnlyList<string> Replaced => ReplacedFiles ?? [];
}

/// <summary>
/// Keeps the SQLite index in sync with the documents folder.
/// <list type="bullet">
/// <item>Every file has a content hash. Only added/changed files are extracted and their records replaced;
/// records of deleted files are removed (incremental update). A change of indexing settings or of the format
/// version — or <c>force</c> — rebuilds everything.</item>
/// <item>A Markdown file with <c>replaces: file.docx</c> in its front matter excludes that original from the index,
/// so the same content is not indexed twice.</item>
/// <item>The knowledge base version (hash of settings + all file hashes) changes with any file, which invalidates
/// cached answers.</item>
/// </list>
/// An empty folder gives an empty knowledge base.
/// </summary>
public sealed partial class KnowledgeBaseBuilder(
    IEnumerable<IDocumentExtractor> extractors,
    Chunker chunker,
    IKnowledgeStore store,
    IOptions<KnowledgeBaseOptions> options,
    ILogger<KnowledgeBaseBuilder> logger)
{
    /// <summary>Bump when extraction/chunking/stemming logic changes so existing databases are rebuilt.</summary>
    public const string IndexFormatVersion = "6";

    private const string SettingsKey = "settings";

    private readonly IReadOnlyList<IDocumentExtractor> _extractors = [.. extractors];

    public async Task<KnowledgeBuildResult> EnsureBuiltAsync(bool force, CancellationToken cancellationToken)
    {
        var folder = PathResolver.Resolve(options.Value.SourceDirectory);
        Directory.CreateDirectory(folder);
        var (files, replaced) = SelectFiles(folder);

        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            hashes[Path.GetFileName(file)] = Convert.ToHexStringLower(
                SHA256.HashData(await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false)));
        }

        var settings = $"format={IndexFormatVersion};notes={options.Value.IncludeSpeakerNotes};max={options.Value.MaxChunkChars}";
        var version = ComputeVersion(settings, hashes);
        var reset = force ||
            await store.GetMetaAsync(SettingsKey, cancellationToken).ConfigureAwait(false) != settings;
        var stored = reset
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : await store.GetDocumentHashesAsync(cancellationToken).ConfigureAwait(false);

        var removed = stored.Keys.Where(name => !hashes.ContainsKey(name)).ToList();
        var changed = files.Where(f => !stored.TryGetValue(Path.GetFileName(f), out var h) || h != hashes[Path.GetFileName(f)]).ToList();
        if (!reset && removed.Count == 0 && changed.Count == 0 &&
            await store.GetVersionAsync(cancellationToken).ConfigureAwait(false) == version)
        {
            LogUpToDate(logger, version, files.Count);
            return new KnowledgeBuildResult(false, version, files.Count,
                (await store.LoadChunksAsync(cancellationToken).ConfigureAwait(false)).Count, ReplacedFiles: replaced);
        }

        var updates = new List<DocumentUpdate>();
        foreach (var file in changed)
        {
            var document = await _extractors.First(e => e.CanHandle(file)).ExtractAsync(file, cancellationToken).ConfigureAwait(false);
            foreach (var warning in document.Warnings)
            {
                LogWarning(logger, document.FileName, warning);
            }

            updates.Add(new DocumentUpdate(document, hashes[document.FileName], chunker.CreateChunks([document])));
        }

        await store.ApplyAsync(reset, removed, updates,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["version"] = version, [SettingsKey] = settings },
            cancellationToken).ConfigureAwait(false);

        var chunkCount = (await store.LoadChunksAsync(cancellationToken).ConfigureAwait(false)).Count;
        var added = changed.Count(f => !stored.ContainsKey(Path.GetFileName(f)));
        LogUpdated(logger, reset ? "rebuilt" : "updated", added, changed.Count - added, removed.Count, files.Count, chunkCount, version);
        return new KnowledgeBuildResult(true, version, files.Count, chunkCount, added, changed.Count - added, removed.Count, replaced);
    }

    /// <summary>Indexable files of the folder minus the originals replaced by Markdown files.</summary>
    internal (List<string> Files, List<string> Replaced) SelectFiles(string folder)
    {
        var all = Directory.EnumerateFiles(folder)
            .Where(f => !Path.GetFileName(f).StartsWith("~$", StringComparison.Ordinal) && !Path.GetFileName(f).StartsWith('.'))
            .Where(f => _extractors.Any(e => e.CanHandle(f)))
            .Order(StringComparer.Ordinal)
            .ToList();
        var replaced = MarkdownFrontMatter.ReplacedBy(all);

        var excluded = all.Select(f => Path.GetFileName(f)).Where(replaced.Contains).ToList();
        foreach (var name in excluded)
        {
            LogReplaced(logger, name);
        }

        return ([.. all.Where(f => !replaced.Contains(Path.GetFileName(f)))], excluded);
    }

    private static string ComputeVersion(string settings, IReadOnlyDictionary<string, string> hashes)
    {
        var builder = new StringBuilder(settings);
        foreach (var (name, hash) in hashes.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            builder.Append('|').Append(name).Append('=').Append(hash);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))[..16];
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Knowledge base is up to date (version {Version}, {Files} files)")]
    private static partial void LogUpToDate(ILogger logger, string version, int files);

    [LoggerMessage(Level = LogLevel.Information, Message = "Knowledge base {Action}: +{Added} new, {Updated} changed, -{Removed} removed; {Files} files, {Chunks} fragments, version {Version}")]
    private static partial void LogUpdated(ILogger logger, string action, int added, int updated, int removed, int files, int chunks, string version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{File}: {Warning}")]
    private static partial void LogWarning(ILogger logger, string file, string warning);

    [LoggerMessage(Level = LogLevel.Information, Message = "{File} is not indexed: a Markdown file replaces it")]
    private static partial void LogReplaced(ILogger logger, string file);
}
