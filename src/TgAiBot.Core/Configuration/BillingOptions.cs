using System.ComponentModel.DataAnnotations;

namespace TgAiBot.Core.Configuration;

/// <summary>
/// Low balance alerts. Reading the balance needs the Yandex Cloud Billing API, which accepts only IAM tokens
/// (not the AI Studio API key): an authorized key of a service account with the billing.accounts.viewer role
/// on the billing account. Without it the bot compares its own estimated spend with <see cref="MonthlyBudgetRub"/>.
/// </summary>
public sealed class BillingOptions
{
    public const string SectionName = "Billing";

    /// <summary>Billing account id (console → Billing → account). Env: YANDEX_BILLING_ACCOUNT_ID.</summary>
    public string? BillingAccountId { get; set; }

    /// <summary>Path to the authorized key JSON of the service account. Env: YANDEX_SA_KEY_FILE. Secret.</summary>
    public string? ServiceAccountKeyFile { get; set; }

    /// <summary>The authorized key JSON itself (alternative to the file). Env: YANDEX_SA_KEY_JSON. Secret.</summary>
    public string? ServiceAccountKeyJson { get; set; }

    [Range(5, 1440)]
    public int CheckIntervalMinutes { get; set; } = 60;

    /// <summary>Admins are notified once when the balance drops below this value (₽).</summary>
    [Range(0, 10_000_000)]
    public decimal LowBalanceThresholdRub { get; set; } = 500;

    /// <summary>Fallback without billing access: monthly budget for the estimated model spend (₽); 0 disables it.</summary>
    [Range(0, 10_000_000)]
    public double MonthlyBudgetRub { get; set; }

    [Required]
    [Url]
    public string IamTokenUrl { get; set; } = "https://iam.api.cloud.yandex.net/iam/v1/tokens";

    [Required]
    [Url]
    public string BillingApiUrl { get; set; } = "https://billing.api.cloud.yandex.net/billing/v1";

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BillingAccountId) &&
        (!string.IsNullOrWhiteSpace(ServiceAccountKeyFile) || !string.IsNullOrWhiteSpace(ServiceAccountKeyJson));
}
