using System.Collections.Concurrent;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Answering;
using TgAiBot.Host.Configuration;

namespace TgAiBot.Host.Telegram;

/// <summary>An incoming Telegram message reduced to what the bot needs.</summary>
public sealed record IncomingMessage(long ChatId, long UserId, string? Text, IncomingDocument? Document = null);

/// <summary>A file sent to the bot.</summary>
public sealed record IncomingDocument(string FileId, string? FileName, long? Size);

/// <summary>A press of an inline button.</summary>
public sealed record IncomingCallback(string CallbackId, long ChatId, long UserId, string Data);

/// <summary>
/// Handles one incoming message: commands, input checks, per-user rate limit and «one question at a time»,
/// a global concurrency limit, and the answer itself. The dialog is stateless: every question is answered on its own.
/// </summary>
public sealed partial class MessageProcessor : IDisposable
{
    public const string StartText = """
        Здравствуйте! Я помогаю абитуриентам разобраться в образовательной программе «Менеджмент организации» ГУУ.
        Отвечаю только по официальным материалам программы (буклет и презентация) и всегда указываю источник — слайд или страницу.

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

        Команды: /start — приветствие, /faq — частые вопросы, /about — о программе, /reset — начать заново, /myid — ваш Telegram ID.
        """;

    public const string ResetText = "Готово, начинаем заново. Каждый вопрос я рассматриваю отдельно — история диалога не сохраняется.";

    public const string NonTextText = "Я понимаю только текстовые вопросы. Напишите, пожалуйста, вопрос текстом.";

    public const string UnknownCommandText = "Такой команды нет. Доступны /start, /help и /reset — или просто напишите вопрос.";

    public const string BusyText = "Я ещё отвечаю на ваш предыдущий вопрос — пожалуйста, подождите.";

    public const string RateLimitedText = "Слишком много вопросов подряд. Пожалуйста, подождите минуту и спросите снова.";

    public const string AskText = "Напишите вопрос обычным сообщением — например: «Какие вступительные экзамены?» или «Сколько стоит обучение?». Отвечу по документам программы и укажу источник.";

    public const string FaqText = "📋 Частые вопросы — нажмите, чтобы получить ответ:";

    public const string ErrorText = "Не получилось обработать вопрос из-за внутренней ошибки. Попробуйте ещё раз чуть позже.";

    private readonly IAnswerService _answers;
    private readonly ITelegramSender _sender;
    private readonly AdminPanel _admin;
    private readonly IReadOnlyList<string> _faq;
    private readonly ILogger<MessageProcessor> _logger;
    private readonly ConcurrentDictionary<long, byte> _activeUsers = new();
    private readonly PartitionedRateLimiter<long> _userLimiter;
    private readonly SemaphoreSlim _concurrency;

    public MessageProcessor(
        IAnswerService answers, ITelegramSender sender, AdminPanel admin, IOptions<TelegramOptions> options, ILogger<MessageProcessor> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _answers = answers;
        _sender = sender;
        _admin = admin;
        _faq = options.Value.Faq;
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

    public async Task ProcessAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var isAdmin = _admin.IsAdmin(message.UserId);
        if (message.Document is { } document)
        {
            await HandleDocumentAsync(message.ChatId, isAdmin, document, cancellationToken).ConfigureAwait(false);
            return;
        }

        var text = message.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            await _sender.SendTextAsync(message.ChatId, NonTextText, cancellationToken).ConfigureAwait(false);
            return;
        }

        switch (text)
        {
            case Menus.AskButton:
                await _sender.SendTextAsync(message.ChatId, AskText, cancellationToken).ConfigureAwait(false);
                return;
            case Menus.FaqButton:
                await _sender.SendTextAsync(message.ChatId, FaqText, cancellationToken, Menus.Faq(_faq)).ConfigureAwait(false);
                return;
            case Menus.HelpButton:
                await _sender.SendTextAsync(message.ChatId, HelpText, cancellationToken, Menus.MainKeyboard(isAdmin)).ConfigureAwait(false);
                return;
            case Menus.AboutButton:
                await AnswerQuestionAsync(message.ChatId, message.UserId, Menus.AboutQuestion, cancellationToken).ConfigureAwait(false);
                return;
            case Menus.AdminButton:
                await SendAdminMenuAsync(message.ChatId, isAdmin, cancellationToken).ConfigureAwait(false);
                return;
        }

        if (text.StartsWith('/'))
        {
            await HandleCommandAsync(message, isAdmin, text, cancellationToken).ConfigureAwait(false);
            return;
        }

