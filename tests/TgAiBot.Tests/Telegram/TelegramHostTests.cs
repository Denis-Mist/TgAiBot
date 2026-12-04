using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Telegram.Bot.Types.ReplyMarkups;
using TgAiBot.Core.Answering;
using TgAiBot.Core.Billing;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;
using TgAiBot.Core.KnowledgeBase;
using TgAiBot.Core.State;
using TgAiBot.Tests.Infrastructure;
using TgAiBot.Host.Configuration;
using TgAiBot.Host.Infrastructure;
using TgAiBot.Host.Telegram;

namespace TgAiBot.Tests.Telegram;

public class TelegramHostTests(KnowledgeBaseFixture fixture) : IClassFixture<KnowledgeBaseFixture>
{
    internal const long AdminId = 777;

    internal sealed class RecordingSender : ITelegramSender
    {
        public List<(long ChatId, string Text)> Messages { get; } = [];

        public List<ReplyMarkup?> Markups { get; } = [];

        public List<string?> CallbackAnswers { get; } = [];

        public int Typing { get; private set; }

        public Task SendTextAsync(long chatId, string text, CancellationToken cancellationToken, ReplyMarkup? markup = null)
        {
            lock (Messages)
            {
                Messages.Add((chatId, text));
                Markups.Add(markup);
            }

            return Task.CompletedTask;
        }

        public Task AnswerCallbackAsync(string callbackId, string? text, CancellationToken cancellationToken)
        {
            CallbackAnswers.Add(text);
            return Task.CompletedTask;
        }

        public Task DownloadFileAsync(string fileId, Stream destination, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("download is not expected");

        public Task SendTypingAsync(long chatId, CancellationToken cancellationToken)
        {
            Typing++;
            return Task.CompletedTask;
        }
    }

    private sealed class StubAnswers(Func<string, Task<AnswerResult>> answer) : IAnswerService
    {
        public int Calls;

        public Task<AnswerResult> AnswerAsync(string question, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return answer(question);
        }
    }

    internal BotStateStore State { get; } = new(Options.Create(TestEnvironment.KnowledgeBaseOptions()), TimeProvider.System);

    private MessageProcessor Create(IAnswerService answers, ITelegramSender sender, int perMinute = 6, string? documentsFolder = null)
    {
        var telegram = Options.Create(new TelegramOptions { UserRequestsPerMinute = perMinute, AdminIds = $"{AdminId}, 12345" });
        var kbOptions = Options.Create(fixture.KnowledgeOptions);
        if (documentsFolder is not null)
        {
            kbOptions = Options.Create(new KnowledgeBaseOptions { SourceDirectory = documentsFolder, DatabasePath = fixture.KnowledgeOptions.DatabasePath });
        }

        var library = new DocumentLibrary(fixture.Provider, [new DocxExtractor(NullLogger<DocxExtractor>.Instance)], kbOptions, NullLogger<DocumentLibrary>.Instance);
        var panel = new AdminPanel(telegram, Options.Create(new BillingOptions()), Options.Create(new YandexAiOptions()), fixture.Provider,
            library, State, new FakeAiService(configured: false), new StubBilling(), NullLogger<AdminPanel>.Instance);
        return new(answers, sender, panel, telegram, NullLogger<MessageProcessor>.Instance);
    }

    private sealed class StubBilling : IBillingClient
    {
        public bool IsConfigured => false;

        public Task<BillingBalance> GetBalanceAsync(CancellationToken cancellationToken) => throw new BillingException("not configured");
    }

    [Fact]
    public async Task Start_shows_the_main_keyboard_with_admin_button_only_for_admins()
    {
        var sender = new RecordingSender();
        using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException()), sender);

        await processor.ProcessAsync(new IncomingMessage(1, 2, "/start"), TestContext.Current.CancellationToken);
        await processor.ProcessAsync(new IncomingMessage(1, AdminId, "/start"), TestContext.Current.CancellationToken);

