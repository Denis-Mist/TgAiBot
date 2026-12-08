using System.Collections.Concurrent;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using Telegram.Bot.Types.ReplyMarkups;
using TgAiBot.Core.Answering;
using TgAiBot.Host.Configuration;
using TgAiBot.Host.Infrastructure;

namespace TgAiBot.Host.Telegram;

/// <summary>An incoming Telegram message reduced to what the bot needs.</summary>
public sealed record IncomingMessage(
    long ChatId,
    long UserId,
    string? Text,
    IncomingDocument? Document = null,
    int MessageId = 0,
    string? FirstName = null,
    string? LastName = null,
    string? Username = null,
    int? ReplyToMessageId = null,
    bool HasMedia = false);

/// <summary>A file sent to the bot.</summary>
public sealed record IncomingDocument(string FileId, string? FileName, long? Size);

/// <summary>A press of an inline button.</summary>
public sealed record IncomingCallback(string CallbackId, long ChatId, long UserId, string Data, int MessageId = 0);

/// <summary>
/// Handles one incoming message: commands, input checks, per-user rate limit and «one question at a time»,
/// a global concurrency limit, and the answer itself. The dialog is stateless: every question is answered on its own.
/// </summary>
public sealed partial class MessageProcessor : IDisposable
{
    public const string StartText = """
        Здравствуйте! Я помогаю абитуриентам разобраться в образовательной программе «Менеджмент организации» ГУУ.
        Отвечаю только по официальным материалам программы (буклет и презентация). Ссылки на документы, слайды и страницы не показываю.

        Примеры вопросов:
        • Сколько бюджетных мест?
        • Какой срок обучения?
        • Где студенты проходят практику?
        • Кем можно работать после окончания?

        Пользуйтесь кнопками меню внизу или просто напишите вопрос.
        """;

    public const string HelpText = """
        Просто напишите вопрос о программе «Менеджмент организации» — например, о сроках и формах обучения, бюджетных местах, практике, карьере выпускников, контактах приёмной комиссии.
        Можно задать несколько вопросов в одном сообщении — я отвечу на каждую часть.
        Если в документах нет ответа, я так и скажу, а не буду придумывать.

        Кнопки меню:
        ❓ Задать вопрос — как спрашивать
        📋 Частые вопросы — популярные вопросы одним нажатием
        🎓 О программе — краткий рассказ о программе по документам
        ✉️ Обратная связь — написать администраторам (без обращения к ИИ)

        Команды: /start — приветствие, /faq — частые вопросы, /about — о программе, /reset — начать заново, /myid — ваш Telegram ID.
        """;

    public const string ResetText = "Готово, начинаем заново. Каждый вопрос я рассматриваю отдельно — история диалога не сохраняется.";

    public const string NonTextText = "Я понимаю только текстовые вопросы. Напишите, пожалуйста, вопрос текстом.";

    public const string UnknownCommandText = "Такой команды нет. Доступны /start, /help, /faq, /about и /reset — или просто напишите вопрос.";

    public const string BusyText = "Я ещё отвечаю на ваш предыдущий вопрос — пожалуйста, подождите.";

    public const string RateLimitedText = "Слишком много вопросов подряд. Пожалуйста, подождите минуту и спросите снова.";

    public const string AskText = Menus.AskText;

    public const string FaqText = "📋 Частые вопросы — нажмите, чтобы получить ответ:";

    public const string ErrorText = "Не получилось обработать вопрос из-за внутренней ошибки. Попробуйте ещё раз чуть позже.";

    private readonly IAnswerService _answers;
    private readonly ITelegramSender _sender;
    private readonly AdminPanel _admin;
    private readonly IFeedbackStore _feedback;
    private readonly FeedbackOptions _feedbackOptions;
    private readonly TimeProvider _time;
    private readonly IReadOnlyList<string> _faq;
    private readonly ILogger<MessageProcessor> _logger;
    private readonly string? _botToken;
    private readonly ConcurrentDictionary<long, byte> _activeUsers = new();

