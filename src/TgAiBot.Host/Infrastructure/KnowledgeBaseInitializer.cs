using Microsoft.Extensions.Options;
using TgAiBot.Core.Ai;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.KnowledgeBase;

namespace TgAiBot.Host.Infrastructure;

/// <summary>Builds (or reuses) the knowledge base index before the bot starts polling.</summary>
public sealed partial class KnowledgeBaseInitializer(
    KnowledgeBaseProvider provider,
    IAiService ai,
    IOptions<YandexAiOptions> aiOptions,
    ILogger<KnowledgeBaseInitializer> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var result = await provider.InitializeAsync(forceRebuild: false, cancellationToken).ConfigureAwait(false);
        LogReady(logger, result.Rebuilt ? "built" : "loaded", result.Version, result.DocumentCount, result.ChunkCount);
        if (ai.IsConfigured)
        {
            LogAiConfigured(logger, ai.ModelId, aiOptions.Value.BaseUrl);
        }
        else
        {
            LogAiNotConfigured(logger);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "Knowledge base {Action}: version {Version}, {Documents} documents, {Chunks} fragments")]
    private static partial void LogReady(ILogger logger, string action, string version, int documents, int chunks);

    [LoggerMessage(Level = LogLevel.Information, Message = "Language model: {Model} at {BaseUrl}")]
    private static partial void LogAiConfigured(ILogger logger, string model, string baseUrl);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Language model is not configured (YANDEX_API_KEY / YANDEX_FOLDER_ID). The bot will answer with document fragments.")]
    private static partial void LogAiNotConfigured(ILogger logger);
}
