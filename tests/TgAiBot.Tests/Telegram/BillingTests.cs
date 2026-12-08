using System.Net;
using Microsoft.Extensions.Time.Testing;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Billing;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.State;
using TgAiBot.Host.Infrastructure;
using TgAiBot.Tests.Infrastructure;

namespace TgAiBot.Tests.Telegram;

public class BillingTests
{
    private sealed class RecordingAlerts : IAdminAlerts
    {
        public List<string> Messages { get; } = [];

        public Task AlertAsync(string key, string message, CancellationToken cancellationToken)
        {
            Messages.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class SettableBilling : IBillingClient
    {
        public decimal Balance { get; set; }

        public bool IsConfigured => true;

        public Task<BillingBalance> GetBalanceAsync(CancellationToken cancellationToken) => Task.FromResult(new BillingBalance(Balance, "RUB", true));
    }

    [Fact]
    public void Monthly_spend_follows_moscow_time_not_the_machine_clock()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 31, 22, 0, 0, TimeSpan.Zero));
        using var store = new BotStateStore(Options.Create(TestEnvironment.KnowledgeBaseOptions()), clock);
        Assert.Equal("cost_rub:2027-01", store.MonthKey());
    }

    [Fact]
    public async Task Low_balance_is_reported_once_per_threshold_crossing()
    {
        var billing = new SettableBilling { Balance = 100 };
        var alerts = new RecordingAlerts();
        var state = new BotStateStore(Options.Create(TestEnvironment.KnowledgeBaseOptions()), TimeProvider.System);
        var monitor = new BalanceMonitorService(billing, state, alerts, Options.Create(new BillingOptions { LowBalanceThresholdRub = 500 }),
            TimeProvider.System, NullLogger<BalanceMonitorService>.Instance);

        await monitor.CheckOnceAsync(TestContext.Current.CancellationToken);
        await monitor.CheckOnceAsync(TestContext.Current.CancellationToken);
        billing.Balance = 1000;
        await monitor.CheckOnceAsync(TestContext.Current.CancellationToken);
        billing.Balance = 200;
        await monitor.CheckOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, alerts.Messages.Count);
        Assert.Contains("заканчиваются деньги", alerts.Messages[0], StringComparison.Ordinal);
        Assert.Equal("200.00 RUB", await state.GetAsync(BalanceMonitorService.LastBalanceKey, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Budget_alert_uses_the_moscow_month_of_the_spend_counter()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 31, 22, 0, 0, TimeSpan.Zero));
        var options = TestEnvironment.KnowledgeBaseOptions();
        var alerts = new RecordingAlerts();
        using var state = new BotStateStore(Options.Create(options), clock);
        var monitor = new BalanceMonitorService(
            new YandexBillingClient(new HttpClient(), Options.Create(new BillingOptions()), clock),
            state, alerts, Options.Create(new BillingOptions { MonthlyBudgetRub = 100 }), clock, NullLogger<BalanceMonitorService>.Instance);
        var ct = TestContext.Current.CancellationToken;

        await state.RecordAiCallAsync(1000, 100, 90, false, ct);
        await monitor.CheckOnceAsync(ct);

        Assert.Single(alerts.Messages);
        Assert.Equal("1", await state.GetAsync("budget:2027-01:80", ct));
        Assert.Null(await state.GetAsync("budget:2026-12:80", ct));
        File.Delete(options.StateDatabasePath);
    }

    [Fact]
    public async Task Budget_fallback_alerts_at_80_and_100_percent_once()
    {
        var alerts = new RecordingAlerts();
        var state = new BotStateStore(Options.Create(TestEnvironment.KnowledgeBaseOptions()), TimeProvider.System);
        var notConfigured = new YandexBillingClient(new HttpClient(), Options.Create(new BillingOptions()), TimeProvider.System);
        var monitor = new BalanceMonitorService(notConfigured, state, alerts, Options.Create(new BillingOptions { MonthlyBudgetRub = 100 }),
            TimeProvider.System, NullLogger<BalanceMonitorService>.Instance);

        await state.RecordAiCallAsync(1000, 100, 50, false, TestContext.Current.CancellationToken);
        await monitor.CheckOnceAsync(TestContext.Current.CancellationToken);
        await state.RecordAiCallAsync(1000, 100, 35, false, TestContext.Current.CancellationToken);
        await monitor.CheckOnceAsync(TestContext.Current.CancellationToken);
        await monitor.CheckOnceAsync(TestContext.Current.CancellationToken);
        await state.RecordAiCallAsync(1000, 100, 20, false, TestContext.Current.CancellationToken);
        await monitor.CheckOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, alerts.Messages.Count);
        Assert.Contains("80%", alerts.Messages[0], StringComparison.Ordinal);
        Assert.Contains("100%", alerts.Messages[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Billing_client_exchanges_service_account_key_for_iam_token_and_reads_balance()
    {
        using var rsa = RSA.Create(2048);
        var keyJson = JsonSerializer.Serialize(new
        {
            id = "ajekeyid",
            service_account_id = "ajesaid",
            private_key = "PLEASE DO NOT REMOVE THIS LINE! Yandex.Cloud SA Key ID <ajekeyid>\n" + rsa.ExportPkcs8PrivateKeyPem(),
        });
        var handler = new FakeHttpHandler(
            _ => FakeHttpHandler.Json(HttpStatusCode.OK, """{"iamToken":"t1.iam","expiresAt":"2026-12-05T00:00:00Z"}"""),
            _ => FakeHttpHandler.Json(HttpStatusCode.OK, """{"id":"acc","currency":"RUB","active":true,"balance":"1234.56"}"""));
        var client = new YandexBillingClient(new HttpClient(handler),
            Options.Create(new BillingOptions { BillingAccountId = "acc", ServiceAccountKeyJson = keyJson }), TimeProvider.System);

        var balance = await client.GetBalanceAsync(TestContext.Current.CancellationToken);
        await client.GetBalanceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1234.56m, balance.Balance);
        Assert.Equal(3, handler.Requests.Count); // the IAM token is cached
        Assert.Equal("https://iam.api.cloud.yandex.net/iam/v1/tokens", handler.Requests[0].Request.RequestUri!.ToString());
        Assert.Equal("https://billing.api.cloud.yandex.net/billing/v1/billingAccounts/acc", handler.Requests[1].Request.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.Requests[1].Request.Headers.Authorization!.Scheme);
        Assert.Equal("t1.iam", handler.Requests[1].Request.Headers.Authorization!.Parameter);

        var jwt = JsonDocument.Parse(handler.Requests[0].Body).RootElement.GetProperty("jwt").GetString()!;
        var parts = jwt.Split('.');
        var header = JsonDocument.Parse(FromBase64Url(parts[0])).RootElement;
        var payload = JsonDocument.Parse(FromBase64Url(parts[1])).RootElement;
        Assert.Equal("PS256", header.GetProperty("alg").GetString());
        Assert.Equal("ajekeyid", header.GetProperty("kid").GetString());
        Assert.Equal("ajesaid", payload.GetProperty("iss").GetString());
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), FromBase64Url(parts[2]),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
    }

    [Fact]
    public async Task Billing_permission_error_is_explained()
    {
        using var rsa = RSA.Create(2048);
        var keyJson = JsonSerializer.Serialize(new { id = "k", service_account_id = "s", private_key = rsa.ExportPkcs8PrivateKeyPem() });
        var handler = new FakeHttpHandler(
            _ => FakeHttpHandler.Json(HttpStatusCode.OK, """{"iamToken":"t1.iam"}"""),
            _ => FakeHttpHandler.Json(HttpStatusCode.Forbidden, "{}"));
        var client = new YandexBillingClient(new HttpClient(handler),
            Options.Create(new BillingOptions { BillingAccountId = "acc", ServiceAccountKeyJson = keyJson }), TimeProvider.System);

        var ex = await Assert.ThrowsAsync<BillingException>(() => client.GetBalanceAsync(TestContext.Current.CancellationToken));
        Assert.Contains("billing.accounts.viewer", ex.Message, StringComparison.Ordinal);
    }

    private static byte[] FromBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '='));
    }
}