        await AnswerQuestionAsync(message.ChatId, message.UserId, text, cancellationToken).ConfigureAwait(false);
    }

    public async Task HandleCallbackAsync(IncomingCallback callback, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (callback.Data.StartsWith("faq:", StringComparison.Ordinal) &&
            int.TryParse(callback.Data.AsSpan(4), System.Globalization.CultureInfo.InvariantCulture, out var index) &&
            index >= 0 && index < _faq.Count)
        {
            await _sender.AnswerCallbackAsync(callback.CallbackId, null, cancellationToken).ConfigureAwait(false);
            await _sender.SendTextAsync(callback.ChatId, "❓ " + _faq[index], cancellationToken).ConfigureAwait(false);
            await AnswerQuestionAsync(callback.ChatId, callback.UserId, _faq[index], cancellationToken).ConfigureAwait(false);
            return;
        }

        if (callback.Data.StartsWith("adm:", StringComparison.Ordinal))
        {
            if (!_admin.IsAdmin(callback.UserId))
            {
                await _sender.AnswerCallbackAsync(callback.CallbackId, AdminPanel.AccessDenied, cancellationToken).ConfigureAwait(false);
                return;
            }

            await _sender.AnswerCallbackAsync(callback.CallbackId, null, cancellationToken).ConfigureAwait(false);
            try
            {
                var reply = await _admin.HandleAsync(callback.Data, cancellationToken).ConfigureAwait(false);
                await _sender.SendTextAsync(callback.ChatId, reply.Text, cancellationToken, reply.Markup).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogFailed(_logger, ex.GetType().Name, ex.Message);
                await _sender.SendTextAsync(callback.ChatId, ErrorText, CancellationToken.None).ConfigureAwait(false);
            }

            return;
        }

        await _sender.AnswerCallbackAsync(callback.CallbackId, null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleCommandAsync(IncomingMessage message, bool isAdmin, string text, CancellationToken cancellationToken)
    {
        switch (CommandName(text))
        {
            case "/admin":
                await SendAdminMenuAsync(message.ChatId, isAdmin, cancellationToken).ConfigureAwait(false);
                return;
            case "/faq":
                await _sender.SendTextAsync(message.ChatId, FaqText, cancellationToken, Menus.Faq(_faq)).ConfigureAwait(false);
                return;
            case "/about":
                await AnswerQuestionAsync(message.ChatId, message.UserId, Menus.AboutQuestion, cancellationToken).ConfigureAwait(false);
                return;
            case "/myid":
                await _sender.SendTextAsync(message.ChatId, $"Ваш Telegram ID: {message.UserId}", cancellationToken).ConfigureAwait(false);
                return;
            default:
                var reply = CommandReply(text);
                var keyboard = reply == UnknownCommandText ? null : Menus.MainKeyboard(isAdmin);
                await _sender.SendTextAsync(message.ChatId, reply, cancellationToken, keyboard).ConfigureAwait(false);
                return;
        }
    }

    private async Task SendAdminMenuAsync(long chatId, bool isAdmin, CancellationToken cancellationToken)
    {
        if (!isAdmin)
        {
            await _sender.SendTextAsync(chatId, AdminPanel.AccessDenied, cancellationToken).ConfigureAwait(false);
            return;
        }

        var menu = _admin.Menu();
        await _sender.SendTextAsync(chatId, menu.Text, cancellationToken, menu.Markup).ConfigureAwait(false);
    }

    private async Task HandleDocumentAsync(long chatId, bool isAdmin, IncomingDocument document, CancellationToken cancellationToken)
    {
        if (!isAdmin)
        {
            await _sender.SendTextAsync(chatId, NonTextText, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _sender.SendTextAsync(chatId, $"⏳ Обрабатываю «{document.FileName}»…", cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await _admin.UploadAsync(document.FileName, document.Size,
                stream => _sender.DownloadFileAsync(document.FileId, stream, cancellationToken), cancellationToken).ConfigureAwait(false);
            await _sender.SendTextAsync(chatId, result, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailed(_logger, ex.GetType().Name, ex.Message);
            await _sender.SendTextAsync(chatId, "⛔ Не удалось загрузить файл: " + ex.Message, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task AnswerQuestionAsync(long chatId, long userId, string text, CancellationToken cancellationToken)
    {
        var message = new IncomingMessage(chatId, userId, text);
        using var lease = _userLimiter.AttemptAcquire(message.UserId);
        if (!lease.IsAcquired)
        {
            await _sender.SendTextAsync(message.ChatId, RateLimitedText, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!_activeUsers.TryAdd(message.UserId, 0))
        {
            await _sender.SendTextAsync(message.ChatId, BusyText, cancellationToken).ConfigureAwait(false);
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
            await _sender.SendTextAsync(message.ChatId, reply, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailed(_logger, ex.GetType().Name, ex.Message);
            await _sender.SendTextAsync(message.ChatId, ErrorText, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _activeUsers.TryRemove(message.UserId, out _);
        }
    }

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
