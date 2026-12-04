using System.ComponentModel.DataAnnotations;

namespace TgAiBot.Host.Configuration;

/// <summary>Telegram settings. The bot token is a secret: environment variable TELEGRAM_BOT_TOKEN or User Secrets only.</summary>
public sealed class TelegramOptions
{
    public const string SectionName = "Telegram";

    public string? BotToken { get; set; }

    /// <summary>Drop updates that arrived while the bot was offline.</summary>
    public bool DropPendingUpdates { get; set; } = true;

    [Range(1, 50)]
    public int LongPollingTimeoutSeconds { get; set; } = 30;

    /// <summary>Questions per user per minute.</summary>
    [Range(1, 1000)]
    public int UserRequestsPerMinute { get; set; } = 6;

    /// <summary>Questions processed at the same time across all users.</summary>
    [Range(1, 100)]
    public int MaxConcurrentRequests { get; set; } = 4;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BotToken);
}
