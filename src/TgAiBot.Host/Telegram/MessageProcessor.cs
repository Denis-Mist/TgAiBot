using System.Collections.Concurrent;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Answering;
using TgAiBot.Host.Configuration;

namespace TgAiBot.Host.Telegram;

/// <summary>An incoming Telegram message reduced to what the bot needs.</summary>
public sealed record IncomingMessage(long ChatId, long UserId, string? Text);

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

        /help — подсказка, /reset — начать заново.
        """;

    public const string HelpText = """
        Просто напишите вопрос о программе «Менеджмент организации» — например, о сроках и формах обучения, бюджетных местах, практике, карьере выпускников, контактах приёмной комиссии.
        Можно задать несколько вопросов в одном сообщении — я отвечу на каждую часть.
        Если в документах нет ответа, я так и скажу, а не буду придумывать.

        /start — приветствие
        /reset — начать заново
        """;

    public const string ResetText = "Готово, начинаем заново. Каждый вопрос я рассматриваю отдельно — история диалога не сохраняется.";

    public const string NonTextText = "Я понимаю только текстовые вопросы. Напишите, пожалуйста, вопрос текстом.";

    public const string UnknownCommandText = "Такой команды нет. Доступны /start, /help и /reset — или просто напишите вопрос.";

    public const string BusyText = "Я ещё отвечаю на ваш предыдущий вопрос — пожалуйста, подождите.";

    public const string RateLimitedText = "Слишком много вопросов подряд. Пожалуйста, подождите минуту и спросите снова.";

    public const string ErrorText = "Не получилось обработать вопрос из-за внутренней ошибки. Попробуйте ещё раз чуть позже.";

    private readonly IAnswerService _answers;
    private readonly ITelegramSender _sender;
    private readonly ILogger<MessageProcessor> _logger;
    private readonly ConcurrentDictionary<long, byte> _activeUsers = new();
    private readonly PartitionedRateLimiter<long> _userLimiter;
    private readonly SemaphoreSlim _concurrency;

    public MessageProcessor(
        IAnswerService answers, ITelegramSender sender, IOptions<TelegramOptions> options, ILogger<MessageProcessor> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _answers = answers;
        _sender = sender;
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
        var text = message.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            await _sender.SendTextAsync(message.ChatId, NonTextText, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (text.StartsWith('/'))
        {
            await _sender.SendTextAsync(message.ChatId, CommandReply(text), cancellationToken).ConfigureAwait(false);
            return;
        }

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
            await _sender.SendTextAsync(message.ChatId, answer.Text, cancellationToken).ConfigureAwait(false);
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

    internal static string CommandReply(string text)
    {
        var command = text.Split([' ', '\n'], 2)[0];
        var at = command.IndexOf('@', StringComparison.Ordinal);
        if (at > 0)
        {
            command = command[..at];
        }

        return command.ToLowerInvariant() switch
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
