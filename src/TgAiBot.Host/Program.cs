using Serilog;
using TgAiBot.Core;
using TgAiBot.Core.Ai;
using TgAiBot.Core.Answering;
using TgAiBot.Core.KnowledgeBase;
using TgAiBot.Core.State;
using TgAiBot.Host;
using TgAiBot.Host.Infrastructure;
using TgAiBot.Host.Telegram;

// Usage:
//   TgAiBot.Host                  — run the Telegram bot (long polling) and the /health endpoint
//   TgAiBot.Host index [--force]  — build the knowledge base index and exit
//   TgAiBot.Host ask "вопрос" [--mode=full|economy] [--trace] — answer one question in the console (with service info) and exit
Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateBootstrapLogger();
try
{
    if (args.Length > 0 && args[0] is "index" or "ask" or "export-md")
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
    builder.Services.AddHostedService<DocumentWatcherService>();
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
    if (args[0] == "export-md")
    {
        return await ExportMarkdownAsync(host.Services, args);
    }

    var provider = host.Services.GetRequiredService<KnowledgeBaseProvider>();
    var force = args.Contains("--force");
    var build = await provider.InitializeAsync(force, CancellationToken.None);
    if (args[0] == "index")
    {
        Console.WriteLine($"Knowledge base {(build.Rebuilt ? "built" : "is up to date")}: version {build.Version}, {build.DocumentCount} documents, {build.ChunkCount} fragments.");
        return 0;
    }

    // ask "вопрос" [--mode=full|economy] [--trace]. --mode applies only to this question and does not change the bot's stored mode.
    AnswerMode? mode = null;
    if (args.FirstOrDefault(a => a.StartsWith("--mode=", StringComparison.Ordinal)) is { } modeArg)
    {
        if (!Enum.TryParse(modeArg["--mode=".Length..], ignoreCase: true, out AnswerMode parsed))
        {
            Console.Error.WriteLine("Unknown --mode. Use full or economy.");
            return 2;
        }

        mode = parsed;
    }

    var question = string.Join(' ', args.Skip(1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)));
    var answer = await host.Services.GetRequiredService<IAnswerService>().AnswerAsync(question, CancellationToken.None, mode);
    Console.WriteLine($"[{answer.Kind}]");
    Console.WriteLine(answer.Text);
    if (args.Contains("--trace") && answer.Trace is { } trace)
    {
        Console.WriteLine("---");
        foreach (var line in AnswerTraceFormatter.Lines(trace, answer.Kind))
        {
            Console.WriteLine(line);
        }
    }

    return 0;
}

// export-md <outDir> [files…]: converts DOCX/PPTX/PDF into Markdown templates (default: knowledge/samples/*).
static async Task<int> ExportMarkdownAsync(IServiceProvider services, string[] args)
{
    if (args.Length < 2)
    {
        Console.Error.WriteLine("Usage: export-md <outDir> [files…]");
        return 2;
    }

    var outDir = Path.GetFullPath(args[1]);
    var files = args.Length > 2
        ? args.Skip(2).ToList()
        : [.. Directory.EnumerateFiles(TgAiBot.Core.Configuration.PathResolver.Resolve("knowledge/samples")).Order(StringComparer.Ordinal)];
    var extractors = services.GetServices<TgAiBot.Core.Documents.IDocumentExtractor>().ToList();
    Directory.CreateDirectory(outDir);
    foreach (var file in files)
    {
        var extractor = extractors.FirstOrDefault(e => e.CanHandle(file));
        if (extractor is null || TgAiBot.Core.Documents.MarkdownExtractor.Extensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
        {
            continue;
        }

        var document = await extractor.ExtractAsync(file, CancellationToken.None);
        var target = Path.Combine(outDir, Path.GetFileNameWithoutExtension(file) + ".md");
        await File.WriteAllTextAsync(target, TgAiBot.Core.Documents.MarkdownExporter.Export(document));
        Console.WriteLine($"{Path.GetFileName(file)} -> {target} ({document.Units.Count} blocks)");
    }

    return 0;
}
