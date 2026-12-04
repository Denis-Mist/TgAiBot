using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly.Timeout;
using TgAiBot.Core.Configuration;

namespace TgAiBot.Core.Ai;

/// <summary>
/// Yandex AI Studio client over the OpenAI-compatible Chat Completions API
/// (POST {BaseUrl}/chat/completions, "Authorization: Api-Key …", "OpenAI-Project: {folderId}").
/// Retries and timeouts are applied by the resilience handler registered in DI (429 / 5xx / timeouts only).
/// The API key is sent in a header only and never logged.
/// </summary>
public sealed partial class YandexAiService(
    HttpClient httpClient,
    IOptions<YandexAiOptions> options,
    ILogger<YandexAiService> logger) : IAiService
{
    private const int MaxLoggedBodyChars = 300;

    private readonly YandexAiOptions _options = options.Value;

    public bool IsConfigured => _options.IsConfigured;

    public string ModelId => _options.IsConfigured ? _options.ResolveModelUri() : _options.ModelName;

    public async Task<AiCompletion> CompleteAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (!IsConfigured)
        {
            throw new AiServiceException(AiErrorKind.NotConfigured, "Yandex AI Studio is not configured (ApiKey/FolderId).");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.BaseUrl.TrimEnd('/') + "/chat/completions"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Api-Key", _options.ApiKey);
        request.Headers.TryAddWithoutValidation("OpenAI-Project", _options.FolderId);
        if (_options.DisableDataLogging)
        {
            request.Headers.TryAddWithoutValidation("x-data-logging-enabled", "false");
        }

        request.Content = JsonContent.Create(new ChatRequest(
            _options.ResolveModelUri(),
            [.. messages.Select(m => new ChatRequestMessage(m.Role, m.Content))],
            _options.Temperature,
            _options.MaxTokens));

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AiServiceException(AiErrorKind.Timeout, "The language model did not answer in time.", ex);
        }
        catch (TimeoutRejectedException ex)
        {
            throw new AiServiceException(AiErrorKind.Timeout, "The language model did not answer in time.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new AiServiceException(AiErrorKind.Network, "The language model API is unreachable.", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var kind = IsBillingProblem(response.StatusCode, body) ? AiErrorKind.PaymentRequired : response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => AiErrorKind.Unauthorized,
                    HttpStatusCode.TooManyRequests => AiErrorKind.RateLimited,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => AiErrorKind.Timeout,
                    >= HttpStatusCode.InternalServerError => AiErrorKind.ServerError,
                    _ => AiErrorKind.BadRequest,
                };
                LogApiError(logger, (int)response.StatusCode, Truncate(body));
                throw new AiServiceException(kind, $"Language model API returned {(int)response.StatusCode}.");
            }

            ChatResponse? parsed;
            try
            {
                parsed = await response.Content.ReadFromJsonAsync<ChatResponse>(cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                throw new AiServiceException(AiErrorKind.BadResponse, "The language model returned invalid JSON.", ex);
            }

            var text = parsed?.Choices?.FirstOrDefault()?.Message?.Content;
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new AiServiceException(AiErrorKind.BadResponse, "The language model returned an empty answer.");
            }

            LogCompleted(logger, parsed!.Usage?.PromptTokens, parsed.Usage?.CompletionTokens);
            return new AiCompletion(text.Trim(), parsed.Usage?.PromptTokens, parsed.Usage?.CompletionTokens);
        }
    }

    /// <summary>402, or 403/429 whose body talks about billing, balance, payment or quota.</summary>
    internal static bool IsBillingProblem(HttpStatusCode status, string body) =>
        status == HttpStatusCode.PaymentRequired ||
        (status is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests &&
         BillingMarkers.Any(m => body.Contains(m, StringComparison.OrdinalIgnoreCase)));

    private static readonly string[] BillingMarkers =
        ["billing", "balance", "payment", "quota", "insufficient", "оплат", "баланс", "квот", "платёж", "платеж"];

    private static string Truncate(string text) =>
        text.Length <= MaxLoggedBodyChars ? text : text[..MaxLoggedBodyChars] + "…";

    [LoggerMessage(Level = LogLevel.Warning, Message = "Language model API error {StatusCode}: {Body}")]
    private static partial void LogApiError(ILogger logger, int statusCode, string body);

    [LoggerMessage(Level = LogLevel.Information, Message = "Language model answered: prompt tokens {PromptTokens}, completion tokens {CompletionTokens}")]
    private static partial void LogCompleted(ILogger logger, int? promptTokens, int? completionTokens);

    private sealed record ChatRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("messages")] IReadOnlyList<ChatRequestMessage> Messages,
        [property: JsonPropertyName("temperature")] double Temperature,
        [property: JsonPropertyName("max_tokens")] int MaxTokens);

    private sealed record ChatRequestMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);

    private sealed record ChatResponse(
        [property: JsonPropertyName("choices")] IReadOnlyList<ChatChoice>? Choices,
        [property: JsonPropertyName("usage")] ChatUsage? Usage);

    private sealed record ChatChoice([property: JsonPropertyName("message")] ChatResponseMessage? Message);

    private sealed record ChatResponseMessage([property: JsonPropertyName("content")] string? Content);

    private sealed record ChatUsage(
        [property: JsonPropertyName("prompt_tokens")] int? PromptTokens,
        [property: JsonPropertyName("completion_tokens")] int? CompletionTokens);
}
