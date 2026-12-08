using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using TgAiBot.Host.Configuration;
using TgAiBot.Host.Infrastructure;

namespace TgAiBot.Host.Telegram;

/// <summary>Talks to Telegram on behalf of the bot.</summary>
public interface ITelegramSender
{
    /// <summary>Sends plain text; <paramref name="markup"/> is attached to the last part of a split message.</summary>
    Task<int?> SendTextAsync(long chatId, string text, CancellationToken cancellationToken, ReplyMarkup? markup = null);

    /// <summary>Sends a UI screen as HTML (the caller escapes dynamic values); returns the message id, or null when not delivered.</summary>
    Task<int?> SendHtmlAsync(long chatId, string html, ReplyMarkup? markup, CancellationToken cancellationToken);

    /// <summary>
    /// Edits a message in place. Returns true when the message now shows the text ("message is not modified" counts as success)
    /// and false when it cannot be edited (deleted, too old, ...), so that the caller can send a new one.
    /// </summary>
    Task<bool> EditHtmlAsync(long chatId, int messageId, string html, InlineKeyboardMarkup? markup, CancellationToken cancellationToken);

    /// <summary>Deletes a message; "not found" and the 48-hour limit are ignored. Returns whether it was deleted.</summary>
    Task<bool> DeleteMessageAsync(long chatId, int messageId, CancellationToken cancellationToken);

    Task SendTypingAsync(long chatId, CancellationToken cancellationToken);

    Task AnswerCallbackAsync(string callbackId, string? text, CancellationToken cancellationToken);

    Task DownloadFileAsync(string fileId, Stream destination, CancellationToken cancellationToken);

    /// <summary>Copies a user message (text, photo or document) to an admin chat. Returns the new message id, or null on failure.</summary>
    Task<int?> CopyMessageAsync(long toChatId, long fromChatId, int messageId, CancellationToken cancellationToken);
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

    public async Task<int?> SendTextAsync(long chatId, string text, CancellationToken cancellationToken, ReplyMarkup? markup = null)
    {
        var parts = Split(text, MaxMessageLength);
        int? lastId = null;
        for (var i = 0; i < parts.Count; i++)
        {
            var partMarkup = i == parts.Count - 1 ? markup : null;
            lastId = await TrySendAsync(chatId, parts[i], partMarkup, retry: true, cancellationToken).ConfigureAwait(false);
            if (lastId is null)
            {
                return null;
            }
        }

        return lastId;
    }

    public Task<int?> SendHtmlAsync(long chatId, string html, ReplyMarkup? markup, CancellationToken cancellationToken) =>
        SendHtmlCoreAsync(chatId, Truncate(html), markup, retry: true, cancellationToken);

    private async Task<int?> SendHtmlCoreAsync(
        long chatId, string html, ReplyMarkup? markup, bool retry, CancellationToken cancellationToken)
    {
        try
        {
            return (await bot.SendMessage(chatId, html, ParseMode.Html, replyMarkup: markup, cancellationToken: cancellationToken).ConfigureAwait(false)).Id;
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 429 && retry)
        {
            var seconds = Math.Clamp(ex.Parameters?.RetryAfter ?? 1, 1, MaxRetryAfterSeconds);
            LogRateLimited(logger, seconds);
            await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
            return await SendHtmlCoreAsync(chatId, html, markup, retry: false, cancellationToken).ConfigureAwait(false);
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 400 && IsParseError(ex))
        {
            LogSendFailed(logger, ex.ErrorCode, Mask(ex.Message));
            return await TrySendAsync(chatId, StripHtml(html), markup, retry: true, cancellationToken).ConfigureAwait(false);
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 403)
        {
            LogBlocked(logger, chatId);
            return null;
        }
        catch (RequestException ex)
        {
            LogSendFailed(logger, (ex as ApiRequestException)?.ErrorCode ?? 0, Mask(ex.Message));
            return null;
        }
    }

