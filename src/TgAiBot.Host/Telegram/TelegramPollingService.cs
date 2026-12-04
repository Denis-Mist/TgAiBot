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
            await bot.SetMyCommands(
                [
                    new BotCommand { Command = "start", Description = "Приветствие и примеры вопросов" },
                    new BotCommand { Command = "help", Description = "Как пользоваться ботом" },
                    new BotCommand { Command = "reset", Description = "Начать заново" },
                ],
                cancellationToken: stoppingToken).ConfigureAwait(false);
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
                var updates = await bot.GetUpdates(offset, 100, settings.LongPollingTimeoutSeconds, [UpdateType.Message], stoppingToken)
                    .ConfigureAwait(false);
                foreach (var update in updates)
                {
                    offset = update.Id + 1;
                    if (update.Message is { } message)
                    {
                        Track(processor.ProcessAsync(
                            new IncomingMessage(message.Chat.Id, message.From?.Id ?? message.Chat.Id, message.Text), stoppingToken));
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
