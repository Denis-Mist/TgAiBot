using System.Text.RegularExpressions;

namespace TgAiBot.Host.Infrastructure;

/// <summary>Removes secrets from text before it is logged (Telegram puts the bot token into request URLs).</summary>
public static partial class SecretMasker
{
    public const string Mask = "***";

    public static string Apply(string? text, params string?[] secrets)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        foreach (var secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 4)
            {
                text = text.Replace(secret, Mask, StringComparison.Ordinal);
            }
        }

        return TelegramTokenRegex().Replace(text, Mask);
    }

    [GeneratedRegex(@"\d{5,}:[A-Za-z0-9_\-]{30,}")]
    private static partial Regex TelegramTokenRegex();
}
