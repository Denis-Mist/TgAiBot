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

    /// <summary>Telegram user ids of administrators, comma-separated. Env: ADMIN_TELEGRAM_IDS.</summary>
    public string? AdminIds { get; set; }

    /// <summary>Questions offered under «Частые вопросы».</summary>
    public List<string> FaqQuestions { get; set; } = [];

    public static readonly IReadOnlyList<string> DefaultFaqQuestions =
    [
        "Сколько бюджетных мест?",
        "Какой срок обучения и формы обучения?",
        "Какие экзамены нужно сдавать для поступления?",
        "Где студенты проходят практику?",
        "Кем можно работать после окончания?",
        "Как связаться с приёмной комиссией?",
    ];

    public IReadOnlyList<string> Faq => FaqQuestions.Count > 0 ? FaqQuestions : DefaultFaqQuestions;

    public IReadOnlySet<long> AdminIdSet =>
        (AdminIds ?? string.Empty)
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => long.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : 0)
            .Where(id => id != 0)
            .ToHashSet();

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BotToken);
}
