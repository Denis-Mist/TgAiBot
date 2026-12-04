namespace TgAiBot.Core.KnowledgeBase;

/// <summary>
/// Runs an action once after a burst of triggers has been quiet for <paramref name="delay"/>
/// (file copies produce many change events). Triggers during a running action schedule one more run.
/// </summary>
public sealed class Debouncer(TimeSpan delay, Func<CancellationToken, Task> action, TimeProvider timeProvider) : IDisposable
{
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _disposed = new();
    private CancellationTokenSource? _pending;
    private Task _running = Task.CompletedTask;

    /// <summary>Completes when the current scheduled run (if any) has finished. For tests and shutdown.</summary>
    public Task Idle
    {
        get
        {
            lock (_lock)
            {
                return _running;
            }
        }
    }

    /// <summary>The last exception thrown by the action (the debouncer keeps working after a failure).</summary>
    public Exception? LastError { get; private set; }

    public void Trigger()
    {
        lock (_lock)
        {
            if (_disposed.IsCancellationRequested)
            {
                return;
            }

            _pending?.Cancel();
            _pending?.Dispose();
            _pending = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token);
            var token = _pending.Token;
            var previous = _running;
            _running = RunAsync(previous, token);
        }
    }

    private async Task RunAsync(Task previous, CancellationToken token)
    {
        try
        {
            await Task.Delay(delay, timeProvider, token).ConfigureAwait(false);
            await previous.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await action(_disposed.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Superseded by a newer trigger or disposed: nothing to do.
            return;
        }
        catch (Exception ex)
        {
            // The action logs its own failures; keep the chain alive for the next trigger.
            LastError = ex;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed.Cancel();
            _pending?.Dispose();
        }

        _disposed.Dispose();
    }
}
