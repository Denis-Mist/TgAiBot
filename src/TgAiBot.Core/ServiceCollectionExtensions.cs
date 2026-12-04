using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;
using TgAiBot.Core.Ai;
using TgAiBot.Core.Answering;
using TgAiBot.Core.Billing;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;
using TgAiBot.Core.KnowledgeBase;
using TgAiBot.Core.State;

namespace TgAiBot.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>Name of the typed HTTP client of the language model (used to replace its handler in tests).</summary>
    public const string AiHttpClientName = "yandex-ai";

    /// <summary>Registers document processing, the knowledge base, search, the language model client and the answer pipeline.</summary>
    public static IServiceCollection AddTgAiBotCore(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<KnowledgeBaseOptions>().Bind(configuration.GetSection(KnowledgeBaseOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<SearchOptions>().Bind(configuration.GetSection(SearchOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<YandexAiOptions>().Bind(configuration.GetSection(YandexAiOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<AnsweringOptions>().Bind(configuration.GetSection(AnsweringOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();

        services.AddOptions<BillingOptions>().Bind(configuration.GetSection(BillingOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddHttpClient<IBillingClient, YandexBillingClient>("yandex-billing", client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<BotStateStore>();
        services.AddSingleton<IBotState>(sp => sp.GetRequiredService<BotStateStore>());
        services.TryAddSingleton<IAdminAlerts, NoAdminAlerts>();
        services.AddSingleton<IDocumentExtractor, MarkdownExtractor>();
        services.AddSingleton<IDocumentExtractor, PdfExtractor>();
        services.AddSingleton<DocumentLibrary>();
        services.AddSingleton<IDocumentExtractor, PptxExtractor>();
        services.AddSingleton<IDocumentExtractor, DocxExtractor>();
        services.AddSingleton<Chunker>();
        services.AddSingleton<IKnowledgeStore, SqliteKnowledgeStore>();
        services.AddSingleton<KnowledgeBaseBuilder>();
        services.AddSingleton<KnowledgeBaseProvider>();
        services.AddSingleton<IKnowledgeBaseProvider>(sp => sp.GetRequiredService<KnowledgeBaseProvider>());
        services.AddSingleton<IRetriever, Retriever>();
        services.AddSingleton<IAnswerService, AnswerService>();

        services.AddHttpClient<IAiService, YandexAiService>(AiHttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddResilienceHandler("yandex-ai-pipeline", static (builder, context) =>
            {
                var options = context.ServiceProvider.GetRequiredService<IOptions<YandexAiOptions>>().Value;
                builder.AddTimeout(TimeSpan.FromSeconds(options.TotalTimeoutSeconds));
                if (options.MaxRetries > 0)
                {
                    // Default predicate: 408, 429, 5xx, HttpRequestException and attempt timeouts. 4xx are not retried.
                    builder.AddRetry(new HttpRetryStrategyOptions
                    {
                        MaxRetryAttempts = options.MaxRetries,
                        BackoffType = DelayBackoffType.Exponential,
                        UseJitter = true,
                        Delay = TimeSpan.FromSeconds(1),
                        ShouldRetryAfterHeader = true,
                    });
                }

                builder.AddTimeout(TimeSpan.FromSeconds(options.AttemptTimeoutSeconds));
            });

        return services;
    }
}