    public async Task<bool> EditHtmlAsync(long chatId, int messageId, string html, InlineKeyboardMarkup? markup, CancellationToken cancellationToken)
    {
        html = Truncate(html);
        try
        {
            await bot.EditMessageText(chatId, messageId, html, ParseMode.Html, replyMarkup: markup, cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (ApiRequestException ex) when (IsNotModified(ex))
        {
            return true;
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 400 && IsParseError(ex))
        {
            try
            {
                await bot.EditMessageText(chatId, messageId, StripHtml(html), replyMarkup: markup, cancellationToken: cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (ApiRequestException inner) when (IsNotModified(inner))
            {
                return true;
            }
            catch (RequestException)
            {
                return false;
            }
        }
        catch (RequestException ex)
        {
            LogSendFailed(logger, (ex as ApiRequestException)?.ErrorCode ?? 0, Mask(ex.Message));
            return false;
        }
    }

    public async Task<bool> DeleteMessageAsync(long chatId, int messageId, CancellationToken cancellationToken)
    {
        try
        {
            await bot.DeleteMessage(chatId, messageId, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (RequestException ex)
        {
            // "message to delete not found", "message can't be deleted" (older than 48 hours) and the like: not an error for the UI.
            LogDeleteSkipped(logger, (ex as ApiRequestException)?.ErrorCode ?? 0);
            return false;
        }
    }

    internal static bool IsNotModified(ApiRequestException ex) =>
        ex.ErrorCode == 400 && ex.Message.Contains("not modified", StringComparison.OrdinalIgnoreCase);

    private static bool IsParseError(ApiRequestException ex) =>
        ex.Message.Contains("parse entities", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("can't parse", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Keeps a long HTML screen inside Telegram's limit without cutting a tag or a surrogate pair in half.
    /// An opened blockquote or bold tag is closed; if that still does not fit, the tags are dropped.
    /// </summary>
    internal static string Truncate(string html)
    {
        if (html.Length <= MaxMessageLength)
        {
            return html;
        }

        // Leave room for an ellipsis and a closing blockquote, the longest tag these screens open.
        var cut = MaxMessageLength - 1 - "</blockquote>".Length;
        if (cut < 1)
        {
            cut = MaxMessageLength - 1;
        }

        if (char.IsHighSurrogate(html[cut - 1]))
        {
            cut--;
        }

        var openBracket = html.LastIndexOf('<', cut - 1);
        var closeBracket = html.LastIndexOf('>', cut - 1);
        if (openBracket > closeBracket)
        {
            cut = openBracket;
        }

        var text = (cut <= 0 ? string.Empty : html[..cut]).TrimEnd() + "…";
        text = CloseTag(text, "<b>", "</b>");
        text = CloseTag(text, "<blockquote", "</blockquote>");
        if (text.Length <= MaxMessageLength)
        {
            return text;
        }

        var plain = StripHtml(html);
        return plain.Length <= MaxMessageLength ? plain : CutPlain(plain);
    }

    private static string CutPlain(string plain)
    {
        var cut = MaxMessageLength - 1;
        if (cut > 0 && cut < plain.Length && char.IsHighSurrogate(plain[cut - 1]))
        {
            cut--;
        }

        return (cut <= 0 ? string.Empty : plain[..cut]) + "…";
    }

    private static string CloseTag(string text, string open, string close)
    {
        var opened = Count(text, open);
        var closed = Count(text, close);
        while (closed < opened && text.Length + close.Length <= MaxMessageLength)
        {
            text += close;
            closed++;
        }

        return text;
    }

    private static int Count(string text, string value)
    {
        var count = 0;
        var start = 0;
        while ((start = text.IndexOf(value, start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            start += value.Length;
        }

        return count;
    }

    /// <summary>Plain-text version of an HTML screen (used when Telegram rejects the markup).</summary>
    internal static string StripHtml(string html) =>
        System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", string.Empty));

    public async Task SendTypingAsync(long chatId, CancellationToken cancellationToken)
    {
        try
        {
            await bot.SendChatAction(chatId, ChatAction.Typing, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RequestException ex)
        {
            LogSendFailed(logger, (ex as ApiRequestException)?.ErrorCode ?? 0, Mask(ex.Message));
        }
    }

    public async Task AnswerCallbackAsync(string callbackId, string? text, CancellationToken cancellationToken)
    {
        try
        {
            await bot.AnswerCallbackQuery(callbackId, text, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RequestException ex)
        {
            LogSendFailed(logger, (ex as ApiRequestException)?.ErrorCode ?? 0, Mask(ex.Message));
        }
    }

    public async Task DownloadFileAsync(string fileId, Stream destination, CancellationToken cancellationToken)
    {
        var file = await bot.GetFile(fileId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(file.FilePath))
        {
            throw new InvalidOperationException("Telegram did not return a file path (the file may be larger than 20 MB).");
        }

        await bot.DownloadFile(file.FilePath, destination, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int?> CopyMessageAsync(long toChatId, long fromChatId, int messageId, CancellationToken cancellationToken)
    {
        try
        {
            return (await bot.CopyMessage(toChatId, fromChatId, messageId, cancellationToken: cancellationToken).ConfigureAwait(false)).Id;
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 403)
        {
            LogBlocked(logger, toChatId);
            return null;
        }
        catch (RequestException ex)
        {
            LogSendFailed(logger, (ex as ApiRequestException)?.ErrorCode ?? 0, Mask(ex.Message));
            return null;
        }
    }

    private async Task<int?> TrySendAsync(long chatId, string text, ReplyMarkup? markup, bool retry, CancellationToken cancellationToken)
    {
        try
        {
            return (await bot.SendMessage(chatId, text, replyMarkup: markup, cancellationToken: cancellationToken).ConfigureAwait(false)).Id;
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 429 && retry)
        {
            var seconds = Math.Clamp(ex.Parameters?.RetryAfter ?? 1, 1, MaxRetryAfterSeconds);
            LogRateLimited(logger, seconds);
            await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
            return await TrySendAsync(chatId, text, markup, retry: false, cancellationToken).ConfigureAwait(false);
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 403)
        {
            LogBlocked(logger, chatId);
            return null;
        }
        catch (RequestException ex)
        {
            LogSendFailed(logger, (ex as ApiRequestException)?.ErrorCode ?? 0, Mask(ex.Message));
            return null;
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

            // A cut that lands on the second half of an emoji would make Telegram reject the part.
            if (cut > 0 && cut < rest.Length && char.IsHighSurrogate(rest[cut - 1]))
            {
                cut--;
            }

            if (cut <= 0)
            {
                cut = Math.Min(maxLength, rest.Length);
                if (cut < rest.Length && char.IsHighSurrogate(rest[cut - 1]))
                {
                    cut++;
                }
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

    [LoggerMessage(Level = LogLevel.Debug, Message = "Message not deleted ({ErrorCode})")]
    private static partial void LogDeleteSkipped(ILogger logger, int errorCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Telegram rate limit, retrying in {Seconds} s")]
    private static partial void LogRateLimited(ILogger logger, int seconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Chat {ChatId} blocked the bot; message not delivered")]
    private static partial void LogBlocked(ILogger logger, long chatId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Telegram request failed ({ErrorCode}): {Message}")]
    private static partial void LogSendFailed(ILogger logger, int errorCode, string message);
}
