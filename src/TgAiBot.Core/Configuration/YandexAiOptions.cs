using System.ComponentModel.DataAnnotations;

namespace TgAiBot.Core.Configuration;

/// <summary>
/// Yandex AI Studio settings. Default: the OpenAI-compatible Responses API at https://ai.api.cloud.yandex.net/v1
/// (as in the AI Studio console); Chat Completions is kept as a configurable fallback (<see cref="Api"/>).
/// ApiKey and FolderId are secrets/environment specific and must come from User Secrets or environment variables.
/// </summary>
public sealed class YandexAiOptions
{
    public const string SectionName = "YandexAi";

    /// <summary>Base URL of the OpenAI-compatible API; "/responses" or "/chat/completions" is appended.</summary>
    [Required]
    [Url]
    public string BaseUrl { get; set; } = "https://ai.api.cloud.yandex.net/v1";

    /// <summary>Responses (default, POST /responses) or ChatCompletions (POST /chat/completions). Env: YANDEX_API_KIND.</summary>
    public YandexApiKind Api { get; set; } = YandexApiKind.Responses;

    /// <summary>API key of a service account with the ai.languageModels.user role. Secret.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Yandex Cloud folder id. Used in the model URI and in the OpenAI-Project header.</summary>
    public string? FolderId { get; set; }

    /// <summary>Model name inside the folder: "aliceai-llm" (Alice AI LLM, default) or e.g. "glm-5.4". Env: YANDEX_MODEL.</summary>
    [Required]
    public string ModelName { get; set; } = "aliceai-llm";

    /// <summary>Model branch appended to the URI ("latest"); empty — none. Ignored when ModelName already contains '/'.</summary>
    public string? ModelVersion { get; set; } = "latest";

    /// <summary>Optional full model URI; when empty it is built as gpt://{FolderId}/{ModelName}/{ModelVersion}.</summary>
    public string? ModelUri { get; set; }

    /// <summary>Reasoning effort for reasoning models (glm-5.4: "low" / "medium" / "high"); empty — not sent. Responses API only.</summary>
    public string? ReasoningEffort { get; set; }

    [Range(0.0, 1.0)]
    public double Temperature { get; set; } = 0.1;

    [Range(16, 32000)]
    public int MaxTokens { get; set; } = 800;

    /// <summary>Timeout of a single HTTP attempt.</summary>
    [Range(1, 600)]
    public int AttemptTimeoutSeconds { get; set; } = 30;

    /// <summary>Timeout of the whole call including retries.</summary>
    [Range(1, 1800)]
    public int TotalTimeoutSeconds { get; set; } = 70;

    /// <summary>Retries on 429 / 5xx / timeouts only. 0 disables retries.</summary>
    [Range(0, 5)]
    public int MaxRetries { get; set; } = 2;

    /// <summary>Sends "x-data-logging-enabled: false" so Yandex does not keep request contents.</summary>
    public bool DisableDataLogging { get; set; } = true;

    /// <summary>Price of 1000 input tokens, ₽ (Alice AI LLM, synchronous mode). Used for the spend estimate.</summary>
    [Range(0.0, 1000.0)]
    public double InputPricePer1KTokensRub { get; set; } = 0.5;

    /// <summary>Price of 1000 input tokens served from the prompt cache, ₽ (Alice AI LLM: same as input).</summary>
    [Range(0.0, 1000.0)]
    public double CachedInputPricePer1KTokensRub { get; set; } = 0.5;

    /// <summary>Price of 1000 output tokens, ₽ (reasoning tokens are billed as output).</summary>
    [Range(0.0, 1000.0)]
    public double OutputPricePer1KTokensRub { get; set; } = 1.2;

    /// <summary>Estimated cost of one call; <paramref name="cachedTokens"/> are part of <paramref name="promptTokens"/>.</summary>
    public double EstimateCostRub(int? promptTokens, int? completionTokens, int? cachedTokens = null)
    {
        var cached = Math.Clamp(cachedTokens ?? 0, 0, promptTokens ?? 0);
        return (((promptTokens ?? 0) - cached) * InputPricePer1KTokensRub + cached * CachedInputPricePer1KTokensRub +
                (completionTokens ?? 0) * OutputPricePer1KTokensRub) / 1000.0;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(FolderId);

    public string ResolveModelUri() =>
        !string.IsNullOrWhiteSpace(ModelUri) ? ModelUri!
        : ModelName.Contains('/', StringComparison.Ordinal) || string.IsNullOrWhiteSpace(ModelVersion) ? $"gpt://{FolderId}/{ModelName}"
        : $"gpt://{FolderId}/{ModelName}/{ModelVersion}";
}

/// <summary>Which OpenAI-compatible endpoint of Yandex AI Studio is called.</summary>
public enum YandexApiKind
{
    /// <summary>POST {BaseUrl}/responses — the API shown in the AI Studio console; reports cached and reasoning tokens.</summary>
    Responses,

    /// <summary>POST {BaseUrl}/chat/completions — classic OpenAI Chat Completions (works on ai.api and llm.api hosts).</summary>
    ChatCompletions,
}
