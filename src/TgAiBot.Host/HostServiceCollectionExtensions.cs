using Microsoft.Extensions.Options;
using Telegram.Bot;
using TgAiBot.Core;
using TgAiBot.Core.State;
using TgAiBot.Host.Configuration;
using TgAiBot.Host.Infrastructure;
using TgAiBot.Host.Telegram;

namespace TgAiBot.Host;

public static class HostServiceCollectionExtensions
{
    public const string TelegramHttpClientName = "telegram";

    /// <summary>Core services plus Telegram (client, sender, message processor).</summary>
    public static IServiceCollection AddTgAiBot(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddTgAiBotCore(configuration);
        services.AddOptions<TelegramOptions>().Bind(configuration.GetSection(TelegramOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<FeedbackOptions>().Bind(configuration.GetSection(FeedbackOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<IFeedbackStore, FeedbackStore>();

        // The Telegram API URL contains the bot token, so this client must never log request URLs.
        services.AddHttpClient(TelegramHttpClientName).RemoveAllLoggers();
        services.AddSingleton<ITelegramBotClient>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<TelegramOptions>>().Value;
            if (!options.IsConfigured)
            {
                throw new InvalidOperationException("Telegram bot token is not configured (TELEGRAM_BOT_TOKEN).");
            }

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(TelegramHttpClientName);
            return new TelegramBotClient(options.BotToken!, http);
        });
        services.AddSingleton<ITelegramSender, TelegramSender>();
        services.AddSingleton<IAdminAlerts, TelegramAdminAlerts>();
        services.AddSingleton<AdminPanel>();
        services.AddSingleton<MessageProcessor>();
        return services;
    }

    /// <summary>Adds the short environment variable aliases (TELEGRAM_BOT_TOKEN, YANDEX_API_KEY, YANDEX_FOLDER_ID).</summary>
    public static IConfigurationBuilder AddEnvironmentAliases(this IConfigurationBuilder builder) =>
        builder.AddInMemoryCollection(EnvironmentAliases.Resolve(Environment.GetEnvironmentVariable));
}
