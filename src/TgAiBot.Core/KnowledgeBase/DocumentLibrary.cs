using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;

namespace TgAiBot.Core.KnowledgeBase;

public sealed record StoredDocument(string FileName, long SizeBytes, DateTimeOffset ModifiedAt, bool IsReplaced = false);

public sealed record DocumentUploadResult(string FileName, bool Replaced, int TextBlocks, KnowledgeBuildResult Build, IReadOnlyList<string> Warnings);

/// <summary>Thrown when an uploaded document is rejected; the message is shown to the administrator.</summary>
public sealed class DocumentRejectedException : Exception
{
    public DocumentRejectedException()
    {
    }

    public DocumentRejectedException(string message)
        : base(message)
    {
    }

    public DocumentRejectedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The documents the bot answers from: listing, upload (validated by a trial extraction), deletion and reindexing.
/// All changes are serialized and followed by a rebuild of the knowledge base.
/// </summary>
public sealed partial class DocumentLibrary(
    KnowledgeBaseProvider provider,
    IEnumerable<IDocumentExtractor> extractors,
    IOptions<KnowledgeBaseOptions> options,
    ILogger<DocumentLibrary> logger) : IDisposable
{
    public static readonly IReadOnlyList<string> AllowedExtensions = [".md", ".markdown", ".txt", ".docx", ".pptx", ".pdf"];

    private readonly IReadOnlyList<IDocumentExtractor> _extractors = [.. extractors];
    private readonly SemaphoreSlim _lock = new(1, 1);

    public string Folder => PathResolver.Resolve(options.Value.SourceDirectory);

    public IReadOnlyList<StoredDocument> List()
    {
        if (!Directory.Exists(Folder))
        {
            return [];
        }

        var files = Directory.EnumerateFiles(Folder)
            .Where(f => IsAllowed(f) && !Path.GetFileName(f).StartsWith("~$", StringComparison.Ordinal) && !Path.GetFileName(f).StartsWith('.'))
            .ToList();
        var replaced = MarkdownFrontMatter.ReplacedBy(files);
        return [.. files
            .Select(f => new FileInfo(f))
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => new StoredDocument(f.Name, f.Length, f.LastWriteTimeUtc, replaced.Contains(f.Name)))];
    }

    public static bool IsAllowed(string fileName) =>
        AllowedExtensions.Contains(Path.GetExtension(fileName).ToLowerInvariant());

    /// <summary>Checks name and size before downloading. Returns an error text for the administrator or null.</summary>
    public string? Precheck(string? fileName, long? sizeBytes)
    {
        if (string.IsNullOrWhiteSpace(fileName) || !IsAllowed(fileName))
        {
            return "Поддерживаются файлы .md (основной формат), .txt, .docx, .pptx и .pdf.";
        }

        if (sizeBytes is { } size && size > options.Value.MaxUploadBytes)
        {
            return $"Файл слишком большой: {size / 1024.0 / 1024.0:F1} МБ, максимум {options.Value.MaxUploadBytes / 1024.0 / 1024.0:F0} МБ.";
        }

        return null;
    }

    public async Task<DocumentUploadResult> AddAsync(string fileName, Stream content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var safeName = SanitizeFileName(fileName);
        if (Precheck(safeName, null) is { } error)
        {
            throw new DocumentRejectedException(error);
        }

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        var temp = Path.Combine(Path.GetTempPath(), $"tgaibot-upload-{Guid.NewGuid():N}{Path.GetExtension(safeName)}");
        try
        {
            await using (var file = File.Create(temp))
            {
                await CopyLimitedAsync(content, file, options.Value.MaxUploadBytes, cancellationToken).ConfigureAwait(false);
            }

            ExtractedDocument extracted;
            try
            {
                extracted = await _extractors.First(e => e.CanHandle(temp)).ExtractAsync(temp, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogRejected(logger, safeName, ex.GetType().Name, ex.Message);
                throw new DocumentRejectedException("Не удалось прочитать файл — возможно, он повреждён или защищён паролем.", ex);
            }

            if (extracted.Units.Count == 0)
            {
                throw new DocumentRejectedException("В файле не найден текст (возможно, это скан без текстового слоя).");
            }

            Directory.CreateDirectory(Folder);
            var target = Path.Combine(Folder, safeName);
            var replaced = File.Exists(target);
            File.Move(temp, target, overwrite: true);
            var build = await provider.InitializeAsync(forceRebuild: false, cancellationToken).ConfigureAwait(false);
            LogAdded(logger, safeName, replaced, extracted.Units.Count);
            return new DocumentUploadResult(safeName, replaced, extracted.Units.Count, build, extracted.Warnings);
        }
        finally
        {
            File.Delete(temp);
            _lock.Release();
        }
    }

    public async Task<KnowledgeBuildResult> DeleteAsync(string fileName, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var document = List().FirstOrDefault(d => d.FileName == fileName)
                ?? throw new DocumentRejectedException("Документ не найден.");
            File.Delete(Path.Combine(Folder, document.FileName));
            LogDeleted(logger, document.FileName);
            return await provider.InitializeAsync(forceRebuild: false, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Full rebuild (<paramref name="force"/>) or incremental sync of changed files.</summary>
    public async Task<KnowledgeBuildResult> ReindexAsync(CancellationToken cancellationToken, bool force = true)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await provider.InitializeAsync(forceRebuild: force, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    internal static string SanitizeFileName(string fileName)
    {
        var name = Path.GetFileName(fileName ?? string.Empty).Trim();
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }

        return name.StartsWith('.') ? "_" + name : name;
    }

    private static async Task CopyLimitedAsync(Stream source, Stream target, long limit, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > limit)
            {
                throw new DocumentRejectedException("Файл слишком большой.");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose() => _lock.Dispose();

    [LoggerMessage(Level = LogLevel.Information, Message = "Document {File} added (replaced: {Replaced}), {Units} text blocks")]
    private static partial void LogAdded(ILogger logger, string file, bool replaced, int units);

    [LoggerMessage(Level = LogLevel.Information, Message = "Document {File} deleted")]
    private static partial void LogDeleted(ILogger logger, string file);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Upload {File} rejected: {ExceptionType}: {Message}")]
    private static partial void LogRejected(ILogger logger, string file, string exceptionType, string message);
}
