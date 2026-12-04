namespace TgAiBot.Core.State;

/// <summary>Sends urgent notices to the bot administrators (implemented by the Telegram host).</summary>
public interface IAdminAlerts
{
    /// <summary>Sends <paramref name="message"/> unless an alert with the same <paramref name="key"/> was sent within the throttle period.</summary>
    Task AlertAsync(string key, string message, CancellationToken cancellationToken);
}

/// <summary>Used when no administrators are configured (CLI, tests).</summary>
public sealed class NoAdminAlerts : IAdminAlerts
{
    public Task AlertAsync(string key, string message, CancellationToken cancellationToken) => Task.CompletedTask;
}
