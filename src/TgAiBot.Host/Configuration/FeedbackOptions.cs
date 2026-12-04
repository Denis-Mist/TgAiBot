using System.ComponentModel.DataAnnotations;

namespace TgAiBot.Host.Configuration;

/// <summary>User-to-admin feedback. Bound from the <c>Feedback</c> section of appsettings.</summary>
public sealed class FeedbackOptions
{
    public const string SectionName = "Feedback";

    /// <summary>How long the user has to type a message after pressing «Обратная связь», and how long an admin has to type a reply.</summary>
    [Range(1, 120)]
    public int SessionTimeoutMinutes { get; set; } = 10;

    /// <summary>Maximum feedback messages one user can send in a rolling hour.</summary>
    [Range(1, 100)]
    public int MaxMessagesPerHour { get; set; } = 5;

    /// <summary>Maximum length of a feedback message or an admin reply, in characters.</summary>
    [Range(100, 4096)]
    public int MaxMessageLength { get; set; } = 2000;

    /// <summary>How many recent tickets the admin «Обращения» screen lists.</summary>
    [Range(1, 50)]
    public int RecentListLimit { get; set; } = 10;
}
