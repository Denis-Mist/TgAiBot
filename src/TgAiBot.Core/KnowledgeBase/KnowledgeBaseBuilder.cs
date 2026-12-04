using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;

namespace TgAiBot.Core.KnowledgeBase;

public sealed record KnowledgeBuildResult(bool Rebuilt, string Version, int DocumentCount, int ChunkCount);

/// <summary>
/// Prepares the knowledge base: extracts the source documents, splits them into fragments and stores them.
/// Runs on startup or by the "index" command, never per user message. The build is skipped when the
/// documents and indexing settings did not change (version = hash of files + settings + format version).
/// </summary>
public sealed class KnowledgeBaseBuilder(
    IEnumerable<IDocumentExtractor> extractors,
    Chunker chunker,
    IKnowledgeStore store,
    IOptions<KnowledgeBaseOptions> options,
    ILogger<KnowledgeBaseBuilder> logger)
{
    /// <summary>Bump when extraction/chunking/stemming logic changes so existing databases are rebuilt.</summary>
    public const string IndexFormatVersion = "5";

    private readonly IReadOnlyList<IDocumentExtractor> _extractors = extractors.ToList();

    public async Task<KnowledgeBuildResult> EnsureBuiltAsync(bool force, CancellationToken cancellationToken)
    {
        var sourceDirectory = PathResolver.Resolve(options.Value.SourceDirectory);
        SeedIfMissing(sourceDirectory);
        if (!Directory.Exists(sourceDirectory))
        {
            throw new DirectoryNotFoundException($"Source documents folder not found: {sourceDirectory}");
        }

        var files = Directory.EnumerateFiles(sourceDirectory)
            .Where(f => !Path.GetFileName(f).StartsWith("~$", StringComparison.Ordinal))
            .Where(f => _extractors.Any(e => e.CanHandle(f)))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (files.Count == 0)
        {
            throw new InvalidOperationException($"No .pptx/.docx/.pdf documents found in {sourceDirectory}");
        }

        var version = await ComputeVersionAsync(files, cancellationToken).ConfigureAwait(false);
        var existing = await store.GetVersionAsync(cancellationToken).ConfigureAwait(false);
        if (!force && string.Equals(existing, version, StringComparison.Ordinal))
        {
            logger.LogInformation("Knowledge base is up to date (version {Version})", version);
            return new KnowledgeBuildResult(false, version, files.Count,
                (await store.LoadChunksAsync(cancellationToken).ConfigureAwait(false)).Count);
        }

        var documents = new List<ExtractedDocument>();
        foreach (var file in files)
        {
            var extractor = _extractors.First(e => e.CanHandle(file));
            var document = await extractor.ExtractAsync(file, cancellationToken).ConfigureAwait(false);
            foreach (var warning in document.Warnings)
            {
                logger.LogWarning("{File}: {Warning}", document.FileName, warning);
            }

            documents.Add(document);
        }

        var chunks = chunker.CreateChunks(documents);
        await store.RebuildAsync(documents, chunks, version, cancellationToken).ConfigureAwait(false);
        logger.LogInformation(
            "Knowledge base rebuilt: {Documents} documents, {Chunks} fragments, version {Version}",
            documents.Count, chunks.Count, version);
        return new KnowledgeBuildResult(true, version, documents.Count, chunks.Count);
    }

    /// <summary>On the first start the working documents folder is created from the documents shipped with the app.</summary>
    private void SeedIfMissing(string sourceDirectory)
    {
        if (Directory.Exists(sourceDirectory) || string.IsNullOrWhiteSpace(options.Value.SeedDirectory))
        {
            return;
        }

        var seed = PathResolver.Resolve(options.Value.SeedDirectory);
        if (!Directory.Exists(seed))
        {
            return;
        }

        Directory.CreateDirectory(sourceDirectory);
        foreach (var file in Directory.EnumerateFiles(seed).Where(f => _extractors.Any(e => e.CanHandle(f))))
        {
            File.Copy(file, Path.Combine(sourceDirectory, Path.GetFileName(file)));
        }

        logger.LogInformation("Documents folder {Folder} created from {Seed}", sourceDirectory, seed);
    }

    private async Task<string> ComputeVersionAsync(IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(
            $"format={IndexFormatVersion};notes={options.Value.IncludeSpeakerNotes};max={options.Value.MaxChunkChars};"));
        foreach (var file in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(file)));
            var bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
            hash.AppendData(SHA256.HashData(bytes));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }
}
