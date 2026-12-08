using Telegram.Bot.Types.ReplyMarkups;

namespace TgAiBot.Host.Telegram;

public sealed partial class MessageProcessor
{
    private static readonly HashSet<string> MenuCaptions =
    [
        Menus.AskButton, Menus.FaqButton, Menus.AboutButton, Menus.HelpButton,
        Menus.FeedbackButton, Menus.AdminButton, Menus.CancelButton, "Отмена",
    ];

    /// <summary>
    /// If the user (or admin) is in a feedback/reply session, consume the message (no language model).
    /// Menu buttons, commands and «Отмена» leave the session and are handled by the regular pipeline.
    /// </summary>
    private async Task<bool> TryHandleSessionAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        var session = await _feedback.GetSessionAsync(message.UserId, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return false;
        }

        if (IsExpired(session))
        {
            await _feedback.ClearSessionAsync(message.UserId, cancellationToken).ConfigureAwait(false);
            return false;
        }

        var text = message.Text?.Trim();
        if (IsCancelOrMenuOrCommand(text))
        {
            await _feedback.ClearSessionAsync(message.UserId, cancellationToken).ConfigureAwait(false);
            if (text is Menus.CancelButton or "Отмена")
            {
                var cancelled = session.Kind == FeedbackSessionKind.Reply ? FeedbackFormatter.ReplyCancelled : FeedbackFormatter.Cancelled;
                await ShowMenuAsync(message, cancelled, Keyboard(message.UserId), cancellationToken).ConfigureAwait(false);
                return true;
            }

            return false;
        }

        if (session.Kind == FeedbackSessionKind.Reply)
        {
            await SubmitAdminReplyAsync(message, session, cancellationToken).ConfigureAwait(false);
            return true;
        }

