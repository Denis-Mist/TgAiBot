using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using TgAiBot.Core.State;
using TgAiBot.Host.Configuration;

namespace TgAiBot.Host.Telegram;

/// <summary>Sends alerts to every administrator; the same alert key is sent at most once per hour.</summary>
public sealed partial class TelegramAdminAlerts(
    IServiceProvider services,
    IOptions<TelegramOptions> options,
    TimeProvider timeProvider,
    ILogger<TelegramAdminAlerts> logger) : IAdminAlerts
{
    public static readonly TimeSpan ThrottlePeriod = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _sent = new(StringComparer.Ordinal);

    public async Task AlertAsync(string key, string message, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (_sent.TryGetValue(key, out var last) && now - last < ThrottlePeriod)
        {
            return;
        }

        _sent[key] = now;
        var admins = options.Value.AdminIdSet;
        LogAlert(logger, key, admins.Count);
        if (admins.Count == 0 || !options.Value.IsConfigured)
        {
            return;
        }

        var sender = services.GetRequiredService<ITelegramSender>();
        foreach (var admin in admins)
        {
            await sender.SendTextAsync(admin, message, cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Admin alert {Key} sent to {Admins} administrator(s)")]
    private static partial void LogAlert(ILogger logger, string key, int admins);
}
