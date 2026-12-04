using System.ComponentModel.DataAnnotations;

namespace TgAiBot.Core.Configuration;

/// <summary>
/// Yandex AI Studio (OpenAI-compatible Chat Completions) settings.
/// ApiKey and FolderId are secrets/environment specific and must come from User Secrets or environment variables.
/// </summary>
public sealed class YandexAiOptions
{
    public const string SectionName = "YandexAi";

    /// <summary>Base URL of the OpenAI-compatible API; "/chat/completions" is appended.</summary>
    [Required]
    [Url]
    public string BaseUrl { get; set; } = "https://llm.api.cloud.yandex.net/v1";

    /// <summary>API key of a service account with the ai.languageModels.user role. Secret.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Yandex Cloud folder id. Used in the model URI and in the OpenAI-Project header.</summary>
    public string? FolderId { get; set; }

    /// <summary>Model name inside the folder, e.g. "aliceai-llm".</summary>
    [Required]
    public string ModelName { get; set; } = "aliceai-llm";

    /// <summary>Optional full model URI; when empty it is built as gpt://{FolderId}/{ModelName}.</summary>
    public string? ModelUri { get; set; }

    [Range(0.0, 1.0)]
    public double Temperature { get; set; } = 0.1;

    [Range(16, 8000)]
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

    /// <summary>Price of 1000 output tokens, ₽.</summary>
    [Range(0.0, 1000.0)]
    public double OutputPricePer1KTokensRub { get; set; } = 1.2;

    public double EstimateCostRub(int? promptTokens, int? completionTokens) =>
        ((promptTokens ?? 0) * InputPricePer1KTokensRub + (completionTokens ?? 0) * OutputPricePer1KTokensRub) / 1000.0;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(FolderId);

    public string ResolveModelUri() =>
        !string.IsNullOrWhiteSpace(ModelUri) ? ModelUri! : $"gpt://{FolderId}/{ModelName}";
}
