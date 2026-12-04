using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.KnowledgeBase;

namespace TgAiBot.Host.Infrastructure;

/// <summary>
/// Watches the documents folder: when files are added, edited, renamed or deleted (for example, a Markdown file
/// edited on the server), the index is updated incrementally after a quiet period (debounce), so only the changed
/// files are re-extracted and the knowledge base version changes (cached answers become stale).
/// </summary>
public sealed partial class DocumentWatcherService(
    DocumentLibrary library,
    IOptions<KnowledgeBaseOptions> options,
    TimeProvider timeProvider,
    ILogger<DocumentWatcherService> logger) : IHostedService, IDisposable
{
    private FileSystemWatcher? _watcher;
    private Debouncer? _debouncer;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.WatchForChanges)
        {
            return Task.CompletedTask;
        }

        Directory.CreateDirectory(library.Folder);
        _debouncer = new Debouncer(TimeSpan.FromMilliseconds(options.Value.WatchDebounceMilliseconds), SyncAsync, timeProvider);
        _watcher = new FileSystemWatcher(library.Folder)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        _watcher.Created += OnChanged;
        _watcher.Changed += OnChanged;
        _watcher.Deleted += OnChanged;
        _watcher.Renamed += OnChanged;
        _watcher.Error += (_, e) =>
        {
            LogWatcherError(logger, e.GetException().Message);
            _debouncer?.Trigger();
        };
        _watcher.EnableRaisingEvents = true;
        LogWatching(logger, library.Folder);
        return Task.CompletedTask;
    }

    /// <summary>Whether a change of this file can affect the index (temporary and lock files are ignored).</summary>
    internal static bool IsRelevant(string? path)
    {
        var name = Path.GetFileName(path);
        return !string.IsNullOrEmpty(name) && !name.StartsWith("~$", StringComparison.Ordinal) && !name.StartsWith('.') &&
               (DocumentLibrary.IsAllowed(name) || !Path.HasExtension(name));
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        if (IsRelevant(e.FullPath) || (e is RenamedEventArgs renamed && IsRelevant(renamed.OldFullPath)))
        {
            _debouncer?.Trigger();
        }
    }

    private async Task SyncAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await library.ReindexAsync(cancellationToken, force: false).ConfigureAwait(false);
            if (result.Rebuilt)
            {
                LogSynced(logger, result.Added, result.Updated, result.Removed, result.Version);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSyncFailed(logger, ex.GetType().Name, ex.Message);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _watcher = null;
        _debouncer?.Dispose();
        _debouncer = null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Watching {Folder} for document changes")]
    private static partial void LogWatching(ILogger logger, string folder);

    [LoggerMessage(Level = LogLevel.Information, Message = "Documents changed: +{Added} new, {Updated} changed, -{Removed} removed; knowledge base version {Version}")]
    private static partial void LogSynced(ILogger logger, int added, int updated, int removed, string version);

    [LoggerMessage(Level = LogLevel.Error, Message = "Automatic reindex failed: {Error}: {Message}")]
    private static partial void LogSyncFailed(ILogger logger, string error, string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Document watcher error: {Message}")]
    private static partial void LogWatcherError(ILogger logger, string message);
}
