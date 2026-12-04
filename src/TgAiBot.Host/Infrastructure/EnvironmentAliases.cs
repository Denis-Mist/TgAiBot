namespace TgAiBot.Host.Infrastructure;

/// <summary>
/// Short environment variable names for secrets: TELEGRAM_BOT_TOKEN, YANDEX_API_KEY, YANDEX_FOLDER_ID
/// (the standard Telegram__BotToken / YandexAi__ApiKey / YandexAi__FolderId work as well).
/// </summary>
public static class EnvironmentAliases
{
    public static readonly IReadOnlyDictionary<string, string> Map = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["TELEGRAM_BOT_TOKEN"] = "Telegram:BotToken",
        ["YANDEX_API_KEY"] = "YandexAi:ApiKey",
        ["YANDEX_FOLDER_ID"] = "YandexAi:FolderId",
        ["YANDEX_MODEL_URI"] = "YandexAi:ModelUri",
        ["ADMIN_TELEGRAM_IDS"] = "Telegram:AdminIds",
        ["YANDEX_BILLING_ACCOUNT_ID"] = "Billing:BillingAccountId",
        ["YANDEX_SA_KEY_FILE"] = "Billing:ServiceAccountKeyFile",
        ["YANDEX_SA_KEY_JSON"] = "Billing:ServiceAccountKeyJson",
    };

    public static IEnumerable<KeyValuePair<string, string?>> Resolve(Func<string, string?> getVariable)
    {
        ArgumentNullException.ThrowIfNull(getVariable);
        foreach (var (variable, key) in Map)
        {
            var value = getVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                yield return new KeyValuePair<string, string?>(key, value.Trim());
            }
        }
    }
}
