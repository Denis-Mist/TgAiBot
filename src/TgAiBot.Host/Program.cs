using Serilog;
using TgAiBot.Core;
using TgAiBot.Core.Ai;
using TgAiBot.Core.Answering;
using TgAiBot.Core.KnowledgeBase;
using TgAiBot.Host;
using TgAiBot.Host.Infrastructure;
using TgAiBot.Host.Telegram;

// Usage:
//   TgAiBot.Host                  — run the Telegram bot (long polling) and the /health endpoint
//   TgAiBot.Host index [--force]  — build the knowledge base index and exit
//   TgAiBot.Host ask "вопрос"     — answer one question in the console and exit
Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateBootstrapLogger();
try
{
    if (args.Length > 0 && args[0] is "index" or "ask")
    {
        return await RunCliAsync(args);
    }

    var builder = WebApplication.CreateBuilder(args);
    builder.Configuration.AddEnvironmentAliases();
    builder.Services.AddSerilog((services, logger) => logger
        .ReadFrom.Configuration(builder.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext());
    builder.Services.AddTgAiBot(builder.Configuration);
    builder.Services.AddHostedService<KnowledgeBaseInitializer>();
    builder.Services.AddHostedService<TelegramPollingService>();
    builder.Services.AddHostedService<BalanceMonitorService>();

    var app = builder.Build();
    app.MapGet("/health", (IKnowledgeBaseProvider knowledgeBase, IAiService ai) => Results.Json(new
    {
        status = knowledgeBase.IsReady ? "ok" : "starting",
        knowledgeBaseVersion = knowledgeBase.IsReady ? knowledgeBase.Current.Version : null,
        fragments = knowledgeBase.IsReady ? knowledgeBase.Current.Chunks.Count : 0,
        languageModelConfigured = ai.IsConfigured,
    }));
    await app.RunAsync();
    return 0;
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Log.Fatal("Application terminated: {Error}", SecretMasker.Apply(ex.ToString(), Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN"),
        Environment.GetEnvironmentVariable("YANDEX_API_KEY")));
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

static async Task<int> RunCliAsync(string[] args)
{
    var builder = Host.CreateApplicationBuilder();
    builder.Configuration.AddEnvironmentAliases();
    builder.Services.AddSerilog((services, logger) => logger
        .ReadFrom.Configuration(builder.Configuration)
        .ReadFrom.Services(services));
    builder.Services.AddTgAiBotCore(builder.Configuration);
    using var host = builder.Build();
    var provider = host.Services.GetRequiredService<KnowledgeBaseProvider>();
    var force = args.Contains("--force");
    var build = await provider.InitializeAsync(force, CancellationToken.None);
    if (args[0] == "index")
    {
        Console.WriteLine($"Knowledge base {(build.Rebuilt ? "built" : "is up to date")}: version {build.Version}, {build.DocumentCount} documents, {build.ChunkCount} fragments.");
        return 0;
    }

    var question = string.Join(' ', args.Skip(1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)));
    var answer = await host.Services.GetRequiredService<IAnswerService>().AnswerAsync(question, CancellationToken.None);
    Console.WriteLine($"[{answer.Kind}]");
    Console.WriteLine(answer.Text);
    return 0;
}
