using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using TgAiBot.Host.Configuration;
using TgAiBot.Host.Infrastructure;

namespace TgAiBot.Host.Telegram;

/// <summary>
/// Long polling: checks the token (getMe), removes a webhook, registers the command menu and dispatches messages
/// to <see cref="MessageProcessor"/> concurrently. An invalid token stops the application with a clear log message.
/// </summary>
public sealed partial class TelegramPollingService(
    IServiceProvider services,
    IOptions<TelegramOptions> options,
    IHostApplicationLifetime lifetime,
    ILogger<TelegramPollingService> logger) : BackgroundService
{
    private static readonly TimeSpan ErrorDelay = TimeSpan.FromSeconds(5);
    private readonly HashSet<Task> _running = [];
    private readonly Lock _runningLock = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.IsConfigured)
        {
            LogNoToken(logger);
            lifetime.StopApplication();
            return;
        }

        var bot = services.GetRequiredService<ITelegramBotClient>();
        var processor = services.GetRequiredService<MessageProcessor>();
        try
        {
            var me = await bot.GetMe(stoppingToken).ConfigureAwait(false);
            LogStarted(logger, me.Username ?? me.FirstName);
            await bot.DeleteWebhook(settings.DropPendingUpdates, stoppingToken).ConfigureAwait(false);
            BotCommand[] commands =
            [
                new BotCommand { Command = "start", Description = "Приветствие и меню" },
                new BotCommand { Command = "faq", Description = "Частые вопросы" },
                new BotCommand { Command = "about", Description = "О программе" },
                new BotCommand { Command = "help", Description = "Как пользоваться ботом" },
                new BotCommand { Command = "reset", Description = "Начать заново" },
                new BotCommand { Command = "myid", Description = "Мой Telegram ID" },
            ];
            await bot.SetMyCommands(commands, cancellationToken: stoppingToken).ConfigureAwait(false);
            foreach (var admin in settings.AdminIdSet)
            {
                try
                {
                    await bot.SetMyCommands(
                        [.. commands, new BotCommand { Command = "admin", Description = "Админ-панель" }],
                        BotCommandScope.Chat(admin), cancellationToken: stoppingToken).ConfigureAwait(false);
                }
                catch (ApiRequestException ex)
                {
                    // The admin has not started a chat with the bot yet; the /admin command still works.
                    LogPollingError(logger, ex.GetType().Name, SecretMasker.Apply(ex.Message, settings.BotToken));
                }
            }
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 401)
        {
            LogInvalidToken(logger);
            lifetime.StopApplication();
            return;
        }

        int? offset = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var updates = await bot.GetUpdates(offset, 100, settings.LongPollingTimeoutSeconds, [UpdateType.Message, UpdateType.CallbackQuery], stoppingToken)
                    .ConfigureAwait(false);
                foreach (var update in updates)
                {
                    offset = update.Id + 1;
                    if (update.Message is { } message)
                    {
                        var document = message.Document is { } d ? new IncomingDocument(d.FileId, d.FileName, d.FileSize) : null;
                        var from = message.From;
                        var hasMedia = message.Photo is { Length: > 0 }
                            || document is not null
                            || message.Video is not null
                            || message.Animation is not null
                            || message.Audio is not null
                            || message.Voice is not null
                            || message.VideoNote is not null
                            || message.Sticker is not null;
                        Track(processor.ProcessAsync(
                            new IncomingMessage(
                                message.Chat.Id,
                                from?.Id ?? message.Chat.Id,
                                message.Text ?? message.Caption,
                                document,
                                message.Id,
                                from?.FirstName,
                                from?.LastName,
                                from?.Username,
                                message.ReplyToMessage?.Id,
                                hasMedia), stoppingToken));
                    }
                    else if (update.CallbackQuery is { Data: { } data, Message: { } source } callback)
                    {
                        Track(processor.HandleCallbackAsync(
                            new IncomingCallback(callback.Id, source.Chat.Id, callback.From.Id, data, source.Id), stoppingToken));
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is ApiRequestException or RequestException or HttpRequestException)
            {
                LogPollingError(logger, ex.GetType().Name, SecretMasker.Apply(ex.Message, settings.BotToken));
                await Task.Delay(ErrorDelay, stoppingToken).ConfigureAwait(false);
            }
        }

        Task[] pending;
        lock (_runningLock)
        {
            pending = [.. _running];
        }

        await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
    }

    private void Track(Task task)
    {
        lock (_runningLock)
        {
            _running.Add(task);
        }

        task.ContinueWith(
            t =>
            {
                if (t.IsFaulted)
                {
                    var error = t.Exception?.GetBaseException();
                    LogPollingError(logger, error?.GetType().Name ?? "Exception", SecretMasker.Apply(error?.Message, options.Value.BotToken));
                }

                lock (_runningLock)
                {
                    _running.Remove(t);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "Telegram bot token is not set. Set the TELEGRAM_BOT_TOKEN environment variable (or Telegram:BotToken in User Secrets).")]
    private static partial void LogNoToken(ILogger logger);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Telegram rejected the bot token (401). Check TELEGRAM_BOT_TOKEN.")]
    private static partial void LogInvalidToken(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Telegram bot @{Username} started (long polling)")]
    private static partial void LogStarted(ILogger logger, string username);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Telegram polling error {ExceptionType}: {Message}")]
    private static partial void LogPollingError(ILogger logger, string exceptionType, string message);
}