        var user = Assert.IsType<ReplyKeyboardMarkup>(sender.Markups[0]);
        var admin = Assert.IsType<ReplyKeyboardMarkup>(sender.Markups[1]);
        Assert.DoesNotContain(user.Keyboard.SelectMany(r => r), b => b.Text == Menus.AdminButton);
        Assert.Contains(admin.Keyboard.SelectMany(r => r), b => b.Text == Menus.AdminButton);
    }

    [Fact]
    public async Task Menu_buttons_work()
    {
        var sender = new RecordingSender();
        var answers = new StubAnswers(q => Task.FromResult(new AnswerResult("ответ: " + q, AnswerKind.Generated)));
        using var processor = Create(answers, sender);

        await processor.ProcessAsync(new IncomingMessage(1, 2, Menus.AskButton), TestContext.Current.CancellationToken);
        await processor.ProcessAsync(new IncomingMessage(1, 2, Menus.FaqButton), TestContext.Current.CancellationToken);
        await processor.ProcessAsync(new IncomingMessage(1, 2, Menus.AboutButton), TestContext.Current.CancellationToken);
        await processor.HandleCallbackAsync(new IncomingCallback("c1", 1, 2, "faq:0"), TestContext.Current.CancellationToken);
        await processor.ProcessAsync(new IncomingMessage(1, 2, "/myid"), TestContext.Current.CancellationToken);

        Assert.Equal(MessageProcessor.AskText, sender.Messages[0].Text);
        Assert.Equal(MessageProcessor.FaqText, sender.Messages[1].Text);
        Assert.IsType<InlineKeyboardMarkup>(sender.Markups[1]);
        Assert.Equal("ответ: " + Menus.AboutQuestion, sender.Messages[2].Text);
        Assert.Equal("❓ " + TelegramOptions.DefaultFaqQuestions[0], sender.Messages[3].Text);
        Assert.Equal("ответ: " + TelegramOptions.DefaultFaqQuestions[0], sender.Messages[4].Text);
        Assert.Equal("Ваш Telegram ID: 2", sender.Messages[5].Text);
    }

    [Fact]
    public async Task Admin_panel_is_only_for_admins()
    {
        var sender = new RecordingSender();
        using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException()), sender);

        await processor.ProcessAsync(new IncomingMessage(1, 2, "/admin"), TestContext.Current.CancellationToken);
        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, 2, "adm:mode:Economy"), TestContext.Current.CancellationToken);
        await processor.ProcessAsync(new IncomingMessage(1, 2, "x", new IncomingDocument("f", "doc.docx", 10)), TestContext.Current.CancellationToken);

        Assert.Equal(AdminPanel.AccessDenied, sender.Messages[0].Text);
        Assert.Equal([AdminPanel.AccessDenied], sender.CallbackAnswers);
        Assert.Equal(MessageProcessor.NonTextText, sender.Messages[1].Text);
        Assert.Equal(AnswerMode.Full, await State.GetModeAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Admin_can_see_status_switch_mode_and_list_documents()
    {
        var sender = new RecordingSender();
        using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException()), sender);

        await processor.ProcessAsync(new IncomingMessage(1, AdminId, Menus.AdminButton), TestContext.Current.CancellationToken);
        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, "adm:status"), TestContext.Current.CancellationToken);
        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, "adm:mode:Economy"), TestContext.Current.CancellationToken);
        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, "adm:docs"), TestContext.Current.CancellationToken);
        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, "adm:stats"), TestContext.Current.CancellationToken);

        Assert.IsType<InlineKeyboardMarkup>(sender.Markups[0]);
        Assert.Contains("Фрагментов в базе: " + fixture.Provider.Current.Chunks.Count, sender.Messages[1].Text, StringComparison.Ordinal);
        Assert.Contains("Модель: не подключена", sender.Messages[1].Text, StringComparison.Ordinal);
        Assert.Contains("проверка не настроена", sender.Messages[1].Text, StringComparison.Ordinal);
        Assert.Contains("Экономия ИИ", sender.Messages[2].Text, StringComparison.Ordinal);
        Assert.Equal(AnswerMode.Economy, await State.GetModeAsync(TestContext.Current.CancellationToken));
        Assert.Contains(TestEnvironment.BookletName, sender.Messages[3].Text, StringComparison.Ordinal);
        var deleteButtons = Assert.IsType<InlineKeyboardMarkup>(sender.Markups[3]).InlineKeyboard.SelectMany(r => r).Count(b => b.CallbackData!.StartsWith("adm:del:", StringComparison.Ordinal));
        Assert.Equal(2, deleteButtons);
        Assert.Contains("Вопросов:", sender.Messages[4].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_document_list_is_paginated()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"tgaibot-pages-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            for (var i = 1; i <= 23; i++)
            {
                await File.WriteAllTextAsync(Path.Combine(folder, $"doc{i:00}.md"), "# Документ\nТекст.", TestContext.Current.CancellationToken);
            }

            var sender = new RecordingSender();
            using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException()), sender, documentsFolder: folder);
            await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, "adm:docs"), TestContext.Current.CancellationToken);
            await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, "adm:docs:2"), TestContext.Current.CancellationToken);
            await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, "adm:docs:99"), TestContext.Current.CancellationToken);

            static string[] Callbacks(object? markup) =>
                [.. Assert.IsType<InlineKeyboardMarkup>(markup).InlineKeyboard.SelectMany(r => r).Select(b => b.CallbackData!)];

            var first = Callbacks(sender.Markups[0]);
            Assert.Contains("страница 1 из 3", sender.Messages[0].Text, StringComparison.Ordinal);
            Assert.Equal(AdminPanel.DocumentsPageSize, first.Count(c => c.StartsWith("adm:del:", StringComparison.Ordinal)));
            Assert.Contains("adm:docs:1", first);
            Assert.DoesNotContain(first, c => c.StartsWith("adm:docs:-", StringComparison.Ordinal));
            Assert.Contains("doc01.md", sender.Messages[0].Text, StringComparison.Ordinal);
            Assert.DoesNotContain("doc11.md", sender.Messages[0].Text, StringComparison.Ordinal);

            var last = Callbacks(sender.Markups[1]);
            Assert.Contains("страница 3 из 3", sender.Messages[1].Text, StringComparison.Ordinal);
            Assert.Equal(3, last.Count(c => c.StartsWith("adm:del:", StringComparison.Ordinal)));
            Assert.Contains("adm:docs:1", last);
            Assert.Contains("23. doc23.md", sender.Messages[1].Text, StringComparison.Ordinal);
            Assert.Contains("страница 3 из 3", sender.Messages[2].Text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Empty_knowledge_base_message_has_an_upload_hint_for_admins_only()
    {
        var sender = new RecordingSender();
        var answers = new StubAnswers(_ => Task.FromResult(new AnswerResult(AnswerTexts.KnowledgeBaseEmpty, AnswerKind.KnowledgeBaseEmpty)));
        using var processor = Create(answers, sender);

        await processor.ProcessAsync(new IncomingMessage(1, 2, "Сколько стоит обучение?"), TestContext.Current.CancellationToken);
        await processor.ProcessAsync(new IncomingMessage(1, AdminId, "Сколько стоит обучение?"), TestContext.Current.CancellationToken);

        Assert.Equal(AnswerTexts.KnowledgeBaseEmpty, sender.Messages[0].Text);
        Assert.StartsWith(AnswerTexts.KnowledgeBaseEmpty, sender.Messages[1].Text, StringComparison.Ordinal);
        Assert.Contains(AdminPanel.EmptyKnowledgeBaseHint, sender.Messages[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_upload_with_wrong_type_is_rejected_before_download()
    {
        var sender = new RecordingSender();
        using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException()), sender);

        await processor.ProcessAsync(new IncomingMessage(1, AdminId, null, new IncomingDocument("f", "program.exe", 10)), TestContext.Current.CancellationToken);

        Assert.StartsWith("⛔ Поддерживаются файлы .md", sender.Messages[^1].Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/help", MessageProcessor.HelpText)]
    [InlineData("/reset", MessageProcessor.ResetText)]
    [InlineData("/START@Valera_He1per_BOT", MessageProcessor.StartText)]
    [InlineData("/unknown", MessageProcessor.UnknownCommandText)]
    public async Task Commands_are_answered_without_the_pipeline(string command, string expected)
    {
        var sender = new RecordingSender();
        var answers = new StubAnswers(_ => throw new InvalidOperationException("must not be called"));
        using var processor = Create(answers, sender);

        await processor.ProcessAsync(new IncomingMessage(1, 2, command), TestContext.Current.CancellationToken);

        Assert.Equal(expected, Assert.Single(sender.Messages).Text);
        Assert.Equal(0, answers.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task Non_text_messages_get_a_hint(string? text)
    {
        var sender = new RecordingSender();
        using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException()), sender);
        await processor.ProcessAsync(new IncomingMessage(1, 2, text), TestContext.Current.CancellationToken);
        Assert.Equal(MessageProcessor.NonTextText, Assert.Single(sender.Messages).Text);
    }

    [Fact]
    public async Task Question_is_answered_with_typing_indicator()
    {
        var sender = new RecordingSender();
        using var processor = Create(new StubAnswers(q => Task.FromResult(new AnswerResult("ответ на " + q, AnswerKind.Generated))), sender);

        await processor.ProcessAsync(new IncomingMessage(10, 20, " Где практика? "), TestContext.Current.CancellationToken);

        Assert.Equal((10L, "ответ на Где практика?"), Assert.Single(sender.Messages));
        Assert.Equal(1, sender.Typing);
    }

    [Fact]
    public async Task Pipeline_error_is_reported_to_the_user()
    {
        var sender = new RecordingSender();
        using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException("boom")), sender);
        await processor.ProcessAsync(new IncomingMessage(1, 2, "вопрос"), TestContext.Current.CancellationToken);
        Assert.Equal(MessageProcessor.ErrorText, Assert.Single(sender.Messages).Text);
    }

    [Fact]
    public async Task Second_question_while_first_is_running_is_refused()
    {
        var sender = new RecordingSender();
        var gate = new TaskCompletionSource<AnswerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var processor = Create(new StubAnswers(_ => gate.Task), sender);

        var first = processor.ProcessAsync(new IncomingMessage(1, 2, "первый"), TestContext.Current.CancellationToken);
        await processor.ProcessAsync(new IncomingMessage(1, 2, "второй"), TestContext.Current.CancellationToken);
        gate.SetResult(new AnswerResult("готово", AnswerKind.Generated));
        await first;

        Assert.Equal([MessageProcessor.BusyText, "готово"], sender.Messages.Select(m => m.Text));
    }

    [Fact]
    public async Task User_rate_limit_is_enforced()
    {
        var sender = new RecordingSender();
        using var processor = Create(new StubAnswers(_ => Task.FromResult(new AnswerResult("ok", AnswerKind.Generated))), sender, perMinute: 2);

        for (var i = 0; i < 3; i++)
        {
            await processor.ProcessAsync(new IncomingMessage(1, 2, "вопрос " + i), TestContext.Current.CancellationToken);
        }

        await processor.ProcessAsync(new IncomingMessage(5, 6, "другой пользователь"), TestContext.Current.CancellationToken);

        Assert.Equal(["ok", "ok", MessageProcessor.RateLimitedText, "ok"], sender.Messages.Select(m => m.Text));
    }

    [Fact]
    public void Long_text_is_split_within_telegram_limit_on_boundaries()
    {
        var paragraph = string.Join(' ', Enumerable.Repeat("слово", 300));
        var text = string.Join("\n\n", Enumerable.Repeat(paragraph, 5));

        var parts = TelegramSender.Split(text, TelegramSender.MaxMessageLength);

        Assert.True(parts.Count > 1);
        Assert.All(parts, p => Assert.True(p.Length <= TelegramSender.MaxMessageLength));
        Assert.All(parts, p => Assert.False(p.StartsWith(' ') || p.EndsWith(' ')));
        Assert.Equal(text.Replace("\n", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal),
            string.Concat(parts).Replace("\n", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal));
        Assert.Equal(["коротко"], TelegramSender.Split("коротко", 4096));
    }

    [Fact]
    public void Secrets_are_masked()
    {
        const string token = "1234567890:AAAbbbCCCdddEEEfffGGGhhhIIIjjjKKKl";
        Assert.Equal("GET https://api.telegram.org/bot***/getMe", SecretMasker.Apply($"GET https://api.telegram.org/bot{token}/getMe"));
        Assert.Equal("key *** used", SecretMasker.Apply("key AQVNsecret used", "AQVNsecret"));
        Assert.Equal(string.Empty, SecretMasker.Apply(null));
    }

    [Fact]
    public void Short_environment_variables_map_to_configuration_keys()
    {
        var env = new Dictionary<string, string> { ["TELEGRAM_BOT_TOKEN"] = " t ", ["YANDEX_FOLDER_ID"] = "b1g" };
        var resolved = EnvironmentAliases.Resolve(n => env.GetValueOrDefault(n)).ToDictionary();

        Assert.Equal("t", resolved["Telegram:BotToken"]);
        Assert.Equal("b1g", resolved["YandexAi:FolderId"]);
        Assert.False(resolved.ContainsKey("YandexAi:ApiKey"));
    }
}