        await SubmitFeedbackAsync(message, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> TryHandleNativeAdminReplyAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        if (message.ReplyToMessageId is not { } replyTo)
        {
            return false;
        }

        var ticket = await _feedback.FindByForwardAsync(message.ChatId, replyTo, cancellationToken).ConfigureAwait(false);
        if (ticket is null)
        {
            return false;
        }

        var text = message.Text?.Trim();
        // A photo or file is not delivered to the user. Reject it the same way as a reply typed in the session,
        // otherwise a caption would be sent alone and the ticket would look answered.
        if (message.HasMedia || string.IsNullOrEmpty(text) || text.StartsWith('/'))
        {
            await SendWithKeyboardAsync(message.ChatId, message.UserId, FeedbackFormatter.ReplyEmpty, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (text.Length > _feedbackOptions.MaxMessageLength)
        {
            await SendWithKeyboardAsync(message.ChatId, message.UserId, FeedbackFormatter.TooLong(_feedbackOptions.MaxMessageLength), cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        await DeliverAdminReplyAsync(ticket, text, message.ChatId, message.UserId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task BeginFeedbackAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        if (await AtRateLimitAsync(message.UserId, cancellationToken).ConfigureAwait(false))
        {
            await ShowMenuAsync(message, FeedbackFormatter.RateLimited, Keyboard(message.UserId), cancellationToken).ConfigureAwait(false);
            return;
        }

        await _feedback.SetSessionAsync(
            new FeedbackSession(message.UserId, FeedbackSessionKind.Feedback, null, _time.GetUtcNow()), cancellationToken).ConfigureAwait(false);
        await ShowMenuAsync(message, FeedbackFormatter.PromptHtml(_feedbackOptions.SessionTimeoutMinutes), Menus.FeedbackCancel(), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task BeginFeedbackFromCallbackAsync(IncomingCallback callback, CancellationToken cancellationToken)
    {
        if (await AtRateLimitAsync(callback.UserId, cancellationToken).ConfigureAwait(false))
        {
            await ShowInlineAsync(callback, FeedbackFormatter.RateLimited, Menus.HomeOnly(), cancellationToken).ConfigureAwait(false);
            return;
        }

        await _feedback.SetSessionAsync(
            new FeedbackSession(callback.UserId, FeedbackSessionKind.Feedback, null, _time.GetUtcNow()), cancellationToken).ConfigureAwait(false);
        await ShowInlineAsync(callback, FeedbackFormatter.PromptHtml(_feedbackOptions.SessionTimeoutMinutes), Menus.FeedbackCancel(), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task HandleFeedbackCallbackAsync(IncomingCallback callback, bool isAdmin, CancellationToken cancellationToken)
    {
        if (callback.Data == "fb:cancel")
        {
            var session = await _feedback.GetSessionAsync(callback.UserId, cancellationToken).ConfigureAwait(false);
            await _feedback.ClearSessionAsync(callback.UserId, cancellationToken).ConfigureAwait(false);
            var text = session?.Kind == FeedbackSessionKind.Reply ? FeedbackFormatter.ReplyCancelled : FeedbackFormatter.Cancelled;
            await ShowInlineAsync(callback, text, Menus.HomeOnly(), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (callback.Data.StartsWith("fb:reply:", StringComparison.Ordinal) &&
            long.TryParse(callback.Data.AsSpan("fb:reply:".Length), System.Globalization.CultureInfo.InvariantCulture, out var id))
        {
            if (!isAdmin)
            {
                return;
            }

            var ticket = await _feedback.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (ticket is null)
            {
                await _sender.SendHtmlAsync(callback.ChatId, FeedbackFormatter.ReplyMissing, Keyboard(callback.UserId), cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            await _feedback.SetSessionAsync(
                new FeedbackSession(callback.UserId, FeedbackSessionKind.Reply, id, _time.GetUtcNow()), cancellationToken).ConfigureAwait(false);
            // Do not edit the original ticket message — send a new prompt.
            if (await _sender.SendHtmlAsync(callback.ChatId, FeedbackFormatter.ReplyPrompt, Menus.FeedbackCancel(), cancellationToken)
                    .ConfigureAwait(false) is { } promptId)
            {
                _menus[callback.ChatId] = promptId;
            }

            return;
        }
    }

    private async Task SubmitFeedbackAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        var hasMedia = message.HasMedia;
        var text = message.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            if (!hasMedia)
            {
                await SendWithKeyboardAsync(message.ChatId, message.UserId, FeedbackFormatter.Empty, cancellationToken).ConfigureAwait(false);
                return;
            }

            text = FeedbackFormatter.MediaOnly;
        }

        if (text.Length > _feedbackOptions.MaxMessageLength)
        {
            await SendWithKeyboardAsync(message.ChatId, message.UserId, FeedbackFormatter.TooLong(_feedbackOptions.MaxMessageLength), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (await AtRateLimitAsync(message.UserId, cancellationToken).ConfigureAwait(false))
        {
            await _feedback.ClearSessionAsync(message.UserId, cancellationToken).ConfigureAwait(false);
            await SendWithKeyboardAsync(message.ChatId, message.UserId, FeedbackFormatter.RateLimited, cancellationToken).ConfigureAwait(false);
            return;
        }

        var ticket = await _feedback.AddAsync(
            message.UserId,
            message.ChatId,
            FeedbackFormatter.DisplayName(message.FirstName, message.LastName),
            string.IsNullOrWhiteSpace(message.Username) ? null : message.Username,
            text,
            hasMedia,
            cancellationToken).ConfigureAwait(false);
        await _feedback.ClearSessionAsync(message.UserId, cancellationToken).ConfigureAwait(false);

        var admins = _admin.AdminIds;
        var notice = FeedbackFormatter.AdminNotice(ticket);
        var replyButton = new InlineKeyboardMarkup(
            [[InlineKeyboardButton.WithCallbackData("✉️ Ответить", $"fb:reply:{ticket.Id}")]]);
        foreach (var adminId in admins)
        {
            if (await _sender.SendHtmlAsync(adminId, notice, replyButton, cancellationToken).ConfigureAwait(false) is { } sentId)
            {
                await _feedback.RememberForwardAsync(ticket.Id, adminId, sentId, cancellationToken).ConfigureAwait(false);
            }

            if (hasMedia && message.MessageId > 0 &&
                await _sender.CopyMessageAsync(adminId, message.ChatId, message.MessageId, cancellationToken).ConfigureAwait(false) is { } copyId)
            {
                await _feedback.RememberForwardAsync(ticket.Id, adminId, copyId, cancellationToken).ConfigureAwait(false);
            }
        }

        var confirmation = admins.Count == 0 ? FeedbackFormatter.SavedNoAdmins : FeedbackFormatter.Confirmation;
        await SendWithKeyboardAsync(message.ChatId, message.UserId, confirmation, cancellationToken).ConfigureAwait(false);
    }

    private async Task SubmitAdminReplyAsync(IncomingMessage message, FeedbackSession session, CancellationToken cancellationToken)
    {
        var text = message.Text?.Trim();
        if (string.IsNullOrEmpty(text) || message.HasMedia)
        {
            await SendWithKeyboardAsync(message.ChatId, message.UserId, FeedbackFormatter.ReplyEmpty, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (text.Length > _feedbackOptions.MaxMessageLength)
        {
            await SendWithKeyboardAsync(message.ChatId, message.UserId, FeedbackFormatter.TooLong(_feedbackOptions.MaxMessageLength), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var ticket = session.FeedbackId is { } id
            ? await _feedback.GetAsync(id, cancellationToken).ConfigureAwait(false)
            : null;
        if (ticket is null)
        {
            await _feedback.ClearSessionAsync(message.UserId, cancellationToken).ConfigureAwait(false);
            await SendWithKeyboardAsync(message.ChatId, message.UserId, FeedbackFormatter.ReplyMissing, cancellationToken).ConfigureAwait(false);
            return;
        }

        await DeliverAdminReplyAsync(ticket, text, message.ChatId, message.UserId, cancellationToken).ConfigureAwait(false);
    }

    private async Task DeliverAdminReplyAsync(
        FeedbackMessage ticket, string text, long adminChatId, long adminUserId, CancellationToken cancellationToken)
    {
        var delivered = await _sender.SendHtmlAsync(ticket.ChatId, FeedbackFormatter.UserReply(text), Keyboard(ticket.UserId), cancellationToken)
            .ConfigureAwait(false);
        await _feedback.ClearSessionAsync(adminUserId, cancellationToken).ConfigureAwait(false);
        if (delivered is null)
        {
            // Leave the ticket unanswered: a blocked user or a network error must not swallow the reply.
            await SendWithKeyboardAsync(adminChatId, adminUserId, FeedbackFormatter.ReplyNotDelivered, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _feedback.MarkAnsweredAsync(ticket.Id, text, cancellationToken).ConfigureAwait(false);
        await SendWithKeyboardAsync(adminChatId, adminUserId, FeedbackFormatter.ReplySent, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> AtRateLimitAsync(long userId, CancellationToken cancellationToken) =>
        await _feedback.CountRecentAsync(userId, TimeSpan.FromHours(1), cancellationToken).ConfigureAwait(false)
            >= _feedbackOptions.MaxMessagesPerHour;

    private bool IsExpired(FeedbackSession session) =>
        _time.GetUtcNow() - session.Started > TimeSpan.FromMinutes(_feedbackOptions.SessionTimeoutMinutes);

    private static bool IsCancelOrMenuOrCommand(string? text) =>
        !string.IsNullOrEmpty(text) && (text.StartsWith('/') || MenuCaptions.Contains(text));
}
