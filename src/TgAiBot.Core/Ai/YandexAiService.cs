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
/// Yandex AI Studio client over its OpenAI-compatible API ("Authorization: Api-Key …", "OpenAI-Project: {folderId}"):
/// the Responses API (POST {BaseUrl}/responses, default — system messages go to "instructions", the rest to "input",
/// store=false) or Chat Completions (POST {BaseUrl}/chat/completions), chosen by <see cref="YandexAiOptions.Api"/>.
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

        var responsesApi = _options.Api == YandexApiKind.Responses;
        using var request = new HttpRequestMessage(
            HttpMethod.Post, new Uri(_options.BaseUrl.TrimEnd('/') + (responsesApi ? "/responses" : "/chat/completions")));
        request.Headers.Authorization = new AuthenticationHeaderValue("Api-Key", _options.ApiKey);
        request.Headers.TryAddWithoutValidation("OpenAI-Project", _options.FolderId);
        if (_options.DisableDataLogging)
        {
            request.Headers.TryAddWithoutValidation("x-data-logging-enabled", "false");
        }

        request.Content = responsesApi ? JsonContent.Create(BuildResponsesRequest(messages)) : JsonContent.Create(new ChatRequest(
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

            AiCompletion completion;
            try
            {
                completion = responsesApi
                    ? ParseResponses(await response.Content.ReadFromJsonAsync<ResponsesResponse>(cancellationToken).ConfigureAwait(false))
                    : ParseChat(await response.Content.ReadFromJsonAsync<ChatResponse>(cancellationToken).ConfigureAwait(false));
            }
            catch (JsonException ex)
            {
                throw new AiServiceException(AiErrorKind.BadResponse, "The language model returned invalid JSON.", ex);
            }

            LogCompleted(logger, completion.PromptTokens, completion.CachedTokens, completion.CompletionTokens);
            return completion;
        }
    }

    private ResponsesRequest BuildResponsesRequest(IReadOnlyList<ChatMessage> messages)
    {
        var instructions = string.Join("\n\n", messages.Where(m => m.Role == "system").Select(m => m.Content));
        return new ResponsesRequest(
            _options.ResolveModelUri(),
            instructions.Length == 0 ? null : instructions,
            [.. messages.Where(m => m.Role != "system").Select(m => new ChatRequestMessage(m.Role, m.Content))],
            _options.Temperature,
            _options.MaxTokens,
            Store: false,
            string.IsNullOrWhiteSpace(_options.ReasoningEffort) ? null : new ResponsesReasoning(_options.ReasoningEffort!));
    }

    private static AiCompletion ParseChat(ChatResponse? parsed)
    {
        var text = parsed?.Choices?.FirstOrDefault()?.Message?.Content;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new AiServiceException(AiErrorKind.BadResponse, "The language model returned an empty answer.");
        }

        return new AiCompletion(text.Trim(), parsed!.Usage?.PromptTokens, parsed.Usage?.CompletionTokens,
            parsed.Usage?.PromptTokensDetails?.CachedTokens);
    }

    /// <summary>Joins the output_text parts of the "message" items; reasoning items are skipped.</summary>
    private static AiCompletion ParseResponses(ResponsesResponse? parsed)
    {
        var text = string.Concat((parsed?.Output ?? [])
            .Where(o => o.Type == "message")
            .SelectMany(o => o.Content ?? [])
            .Where(c => c.Type == "output_text")
            .Select(c => c.Text));
        if (string.IsNullOrWhiteSpace(text))
        {
            var reason = parsed?.IncompleteDetails?.Reason;
            throw new AiServiceException(AiErrorKind.BadResponse, reason is null
                ? "The language model returned an empty answer."
                : $"The language model returned no answer ({reason}); raise MaxTokens for reasoning models.");
        }

        var usage = parsed!.Usage;
        return new AiCompletion(text.Trim(), usage?.InputTokens, usage?.OutputTokens,
            usage?.InputTokensDetails?.CachedTokens, usage?.OutputTokensDetails?.ReasoningTokens);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Language model answered: input tokens {PromptTokens} (cached {CachedTokens}), output tokens {CompletionTokens}")]
    private static partial void LogCompleted(ILogger logger, int? promptTokens, int? cachedTokens, int? completionTokens);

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
        [property: JsonPropertyName("completion_tokens")] int? CompletionTokens,
        [property: JsonPropertyName("prompt_tokens_details")] TokenDetails? PromptTokensDetails);

    private sealed record TokenDetails(
        [property: JsonPropertyName("cached_tokens")] int? CachedTokens,
        [property: JsonPropertyName("reasoning_tokens")] int? ReasoningTokens);

    private sealed record ResponsesRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("instructions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Instructions,
        [property: JsonPropertyName("input")] IReadOnlyList<ChatRequestMessage> Input,
        [property: JsonPropertyName("temperature")] double Temperature,
        [property: JsonPropertyName("max_output_tokens")] int MaxOutputTokens,
        [property: JsonPropertyName("store")] bool Store,
        [property: JsonPropertyName("reasoning"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ResponsesReasoning? Reasoning);

    private sealed record ResponsesReasoning([property: JsonPropertyName("effort")] string Effort);

    private sealed record ResponsesResponse(
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("output")] IReadOnlyList<ResponsesOutput>? Output,
        [property: JsonPropertyName("incomplete_details")] ResponsesIncomplete? IncompleteDetails,
        [property: JsonPropertyName("usage")] ResponsesUsage? Usage);

    private sealed record ResponsesOutput(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("content")] IReadOnlyList<ResponsesContent>? Content);

    private sealed record ResponsesContent(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("text")] string? Text);

    private sealed record ResponsesIncomplete([property: JsonPropertyName("reason")] string? Reason);

    private sealed record ResponsesUsage(
        [property: JsonPropertyName("input_tokens")] int? InputTokens,
        [property: JsonPropertyName("output_tokens")] int? OutputTokens,
        [property: JsonPropertyName("input_tokens_details")] TokenDetails? InputTokensDetails,
        [property: JsonPropertyName("output_tokens_details")] TokenDetails? OutputTokensDetails);
}
