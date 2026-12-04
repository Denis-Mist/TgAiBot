namespace TgAiBot.Host.Infrastructure;

/// <summary>
/// Short environment variable names for secrets: TELEGRAM_BOT_TOKEN, YANDEX_API_KEY, YANDEX_FOLDER_ID
/// (the standard Telegram__BotToken / YandexAi__ApiKey / YandexAi__FolderId work as well).
/// DATA_DIR moves all working data (documents, knowledge.db, bot.db, logs) into one folder — for Docker it is the volume.
/// </summary>
public static class EnvironmentAliases
{
    public static readonly IReadOnlyDictionary<string, string> Map = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["TELEGRAM_BOT_TOKEN"] = "Telegram:BotToken",
        ["YANDEX_API_KEY"] = "YandexAi:ApiKey",
        ["YANDEX_FOLDER_ID"] = "YandexAi:FolderId",
        ["YANDEX_MODEL_URI"] = "YandexAi:ModelUri",
        ["YANDEX_MODEL"] = "YandexAi:ModelName",
        ["YANDEX_API_KIND"] = "YandexAi:Api",
        ["YANDEX_BASE_URL"] = "YandexAi:BaseUrl",
        ["ADMIN_TELEGRAM_IDS"] = "Telegram:AdminIds",
        ["YANDEX_BILLING_ACCOUNT_ID"] = "Billing:BillingAccountId",
        ["YANDEX_SA_KEY_FILE"] = "Billing:ServiceAccountKeyFile",
        ["YANDEX_SA_KEY_JSON"] = "Billing:ServiceAccountKeyJson",
    };

    public static IEnumerable<KeyValuePair<string, string?>> Resolve(Func<string, string?> getVariable)
    {
        ArgumentNullException.ThrowIfNull(getVariable);
        if (getVariable("DATA_DIR") is { } dataDir && !string.IsNullOrWhiteSpace(dataDir))
        {
            var root = dataDir.Trim().TrimEnd('/', '\\');
            yield return new("KnowledgeBase:SourceDirectory", root + "/documents");
            yield return new("KnowledgeBase:DatabasePath", root + "/knowledge.db");
            yield return new("KnowledgeBase:StateDatabasePath", root + "/bot.db");
            yield return new("Serilog:WriteTo:1:Args:path", root + "/logs/tgaibot-.log");
        }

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