    /// <summary>The last menu/screen message per chat: replaced (old one deleted) when the next menu is shown. In memory: after a restart the old screens simply stay.</summary>
    private readonly ConcurrentDictionary<long, int> _menus = new();

    /// <summary>The last message in the chat that carried the persistent reply keyboard. Never deleted unless a new message re-attaches the keyboard.</summary>
    private readonly ConcurrentDictionary<long, int> _keyboards = new();
    private readonly PartitionedRateLimiter<long> _userLimiter;
    private readonly SemaphoreSlim _concurrency;

    public MessageProcessor(
        IAnswerService answers,
        ITelegramSender sender,
        AdminPanel admin,
        IFeedbackStore feedback,
        IOptions<TelegramOptions> options,
        IOptions<FeedbackOptions> feedbackOptions,
        TimeProvider timeProvider,
        ILogger<MessageProcessor> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(feedbackOptions);
        _answers = answers;
        _sender = sender;
        _admin = admin;
        _feedback = feedback;
        _feedbackOptions = feedbackOptions.Value;
        _time = timeProvider;
        _faq = options.Value.Faq;
        _botToken = options.Value.BotToken;
        _logger = logger;
        var perMinute = options.Value.UserRequestsPerMinute;
        _userLimiter = PartitionedRateLimiter.Create<long, long>(userId => RateLimitPartition.GetSlidingWindowLimiter(
            userId,
            _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = perMinute,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6,
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
        _concurrency = new SemaphoreSlim(options.Value.MaxConcurrentRequests);
    }

    public Task ProcessAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        return GuardAsync(message.ChatId, message.UserId, null, ct => HandleIncomingAsync(message, ct), cancellationToken);
    }

    public Task HandleCallbackAsync(IncomingCallback callback, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return GuardAsync(callback.ChatId, callback.UserId, callback.CallbackId, ct => HandleCallbackCoreAsync(callback, ct), cancellationToken);
    }

    /// <summary>
    /// Unexpected failures (database, sender) must not disappear: the user sees an error, and the polling loop
    /// does not keep a faulted task. Shutdown cancellation is left to the host.
    /// </summary>
    private async Task GuardAsync(
        long chatId, long userId, string? callbackId, Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        try
        {
            await action(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailed(_logger, ex.GetType().Name, Mask(ex.Message));
            if (callbackId is not null)
            {
                await _sender.AnswerCallbackAsync(callbackId, null, CancellationToken.None).ConfigureAwait(false);
            }

            try
            {
                await SendWithKeyboardAsync(chatId, userId, ErrorText, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception nested) when (nested is not OperationCanceledException)
            {
                LogFailed(_logger, nested.GetType().Name, Mask(nested.Message));
            }
        }
    }

    private async Task HandleIncomingAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        var isAdmin = _admin.IsAdmin(message.UserId);
        if (isAdmin && await TryHandleNativeAdminReplyAsync(message, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (await TryHandleSessionAsync(message, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (message.Document is { } document)
        {
            await HandleDocumentAsync(message.ChatId, message.UserId, isAdmin, document, cancellationToken).ConfigureAwait(false);
            return;
        }

        var text = message.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            await SendWithKeyboardAsync(message.ChatId, message.UserId, NonTextText, cancellationToken).ConfigureAwait(false);
            return;
        }

        switch (text)
        {
            case Menus.AskButton:
                await ShowMenuAsync(message, AskText, null, cancellationToken).ConfigureAwait(false);
                return;
            case Menus.FaqButton:
                await ShowMenuAsync(message, FaqText, Menus.Faq(_faq), cancellationToken).ConfigureAwait(false);
                return;
            case Menus.HelpButton:
                await ShowMenuAsync(message, HelpText, Menus.MainKeyboard(isAdmin), cancellationToken).ConfigureAwait(false);
                return;
            case Menus.AboutButton:
                await AnswerQuestionAsync(message.ChatId, message.UserId, Menus.AboutQuestion, cancellationToken).ConfigureAwait(false);
                return;
            case Menus.FeedbackButton:
                await BeginFeedbackAsync(message, cancellationToken).ConfigureAwait(false);
                return;
            case Menus.AdminButton:
                await SendAdminMenuAsync(message, isAdmin, cancellationToken).ConfigureAwait(false);
                return;
        }

        if (text.StartsWith('/'))
        {
            await HandleCommandAsync(message, isAdmin, text, cancellationToken).ConfigureAwait(false);
            return;
        }

        await AnswerQuestionAsync(message.ChatId, message.UserId, text, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleCallbackCoreAsync(IncomingCallback callback, CancellationToken cancellationToken)
    {
        var isAdmin = _admin.IsAdmin(callback.UserId);
        if (callback.Data.StartsWith("adm:", StringComparison.Ordinal) && !isAdmin)
        {
            await _sender.AnswerCallbackAsync(callback.CallbackId, AdminPanel.AccessDenied, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Always answer the callback first so that the button stops spinning.
        await _sender.AnswerCallbackAsync(callback.CallbackId, null, cancellationToken).ConfigureAwait(false);

        if (callback.Data.StartsWith("fb:", StringComparison.Ordinal))
        {
            await HandleFeedbackCallbackAsync(callback, isAdmin, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (callback.Data is AdminPanel.HomeCallback or "nav:ask" or "nav:faq" or "nav:help" or "nav:about" ||
            callback.Data.StartsWith("faq:", StringComparison.Ordinal) ||
            callback.Data.StartsWith("adm:", StringComparison.Ordinal))
        {
            await _feedback.ClearSessionAsync(callback.UserId, cancellationToken).ConfigureAwait(false);
        }

        if (callback.Data == "nav:feedback")
        {
            await BeginFeedbackFromCallbackAsync(callback, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (callback.Data.StartsWith("faq:", StringComparison.Ordinal) &&
            int.TryParse(callback.Data.AsSpan(4), System.Globalization.CultureInfo.InvariantCulture, out var index) &&
            index >= 0 && index < _faq.Count)
        {
            // The FAQ list turns into the question itself (stays in the history), the answer follows as a normal message.
            _menus.TryRemove(callback.ChatId, out _);
            var question = "❓ " + AdminPanel.H(_faq[index]);
            if (callback.MessageId <= 0 || !await _sender.EditHtmlAsync(callback.ChatId, callback.MessageId, question, null, cancellationToken).ConfigureAwait(false))
            {
                await SendWithKeyboardAsync(callback.ChatId, callback.UserId, question, cancellationToken, html: true).ConfigureAwait(false);
            }

            await AnswerQuestionAsync(callback.ChatId, callback.UserId, _faq[index], cancellationToken).ConfigureAwait(false);
            return;
        }

        switch (callback.Data)
        {
            case AdminPanel.HomeCallback:
                await ShowInlineAsync(callback, Menus.HomeText, Menus.Home(isAdmin), cancellationToken).ConfigureAwait(false);
                return;
            case "nav:ask":
                await ShowInlineAsync(callback, AskText, Menus.HomeOnly(), cancellationToken).ConfigureAwait(false);
                return;
            case "nav:faq":
                await ShowInlineAsync(callback, FaqText, Menus.Faq(_faq), cancellationToken).ConfigureAwait(false);
                return;
            case "nav:help":
                await ShowInlineAsync(callback, HelpText, Menus.HomeOnly(), cancellationToken).ConfigureAwait(false);
                return;
            case "nav:about":
                await RemoveMenuAsync(callback, cancellationToken).ConfigureAwait(false);
                await AnswerQuestionAsync(callback.ChatId, callback.UserId, Menus.AboutQuestion, cancellationToken).ConfigureAwait(false);
                return;
        }

        if (callback.Data.StartsWith("adm:", StringComparison.Ordinal))
        {
            try
            {
                if (callback.Data == "adm:reindex")
                {
                    await ShowInlineAsync(callback, "🔄 <b>Переиндексация…</b>\n\nПодождите немного.", null, cancellationToken).ConfigureAwait(false);
                }

                var reply = await _admin.HandleAsync(callback.Data, callback.UserId, cancellationToken).ConfigureAwait(false);
                await ShowInlineAsync(callback, reply.Text, reply.Markup, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogFailed(_logger, ex.GetType().Name, Mask(ex.Message));
                await ShowInlineAsync(callback, "⚠️ " + AdminPanel.H(ErrorText), Menus.HomeOnly(), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private ReplyKeyboardMarkup Keyboard(long userId) => Menus.MainKeyboard(_admin.IsAdmin(userId));

    /// <summary>
    /// Shows a screen after a reply-keyboard button or a command: the user's own message and the previous menu message
    /// of the chat are deleted (Telegram refuses after 48 hours — then they simply stay), then the new screen is sent.
    /// A message that last set the reply keyboard is kept unless this screen re-attaches that keyboard
    /// (a message can carry either a reply keyboard or inline buttons, not both).
    /// </summary>
    private async Task ShowMenuAsync(IncomingMessage message, string html, ReplyMarkup? markup, CancellationToken cancellationToken)
    {
        markup ??= Keyboard(message.UserId);
        if (message.MessageId > 0)
        {
            await _sender.DeleteMessageAsync(message.ChatId, message.MessageId, cancellationToken).ConfigureAwait(false);
        }

        if (_menus.TryRemove(message.ChatId, out var previous))
        {
            await DeleteMenuAsync(message.ChatId, previous, replacementHasReplyKeyboard: markup is ReplyKeyboardMarkup, cancellationToken).ConfigureAwait(false);
        }

        if (await _sender.SendHtmlAsync(message.ChatId, html, markup, cancellationToken).ConfigureAwait(false) is { } id)
        {
            _menus[message.ChatId] = id;
            RememberKeyboard(message.ChatId, id, markup);
        }
    }

    /// <summary>Sends a plain (or HTML) message with the persistent reply keyboard and remembers it as the keyboard holder.</summary>
    private async Task SendWithKeyboardAsync(long chatId, long userId, string text, CancellationToken cancellationToken, bool html = false)
    {
        var keyboard = Keyboard(userId);
        var id = html
            ? await _sender.SendHtmlAsync(chatId, text, keyboard, cancellationToken).ConfigureAwait(false)
            : await _sender.SendTextAsync(chatId, text, cancellationToken, keyboard).ConfigureAwait(false);
        RememberKeyboard(chatId, id, keyboard);
    }

    private void RememberKeyboard(long chatId, int? messageId, ReplyMarkup? markup)
    {
        if (messageId is { } id && markup is ReplyKeyboardMarkup)
        {
            _keyboards[chatId] = id;
        }
    }

    /// <summary>Deletes a previous bot menu, but not the message that holds the reply keyboard unless a replacement re-attaches it.</summary>
    private async Task DeleteMenuAsync(long chatId, int messageId, bool replacementHasReplyKeyboard, CancellationToken cancellationToken)
    {
        if (!replacementHasReplyKeyboard && _keyboards.TryGetValue(chatId, out var keyboard) && keyboard == messageId)
        {
            return;
        }

        await _sender.DeleteMessageAsync(chatId, messageId, cancellationToken).ConfigureAwait(false);
        if (_keyboards.TryGetValue(chatId, out var held) && held == messageId)
        {
            _keyboards.TryRemove(chatId, out _);
        }
    }

    /// <summary>Replaces the screen under the pressed inline button in place; when Telegram cannot edit it, deletes it and sends a new one.</summary>
    private async Task ShowInlineAsync(IncomingCallback callback, string html, InlineKeyboardMarkup? markup, CancellationToken cancellationToken)
    {
        if (callback.MessageId > 0)
        {
            if (await _sender.EditHtmlAsync(callback.ChatId, callback.MessageId, html, markup, cancellationToken).ConfigureAwait(false))
            {
                _menus[callback.ChatId] = callback.MessageId;
                return;
            }

            await DeleteMenuAsync(callback.ChatId, callback.MessageId, replacementHasReplyKeyboard: false, cancellationToken).ConfigureAwait(false);
        }

        if (await _sender.SendHtmlAsync(callback.ChatId, html, markup, cancellationToken).ConfigureAwait(false) is { } id)
        {
            _menus[callback.ChatId] = id;
        }
    }

    private async Task RemoveMenuAsync(IncomingCallback callback, CancellationToken cancellationToken)
    {
        _menus.TryRemove(callback.ChatId, out _);
        if (callback.MessageId > 0)
        {
            await DeleteMenuAsync(callback.ChatId, callback.MessageId, replacementHasReplyKeyboard: false, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleCommandAsync(IncomingMessage message, bool isAdmin, string text, CancellationToken cancellationToken)
    {
        switch (CommandName(text))
        {
            case "/admin":
                await SendAdminMenuAsync(message, isAdmin, cancellationToken).ConfigureAwait(false);
                return;
            case "/faq":
                await ShowMenuAsync(message, FaqText, Menus.Faq(_faq), cancellationToken).ConfigureAwait(false);
                return;
            case "/about":
                await AnswerQuestionAsync(message.ChatId, message.UserId, Menus.AboutQuestion, cancellationToken).ConfigureAwait(false);
                return;
            case "/myid":
                await ShowMenuAsync(message, $"🆔 Ваш Telegram ID: <code>{message.UserId}</code>", null, cancellationToken).ConfigureAwait(false);
                return;
            default:
                var reply = CommandReply(text);
                var keyboard = reply == UnknownCommandText ? null : Menus.MainKeyboard(isAdmin);
                await ShowMenuAsync(message, reply, keyboard, cancellationToken).ConfigureAwait(false);
                return;
        }
    }

    private async Task SendAdminMenuAsync(IncomingMessage message, bool isAdmin, CancellationToken cancellationToken)
    {
        if (!isAdmin)
        {
            await SendWithKeyboardAsync(message.ChatId, message.UserId, AdminPanel.AccessDenied, cancellationToken).ConfigureAwait(false);
            return;
        }

        var menu = await _admin.MenuAsync(message.UserId, cancellationToken).ConfigureAwait(false);
        await ShowMenuAsync(message, menu.Text, menu.Markup, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleDocumentAsync(long chatId, long userId, bool isAdmin, IncomingDocument document, CancellationToken cancellationToken)
    {
        if (!isAdmin)
        {
            await SendWithKeyboardAsync(chatId, userId, NonTextText, cancellationToken).ConfigureAwait(false);
            return;
        }

        // One progress message per file, edited in place: received -> indexing -> result.
        var title = AdminPanel.H(document.FileName);
        var progressId = await _sender.SendHtmlAsync(chatId, $"📥 Получен «{title}» — загружаю…", null, cancellationToken).ConfigureAwait(false);
        string text;
        InlineKeyboardMarkup? markup = null;
        try
        {
            text = await _admin.UploadAsync(document.FileName, document.Size,
                async stream =>
                {
                    await _sender.DownloadFileAsync(document.FileId, stream, cancellationToken).ConfigureAwait(false);
                    if (progressId is { } id)
                    {
                        await _sender.EditHtmlAsync(chatId, id, $"⚙️ «{title}» — проверяю и индексирую…", null, cancellationToken).ConfigureAwait(false);
                    }
                }, cancellationToken).ConfigureAwait(false);
            if (text.StartsWith('✅'))
            {
                markup = new InlineKeyboardMarkup([[
                    InlineKeyboardButton.WithCallbackData("📚 Документы", "adm:docs"),
                    InlineKeyboardButton.WithCallbackData("⚙️ Админка", "adm:menu"),
                ]]);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailed(_logger, ex.GetType().Name, Mask(ex.Message));
            text = "⛔ Не удалось загрузить файл: " + AdminPanel.H(ex.Message);
        }

        if (progressId is not { } messageId ||
            !await _sender.EditHtmlAsync(chatId, messageId, text, markup, CancellationToken.None).ConfigureAwait(false))
        {
            if (markup is null)
            {
                await SendWithKeyboardAsync(chatId, userId, text, CancellationToken.None, html: true).ConfigureAwait(false);
            }
            else
            {
                await _sender.SendHtmlAsync(chatId, text, markup, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task AnswerQuestionAsync(long chatId, long userId, string text, CancellationToken cancellationToken)
    {
        var message = new IncomingMessage(chatId, userId, text);
        using var lease = _userLimiter.AttemptAcquire(message.UserId);
        if (!lease.IsAcquired)
        {
            await SendWithKeyboardAsync(message.ChatId, message.UserId, RateLimitedText, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!_activeUsers.TryAdd(message.UserId, 0))
        {
            await SendWithKeyboardAsync(message.ChatId, message.UserId, BusyText, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await _sender.SendTypingAsync(message.ChatId, cancellationToken).ConfigureAwait(false);
            await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            AnswerResult answer;
            try
            {
                answer = await _answers.AnswerAsync(text, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _concurrency.Release();
            }

            LogAnswered(_logger, message.UserId, answer.Kind, answer.FromCache);
            var reply = answer.Kind == AnswerKind.KnowledgeBaseEmpty && _admin.IsAdmin(message.UserId)
                ? answer.Text + "\n\n" + AdminPanel.EmptyKnowledgeBaseHint
                : answer.Text;
            await SendWithKeyboardAsync(message.ChatId, message.UserId, reply, cancellationToken).ConfigureAwait(false);
            if (answer.Trace is { } trace && await _admin.IsServiceInfoEnabledAsync(message.UserId, cancellationToken).ConfigureAwait(false))
            {
                await SendWithKeyboardAsync(message.ChatId, message.UserId, ServiceInfoHtml(trace, answer.Kind), cancellationToken, html: true).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailed(_logger, ex.GetType().Name, Mask(ex.Message));
            await SendWithKeyboardAsync(message.ChatId, message.UserId, ErrorText, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _activeUsers.TryRemove(message.UserId, out _);
        }
    }

    /// <summary>
    /// Admin-only service footer. Telegram collapses an expandable blockquote to the first three lines,
    /// so the tokens line (the reason this footer exists) is placed above the quote and is always visible.
    /// </summary>
    internal static string ServiceInfoHtml(AnswerTrace trace, AnswerKind kind)
    {
        var lines = AnswerTraceFormatter.Lines(trace, kind);
        return "🛠 <b>Служебная информация</b>\n" + AdminPanel.H(lines[0]) +
               "\n<blockquote expandable>" + string.Join("\n", lines.Skip(1).Select(AdminPanel.H)) + "</blockquote>";
    }

    private string Mask(string? message) => SecretMasker.Apply(message, _botToken);

    private static string CommandName(string text)
    {
        var command = text.Split([' ', '\n'], 2)[0];
        var at = command.IndexOf('@', StringComparison.Ordinal);
        return (at > 0 ? command[..at] : command).ToLowerInvariant();
    }

    internal static string CommandReply(string text)
    {
        return CommandName(text) switch
        {
            "/start" => StartText,
            "/help" => HelpText,
            "/reset" => ResetText,
            _ => UnknownCommandText,
        };
    }

    public void Dispose()
    {
        _userLimiter.Dispose();
        _concurrency.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Answered user {UserId}: {Kind}, cache {FromCache}")]
    private static partial void LogAnswered(ILogger logger, long userId, AnswerKind kind, bool fromCache);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to answer: {ExceptionType}: {Message}")]
    private static partial void LogFailed(ILogger logger, string exceptionType, string message);
}
