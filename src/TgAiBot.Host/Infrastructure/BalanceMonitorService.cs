using System.Globalization;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Billing;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.State;

namespace TgAiBot.Host.Infrastructure;

/// <summary>
/// Periodically checks the Yandex Cloud balance (when billing access is configured) and the estimated monthly spend
/// against the budget (when a budget is set). Each threshold crossing produces one alert; the flags live in SQLite,
/// so restarts do not repeat alerts.
/// </summary>
public sealed partial class BalanceMonitorService(
    IBillingClient billing,
    IBotState state,
    IAdminAlerts alerts,
    IOptions<BillingOptions> options,
    TimeProvider timeProvider,
    ILogger<BalanceMonitorService> logger) : BackgroundService
{
    public const string LastBalanceKey = "billing:last_balance";
    public const string LastCheckedKey = "billing:last_checked";
    public const string LastErrorKey = "billing:last_error";
    private const string LowAlertedKey = "billing:low_alerted";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!billing.IsConfigured && settings.MonthlyBudgetRub <= 0)
        {
            LogDisabled(logger);
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(settings.CheckIntervalMinutes), timeProvider);
        do
        {
            await CheckOnceAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    public async Task CheckOnceAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (billing.IsConfigured)
        {
            await CheckBalanceAsync(settings, cancellationToken).ConfigureAwait(false);
        }

        if (settings.MonthlyBudgetRub > 0)
        {
            await CheckBudgetAsync(settings, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CheckBalanceAsync(BillingOptions settings, CancellationToken cancellationToken)
    {
        BillingBalance balance;
        try
        {
            balance = await billing.GetBalanceAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is BillingException or HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogBalanceFailed(logger, ex.Message);
            await state.SetAsync(LastErrorKey, ex.Message, cancellationToken).ConfigureAwait(false);
            return;
        }

        await state.SetAsync(LastBalanceKey, $"{balance.Balance.ToString("F2", CultureInfo.InvariantCulture)} {balance.Currency}", cancellationToken).ConfigureAwait(false);
        await state.SetAsync(LastCheckedKey, timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        await state.SetAsync(LastErrorKey, null, cancellationToken).ConfigureAwait(false);
        LogBalance(logger, balance.Balance, balance.Currency);

        var alerted = await state.GetAsync(LowAlertedKey, cancellationToken).ConfigureAwait(false) == "1";
        if (balance.Balance < settings.LowBalanceThresholdRub && !alerted)
        {
            await alerts.AlertAsync("billing-low",
                $"⚠️ На Yandex Cloud заканчиваются деньги: баланс {balance.Balance.ToString("N2", CultureInfo.GetCultureInfo("ru-RU"))} {balance.Currency} " +
                $"(порог {settings.LowBalanceThresholdRub.ToString("N0", CultureInfo.GetCultureInfo("ru-RU"))} ₽). Пополните счёт, иначе бот перестанет получать ответы от ИИ.",
                cancellationToken).ConfigureAwait(false);
            await state.SetAsync(LowAlertedKey, "1", cancellationToken).ConfigureAwait(false);
        }
        else if (balance.Balance >= settings.LowBalanceThresholdRub && alerted)
        {
            await state.SetAsync(LowAlertedKey, null, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CheckBudgetAsync(BillingOptions settings, CancellationToken cancellationToken)
    {
        var statistics = await state.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);
        var month = timeProvider.GetLocalNow().ToString("yyyy-MM", CultureInfo.InvariantCulture);
        foreach (var percent in new[] { 100, 80 })
        {
            if (statistics.MonthCostRub < settings.MonthlyBudgetRub * percent / 100.0)
            {
                continue;
            }

            var key = $"budget:{month}:{percent}";
            if (await state.GetAsync(key, cancellationToken).ConfigureAwait(false) is null)
            {
                await alerts.AlertAsync(key,
                    $"⚠️ Расход на ИИ в этом месяце по оценке бота — {statistics.MonthCostRub:F2} ₽, это {percent}% месячного бюджета " +
                    $"({settings.MonthlyBudgetRub:F0} ₽). Проверьте баланс Yandex Cloud.",
                    cancellationToken).ConfigureAwait(false);
                await state.SetAsync(key, "1", cancellationToken).ConfigureAwait(false);
            }

            break;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Balance monitoring disabled: no billing access and no monthly budget configured")]
    private static partial void LogDisabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Balance check failed: {Reason}")]
    private static partial void LogBalanceFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Yandex Cloud balance: {Balance} {Currency}")]
    private static partial void LogBalance(ILogger logger, decimal balance, string currency);
}
