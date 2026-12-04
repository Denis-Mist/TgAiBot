using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;

namespace TgAiBot.Core.Billing;

public sealed record BillingBalance(decimal Balance, string Currency, bool Active);

/// <summary>Billing API failure; the message never contains keys or tokens.</summary>
public sealed class BillingException : Exception
{
    public BillingException()
    {
    }

    public BillingException(string message)
        : base(message)
    {
    }

    public BillingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public interface IBillingClient
{
    bool IsConfigured { get; }

    Task<BillingBalance> GetBalanceAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Reads the billing account balance: authorized service account key → JWT (PS256) → IAM token
/// (POST iam/v1/tokens, cached for an hour) → GET billing/v1/billingAccounts/{id}.
/// </summary>
public sealed class YandexBillingClient(HttpClient httpClient, IOptions<BillingOptions> options, TimeProvider timeProvider) : IBillingClient
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(1);
    private readonly BillingOptions _options = options.Value;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private (string Token, DateTimeOffset ExpiresAt)? _token;

    public bool IsConfigured => _options.IsConfigured;

    public async Task<BillingBalance> GetBalanceAsync(CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            throw new BillingException("Billing access is not configured.");
        }

        var token = await GetIamTokenAsync(cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri($"{_options.BillingApiUrl.TrimEnd('/')}/billingAccounts/{Uri.EscapeDataString(_options.BillingAccountId!)}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if ((int)response.StatusCode == 401)
            {
                _token = null;
            }

            throw new BillingException($"Billing API returned {(int)response.StatusCode}" +
                ((int)response.StatusCode == 403 ? " (the service account needs billing.accounts.viewer on the billing account)" : string.Empty));
        }

        var account = await response.Content.ReadFromJsonAsync<BillingAccountResponse>(cancellationToken).ConfigureAwait(false);
        if (account?.Balance is null || !decimal.TryParse(account.Balance, NumberStyles.Number, CultureInfo.InvariantCulture, out var balance))
        {
            throw new BillingException("Billing API response has no balance.");
        }

        return new BillingBalance(balance, account.Currency ?? "RUB", account.Active ?? true);
    }

    private async Task<string> GetIamTokenAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (_token is { } cached && cached.ExpiresAt > now)
        {
            return cached.Token;
        }

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_token is { } again && again.ExpiresAt > now)
            {
                return again.Token;
            }

            var key = await LoadKeyAsync(cancellationToken).ConfigureAwait(false);
            var jwt = CreateJwt(key, _options.IamTokenUrl, now);
            using var response = await httpClient.PostAsJsonAsync(new Uri(_options.IamTokenUrl), new { jwt }, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new BillingException($"IAM token exchange returned {(int)response.StatusCode} (check the service account key).");
            }

            var result = await response.Content.ReadFromJsonAsync<IamTokenResponse>(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(result?.IamToken))
            {
                throw new BillingException("IAM token response is empty.");
            }

            _token = (result.IamToken, now + TokenLifetime);
            return result.IamToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<ServiceAccountKey> LoadKeyAsync(CancellationToken cancellationToken)
    {
        var json = !string.IsNullOrWhiteSpace(_options.ServiceAccountKeyJson)
            ? _options.ServiceAccountKeyJson!
            : await File.ReadAllTextAsync(PathResolver.Resolve(_options.ServiceAccountKeyFile!), cancellationToken).ConfigureAwait(false);
        try
        {
            var key = JsonSerializer.Deserialize<ServiceAccountKey>(json);
            if (key is null || string.IsNullOrEmpty(key.Id) || string.IsNullOrEmpty(key.ServiceAccountId) || string.IsNullOrEmpty(key.PrivateKey))
            {
                throw new BillingException("The service account key must contain id, service_account_id and private_key.");
            }

            return key;
        }
        catch (JsonException ex)
        {
            throw new BillingException("The service account key is not valid JSON.", ex);
        }
    }

    /// <summary>JWT for the IAM token exchange: PS256, kid = key id, iss = service account id, 1 hour.</summary>
    internal static string CreateJwt(ServiceAccountKey key, string audience, DateTimeOffset now)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(new { typ = "JWT", alg = "PS256", kid = key.Id });
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = key.ServiceAccountId,
            aud = audience,
            iat = now.ToUnixTimeSeconds(),
            exp = now.AddHours(1).ToUnixTimeSeconds(),
        });
        var signingInput = Base64Url(header) + "." + Base64Url(payload);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(key.PrivateKey);
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        return signingInput + "." + Base64Url(signature);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal sealed record ServiceAccountKey(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("service_account_id")] string ServiceAccountId,
        [property: JsonPropertyName("private_key")] string PrivateKey);

    private sealed record IamTokenResponse([property: JsonPropertyName("iamToken")] string? IamToken);

    private sealed record BillingAccountResponse(
        [property: JsonPropertyName("balance")] string? Balance,
        [property: JsonPropertyName("currency")] string? Currency,
        [property: JsonPropertyName("active")] bool? Active);
}
