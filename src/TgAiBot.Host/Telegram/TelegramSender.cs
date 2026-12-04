using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types.Enums;
using TgAiBot.Host.Configuration;
using TgAiBot.Host.Infrastructure;

namespace TgAiBot.Host.Telegram;

/// <summary>Sends replies to Telegram.</summary>
public interface ITelegramSender
{
    Task SendTextAsync(long chatId, string text, CancellationToken cancellationToken);

    Task SendTypingAsync(long chatId, CancellationToken cancellationToken);
}

/// <summary>
/// Plain-text sender: splits long answers at the 4096-character limit (on paragraph/line/space boundaries),
/// waits once on 429 «retry after», logs 403 (the user blocked the bot) without failing.
/// </summary>
public sealed partial class TelegramSender(
    ITelegramBotClient bot,
    IOptions<TelegramOptions> options,
    ILogger<TelegramSender> logger) : ITelegramSender
{
    public const int MaxMessageLength = 4096;
    private const int MaxRetryAfterSeconds = 30;

    public async Task SendTextAsync(long chatId, string text, CancellationToken cancellationToken)
    {
        foreach (var part in Split(text, MaxMessageLength))
        {
            if (!await TrySendAsync(chatId, part, retry: true, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    public async Task SendTypingAsync(long chatId, CancellationToken cancellationToken)
    {
        try
        {
            await bot.SendChatAction(chatId, ChatAction.Typing, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (ApiRequestException ex)
        {
            LogSendFailed(logger, ex.ErrorCode, Mask(ex.Message));
        }
        catch (RequestException ex)
        {
            LogSendFailed(logger, 0, Mask(ex.Message));
        }
    }

    private async Task<bool> TrySendAsync(long chatId, string text, bool retry, CancellationToken cancellationToken)
    {
        try
        {
            await bot.SendMessage(chatId, text, cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 429 && retry)
        {
            var seconds = Math.Clamp(ex.Parameters?.RetryAfter ?? 1, 1, MaxRetryAfterSeconds);
            LogRateLimited(logger, seconds);
            await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
            return await TrySendAsync(chatId, text, retry: false, cancellationToken).ConfigureAwait(false);
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 403)
        {
            LogBlocked(logger, chatId);
            return false;
        }
        catch (ApiRequestException ex)
        {
            LogSendFailed(logger, ex.ErrorCode, Mask(ex.Message));
            return false;
        }
        catch (RequestException ex)
        {
            LogSendFailed(logger, 0, Mask(ex.Message));
            return false;
        }
    }

    private string Mask(string message) => SecretMasker.Apply(message, options.Value.BotToken);

    /// <summary>Splits text into parts not longer than <paramref name="maxLength"/>, preferring paragraph, line and word boundaries.</summary>
    public static IReadOnlyList<string> Split(string text, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parts = new List<string>();
        var rest = text.Trim();
        while (rest.Length > maxLength)
        {
            var window = rest[..maxLength];
            var cut = window.LastIndexOf("\n\n", StringComparison.Ordinal);
            if (cut < maxLength / 2)
            {
                cut = window.LastIndexOf('\n');
            }

            if (cut < maxLength / 2)
            {
                cut = window.LastIndexOf(' ');
            }

            if (cut < maxLength / 2)
            {
                cut = maxLength;
            }

            parts.Add(rest[..cut].TrimEnd());
            rest = rest[cut..].TrimStart();
        }

        if (rest.Length > 0)
        {
            parts.Add(rest);
        }

        return parts;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Telegram rate limit, retrying in {Seconds} s")]
    private static partial void LogRateLimited(ILogger logger, int seconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Chat {ChatId} blocked the bot; message not delivered")]
    private static partial void LogBlocked(ILogger logger, long chatId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Telegram send failed ({ErrorCode}): {Message}")]
    private static partial void LogSendFailed(ILogger logger, int errorCode, string message);
}
