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

        public List<int> Deleted { get; } = [];

        public List<(int MessageId, string Text)> Edits { get; } = [];

        public List<(int MessageId, long ChatId, string Text)> Sent { get; } = [];

        /// <summary>When false, edits fail (message too old / deleted) and the processor must fall back to sending a new message.</summary>
        public bool EditsSucceed { get; set; } = true;

        private int _nextId = 100;

        /// <summary>The next this many sends throw, so the processor's error path can be tested.</summary>
        public int FailSendCount { get; set; }

        private void FailSendIfRequested()
        {
            if (FailSendCount <= 0)
            {
                return;
            }

            FailSendCount--;
            throw new InvalidOperationException("telegram down");
        }

        public Task<int?> SendHtmlAsync(long chatId, string html, ReplyMarkup? markup, CancellationToken cancellationToken)
        {
            FailSendIfRequested();
            if (UndeliverableChatId == chatId)
            {
                return Task.FromResult<int?>(null);
            }

            int id;
            lock (Messages)
            {
                id = _nextId++;
                Messages.Add((chatId, html));
                Markups.Add(markup);
                Sent.Add((id, chatId, html));
            }

            return Task.FromResult<int?>(id);
        }

        public Task<bool> EditHtmlAsync(long chatId, int messageId, string html, InlineKeyboardMarkup? markup, CancellationToken cancellationToken)
        {
            if (!EditsSucceed)
            {
                return Task.FromResult(false);
            }

            lock (Messages)
            {
                Messages.Add((chatId, html));
                Markups.Add(markup);
                Edits.Add((messageId, html));
            }

            return Task.FromResult(true);
        }

        public Task<bool> DeleteMessageAsync(long chatId, int messageId, CancellationToken cancellationToken)
        {
            lock (Messages)
            {
                Deleted.Add(messageId);
            }

            return Task.FromResult(true);
        }

        public Task<int?> SendTextAsync(long chatId, string text, CancellationToken cancellationToken, ReplyMarkup? markup = null)
        {
            FailSendIfRequested();
            if (UndeliverableChatId == chatId)
            {
                return Task.FromResult<int?>(null);
            }

            int id;
            lock (Messages)
            {
                id = _nextId++;
                Messages.Add((chatId, text));
                Markups.Add(markup);
            }

            return Task.FromResult<int?>(id);
        }

        public Task AnswerCallbackAsync(string callbackId, string? text, CancellationToken cancellationToken)
        {
            CallbackAnswers.Add(text);
            return Task.CompletedTask;
        }

        public Func<Stream, Task>? Download { get; set; }

        public Task DownloadFileAsync(string fileId, Stream destination, CancellationToken cancellationToken) =>
            Download is { } download ? download(destination) : throw new InvalidOperationException("download is not expected");

        public Task SendTypingAsync(long chatId, CancellationToken cancellationToken)
        {
            Typing++;
            return Task.CompletedTask;
        }

        public List<(long ToChatId, long FromChatId, int MessageId, int CopyId)> Copied { get; } = [];

        /// <summary>Sends to this chat are reported as not delivered (the user blocked the bot or the network failed).</summary>
        public long? UndeliverableChatId { get; set; }

        public Task<int?> CopyMessageAsync(long toChatId, long fromChatId, int messageId, CancellationToken cancellationToken)
        {
            int id;
            lock (Messages)
            {
                id = _nextId++;
                Copied.Add((toChatId, fromChatId, messageId, id));
            }

            return Task.FromResult<int?>(id);
        }
    }

    private sealed class StubAnswers(Func<string, Task<AnswerResult>> answer) : IAnswerService
    {
        public int Calls;

        public Task<AnswerResult> AnswerAsync(string question, CancellationToken cancellationToken, AnswerMode? mode = null)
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

        var library = new DocumentLibrary(fixture.Provider, [new DocxExtractor(NullLogger<DocxExtractor>.Instance), new MarkdownExtractor(NullLogger<MarkdownExtractor>.Instance)], kbOptions, NullLogger<DocumentLibrary>.Instance);
        var stateOptions = Options.Create(TestEnvironment.KnowledgeBaseOptions());
        var feedback = new FeedbackStore(stateOptions, TimeProvider.System);
        var feedbackOptions = Options.Create(new FeedbackOptions());
        var panel = new AdminPanel(telegram, Options.Create(new BillingOptions()), Options.Create(new YandexAiOptions()), feedbackOptions,
            Options.Create(new SearchOptions()), fixture.Provider,
            library, State, feedback, new FakeAiService(configured: false), new StubBilling(), NullLogger<AdminPanel>.Instance);
        return new(answers, sender, panel, feedback, telegram, feedbackOptions, TimeProvider.System, NullLogger<MessageProcessor>.Instance);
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

        AssertPersistentKeyboard(sender.Markups[0], admin: false);
        AssertPersistentKeyboard(sender.Markups[1], admin: true);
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
        Assert.Equal("🆔 Ваш Telegram ID: <code>2</code>", sender.Messages[5].Text);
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
        Assert.Contains("обрабатывается как в режиме «ИИ сразу»", sender.Messages[2].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("модель не вызывается", sender.Messages[2].Text, StringComparison.Ordinal);
        Assert.Equal(AnswerMode.Economy, await State.GetModeAsync(TestContext.Current.CancellationToken));
        Assert.Contains(TestEnvironment.BookletName, sender.Messages[3].Text, StringComparison.Ordinal);
        var deleteButtons = Assert.IsType<InlineKeyboardMarkup>(sender.Markups[3]).InlineKeyboard.SelectMany(r => r).Count(b => b.CallbackData!.StartsWith("adm:del:", StringComparison.Ordinal));
        Assert.Equal(2, deleteButtons);
        Assert.Contains("Вопросов:", sender.Messages[4].Text, StringComparison.Ordinal);
    }

    private static string[] CallbackData(ReplyMarkup? markup) =>
        [.. Assert.IsType<InlineKeyboardMarkup>(markup).InlineKeyboard.SelectMany(r => r).Select(b => b.CallbackData!)];

    [Fact]
    public async Task Admin_screens_are_edited_in_place_and_every_screen_has_back_and_home_buttons()
    {
        var sender = new RecordingSender();
        using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException()), sender);
        var ct = TestContext.Current.CancellationToken;

        foreach (var data in new[] { "adm:ask", "adm:status", "adm:stats", "adm:mode", "adm:mode:Economy", "adm:docs", "adm:upload", "adm:reindex" })
        {
            sender.Edits.Clear();
            await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, data, 55), ct);

            Assert.Empty(sender.Sent);
            Assert.All(sender.Edits, e => Assert.Equal(55, e.MessageId));
            var screen = sender.Edits[^1];
            var buttons = CallbackData(sender.Markups[^1]);
            Assert.Contains("nav:home", buttons);
            Assert.Contains(buttons, b => b == "adm:menu" || b == "adm:docs");
            Assert.DoesNotContain("<script", screen.Text, StringComparison.Ordinal);
        }

        Assert.Equal(AnswerMode.Economy, await State.GetModeAsync(ct));
        Assert.All(sender.CallbackAnswers, Assert.Null);
        Assert.Equal(8, sender.CallbackAnswers.Count);
        Assert.Empty(sender.Deleted);
    }

    [Fact]
    public async Task Failed_edit_falls_back_to_delete_and_send()
    {
        var sender = new RecordingSender { EditsSucceed = false };
        using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException()), sender);

        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, "adm:status", 55), TestContext.Current.CancellationToken);

        Assert.Equal([55], sender.Deleted);
        Assert.Single(sender.Sent);
        Assert.Contains("Статус", sender.Sent[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Menu_buttons_delete_the_press_and_the_previous_menu_message()
    {
        var sender = new RecordingSender();
        using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException()), sender);
        var ct = TestContext.Current.CancellationToken;

        await processor.ProcessAsync(new IncomingMessage(1, AdminId, Menus.FaqButton, MessageId: 10), ct);
        await processor.ProcessAsync(new IncomingMessage(1, AdminId, Menus.AdminButton, MessageId: 11), ct);
        await processor.ProcessAsync(new IncomingMessage(1, AdminId, Menus.HelpButton, MessageId: 12), ct);

        // Presses 10, 11, 12 are removed; the first menu (id 100) goes when the second appears, the second (101) when the third appears.
        Assert.Equal([10, 11, 100, 12, 101], sender.Deleted);
        Assert.Equal(3, sender.Sent.Count);
        Assert.Empty(sender.Edits);
    }

    [Fact]
    public async Task Faq_choice_edits_the_list_into_the_question_and_the_answer_is_a_new_message()
    {
        var sender = new RecordingSender();
        var answers = new StubAnswers(_ => Task.FromResult(new AnswerResult("Ответ", AnswerKind.Generated)));
        using var processor = Create(answers, sender);

        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, 2, "faq:0", 77), TestContext.Current.CancellationToken);

        Assert.StartsWith("❓ ", Assert.Single(sender.Edits).Text, StringComparison.Ordinal);
        Assert.Equal(77, sender.Edits[0].MessageId);
        Assert.Equal("Ответ", sender.Messages[^1].Text);
        Assert.Empty(sender.Deleted);
        Assert.Single(sender.CallbackAnswers);
    }

    [Fact]
    public async Task Home_button_shows_the_inline_main_menu_in_place()
    {
        var sender = new RecordingSender();
        using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException()), sender);

        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, 2, "nav:home", 5), TestContext.Current.CancellationToken);
        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, "nav:home", 5), TestContext.Current.CancellationToken);

        Assert.Equal(2, sender.Edits.Count);
        Assert.DoesNotContain("adm:menu", CallbackData(sender.Markups[0]));
        Assert.Contains("adm:menu", CallbackData(sender.Markups[1]));
        Assert.Contains("nav:ask", CallbackData(sender.Markups[0]));
        Assert.Contains("nav:ask", CallbackData(sender.Markups[1]));
    }

    [Fact]
    public async Task Non_admin_cannot_use_admin_callbacks()
    {
        var sender = new RecordingSender();
        using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException()), sender);

        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, 2, "adm:status", 5), TestContext.Current.CancellationToken);

        Assert.Equal([AdminPanel.AccessDenied], sender.CallbackAnswers);
        Assert.Empty(sender.Messages);
    }

    [Fact]
    public async Task Upload_uses_one_progress_message_edited_to_the_result()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"tgaibot-up-{Guid.NewGuid():N}");
        try
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes("# Заголовок\nТекст <b> & документа.");
            var sender = new RecordingSender { Download = stream => stream.WriteAsync(bytes).AsTask() };
            using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException()), sender, documentsFolder: folder);

            await processor.ProcessAsync(new IncomingMessage(1, AdminId, null, new IncomingDocument("f", "a&b.md", 100)), TestContext.Current.CancellationToken);

            var progress = Assert.Single(sender.Sent);
            Assert.Contains("a&amp;b.md", progress.Text, StringComparison.Ordinal);
            Assert.Equal(2, sender.Edits.Count);
            Assert.All(sender.Edits, e => Assert.Equal(progress.MessageId, e.MessageId));
            Assert.Contains("индексирую", sender.Edits[0].Text, StringComparison.Ordinal);
            Assert.StartsWith("✅ «a&amp;b.md» добавлен", sender.Edits[1].Text, StringComparison.Ordinal);
            Assert.Contains("adm:docs", CallbackData(sender.Markups[^1]));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void Html_helpers_escape_and_strip_markup()
    {
        Assert.Equal("a&amp;b &lt;i&gt; &quot;x&quot;", AdminPanel.H("a&b <i> \"x\""));
        Assert.Equal("Статус <i> & ok", TelegramSender.StripHtml("<b>Статус</b> &lt;i&gt; &amp; ok"));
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
    public async Task Unexpected_send_failure_is_reported_instead_of_escaping()
    {
        var sender = new RecordingSender { FailSendCount = 1 };
        using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException("should not be asked")), sender);

        await processor.ProcessAsync(new IncomingMessage(1, 2, "/start"), TestContext.Current.CancellationToken);

        Assert.Contains(MessageProcessor.ErrorText, sender.Messages.Select(m => m.Text));
    }

    [Fact]
    public void Long_html_is_cut_outside_tags_and_closed()
    {
        var body = new string('я', 5000);
        var html = "<b>Заголовок</b>\n<blockquote expandable>" + body + "</blockquote>";
        var cut = TelegramSender.Truncate(html);

        Assert.True(cut.Length <= TelegramSender.MaxMessageLength);
        Assert.EndsWith("</blockquote>", cut, StringComparison.Ordinal);
        Assert.Contains("</b>", cut, StringComparison.Ordinal);
        Assert.DoesNotContain("<blockquote expandable>" + body, cut, StringComparison.Ordinal);

        var emoji = new string('а', 4094) + "\U0001F6E0" + "хвост";
        var emojiCut = TelegramSender.Truncate(emoji);
        Assert.True(emojiCut.Length <= TelegramSender.MaxMessageLength);
        Assert.DoesNotContain("\U0001F6E0", emojiCut, StringComparison.Ordinal);
        for (var i = 0; i < emojiCut.Length; i++)
        {
            if (char.IsHighSurrogate(emojiCut[i]))
            {
                Assert.True(i + 1 < emojiCut.Length && char.IsLowSurrogate(emojiCut[i + 1]));
            }
        }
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

        var emoji = new string('б', 4095) + "\U0001F6E0" + new string('в', 80);
        var emojiParts = TelegramSender.Split(emoji, TelegramSender.MaxMessageLength);
        Assert.Contains("\U0001F6E0", string.Concat(emojiParts), StringComparison.Ordinal);
        Assert.All(emojiParts, part =>
        {
            Assert.True(part.Length <= TelegramSender.MaxMessageLength);
            for (var i = 0; i < part.Length; i++)
            {
                if (char.IsHighSurrogate(part[i]))
                {
                    Assert.True(i + 1 < part.Length && char.IsLowSurrogate(part[i + 1]));
                }

                if (char.IsLowSurrogate(part[i]))
                {
                    Assert.True(i > 0 && char.IsHighSurrogate(part[i - 1]));
                }
            }
        });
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

    [Fact]
    public void Data_dir_moves_documents_databases_and_logs()
    {
        var resolved = EnvironmentAliases.Resolve(n => n == "DATA_DIR" ? "/data/" : null).ToDictionary();

        Assert.Equal("/data/documents", resolved["KnowledgeBase:SourceDirectory"]);
        Assert.Equal("/data/knowledge.db", resolved["KnowledgeBase:DatabasePath"]);
        Assert.Equal("/data/bot.db", resolved["KnowledgeBase:StateDatabasePath"]);
        Assert.Equal("/data/logs/tgaibot-.log", resolved["Serilog:WriteTo:1:Args:path"]);
    }

    private static StubAnswers TracedAnswers() => new(_ => Task.FromResult(new AnswerResult("Срок обучения — 4 года.", AnswerKind.Generated)
    {
        Trace = new AnswerTrace
        {
            Mode = AnswerMode.Economy,
            Route = "модель, найденные фрагменты",
            Model = "gpt://b1gsecretfolder/aliceai-llm/latest",
            ModelCalled = true,
            InputTokens = 580,
            CachedTokens = 0,
            OutputTokens = 32,
            CostRub = 0.33,
            FragmentsSent = 2,
            FragmentsTotal = 37,
            FragmentsFound = 2,
            FoundSources = ["«Буклет», страница 1"],
            CitedSources = ["«Буклет», страница 1"],
            Relevance = 1,
            Parts = 1,
            RelevantParts = 1,
            Verification = "пройдена",
        },
    }));

    [Fact]
    public async Task Service_info_is_off_by_default_even_for_admins()
    {
        var sender = new RecordingSender();
        using var processor = Create(TracedAnswers(), sender);

        await processor.ProcessAsync(new IncomingMessage(1, AdminId, "Какой срок?"), TestContext.Current.CancellationToken);

        Assert.Equal("Срок обучения — 4 года.", Assert.Single(sender.Messages).Text);
    }

    [Fact]
    public async Task Admin_toggle_adds_service_footer_only_for_that_admin_and_is_persisted()
    {
        var sender = new RecordingSender();
        using var processor = Create(TracedAnswers(), sender);

        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, "adm:svc", 50), TestContext.Current.CancellationToken);
        Assert.Contains("включена", sender.Edits[^1].Text, StringComparison.Ordinal);
        Assert.Equal("1", await State.GetAsync(AdminPanel.ServiceInfoKey(AdminId), TestContext.Current.CancellationToken));
        var menu = Assert.IsType<InlineKeyboardMarkup>(sender.Markups[^1]);
        Assert.Contains(menu.InlineKeyboard.SelectMany(r => r), b => b.Text == AdminPanel.ServiceInfoButton + ": вкл ✅");
        sender.Messages.Clear();

        await processor.ProcessAsync(new IncomingMessage(1, AdminId, "Какой срок?"), TestContext.Current.CancellationToken);
        Assert.Equal(2, sender.Messages.Count);
        Assert.Equal("Срок обучения — 4 года.", sender.Messages[0].Text);
        var footer = sender.Messages[1].Text;
        Assert.StartsWith("🛠 <b>Служебная информация</b>\nТокены: вход 580 (из кэша 0) · выход 32 · стоимость ≈ 0,33 ₽\n<blockquote expandable>", footer, StringComparison.Ordinal);
        Assert.DoesNotContain("<blockquote expandable>Токены:", footer, StringComparison.Ordinal);
        Assert.Contains("вход 580 (из кэша 0) · выход 32 · стоимость ≈ 0,33 ₽", footer, StringComparison.Ordinal);
        Assert.Contains("aliceai-llm/latest", footer, StringComparison.Ordinal);
        Assert.DoesNotContain("b1gsecretfolder", footer, StringComparison.Ordinal);
        Assert.Contains("Проверка ответа: пройдена", footer, StringComparison.Ordinal);
        Assert.Contains("Источники ответа: «Буклет», страница 1", footer, StringComparison.Ordinal);
        Assert.DoesNotContain("Буклет", sender.Messages[0].Text, StringComparison.Ordinal);

        // The other administrator did not switch it on.
        sender.Messages.Clear();
        await processor.ProcessAsync(new IncomingMessage(2, 12345, "Какой срок?"), TestContext.Current.CancellationToken);
        Assert.Single(sender.Messages);

        // Switching off again.
        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, "adm:svc", 50), TestContext.Current.CancellationToken);
        Assert.Contains("выключена", sender.Edits[^1].Text, StringComparison.Ordinal);
        sender.Messages.Clear();
        await processor.ProcessAsync(new IncomingMessage(1, AdminId, "Какой срок?"), TestContext.Current.CancellationToken);
        Assert.Single(sender.Messages);
    }

    [Fact]
    public async Task Regular_users_never_get_service_info()
    {
        var sender = new RecordingSender();
        using var processor = Create(TracedAnswers(), sender);
        const long user = 4242;

        // Even a forged setting for a regular user is ignored, and the toggle button is refused.
        await State.SetAsync(AdminPanel.ServiceInfoKey(user), "1", TestContext.Current.CancellationToken);
        await processor.HandleCallbackAsync(new IncomingCallback("c", 3, user, "adm:svc", 51), TestContext.Current.CancellationToken);
        Assert.Equal([AdminPanel.AccessDenied], sender.CallbackAnswers);

        await processor.ProcessAsync(new IncomingMessage(3, user, "Какой срок?"), TestContext.Current.CancellationToken);
        await processor.HandleCallbackAsync(new IncomingCallback("c2", 3, user, "faq:0", 52), TestContext.Current.CancellationToken);

        Assert.DoesNotContain(sender.Messages, m => m.Text.Contains("Служебная", StringComparison.Ordinal) || m.Text.Contains("blockquote", StringComparison.Ordinal));
        Assert.DoesNotContain(sender.Messages, m => m.Text.Contains("Токены", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Admin_menu_has_ask_button_that_edits_into_the_prompt_with_back_and_home()
    {
        var sender = new RecordingSender();
        var answers = new StubAnswers(q => Task.FromResult(new AnswerResult("ответ: " + q, AnswerKind.Generated)));
        using var processor = Create(answers, sender);
        var ct = TestContext.Current.CancellationToken;

        await processor.ProcessAsync(new IncomingMessage(1, AdminId, Menus.AdminButton), ct);
        var menu = CallbackData(sender.Markups[0]);
        Assert.Contains("adm:ask", menu);
        Assert.Equal(Menus.AskButton, Assert.IsType<InlineKeyboardMarkup>(sender.Markups[0])
            .InlineKeyboard.SelectMany(r => r).Single(b => b.CallbackData == "adm:ask").Text);

        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, "adm:ask", 100), ct);
        Assert.Equal(Menus.AskText, sender.Edits[^1].Text);
        Assert.Equal(100, sender.Edits[^1].MessageId);
        Assert.Equal(["adm:menu", "nav:home"], CallbackData(sender.Markups[^1]));

        sender.Messages.Clear();
        await processor.ProcessAsync(new IncomingMessage(1, AdminId, "Какой срок обучения?"), ct);
        Assert.Equal("ответ: Какой срок обучения?", Assert.Single(sender.Messages).Text);
        Assert.Equal(1, answers.Calls);
    }

    [Fact]
    public async Task Inline_ask_then_question_shows_service_info_when_the_admin_enabled_it()
    {
        var sender = new RecordingSender();
        using var processor = Create(TracedAnswers(), sender);
        var ct = TestContext.Current.CancellationToken;

        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, "adm:svc", 50), ct);
        sender.Messages.Clear();
        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, AdminId, "adm:ask", 50), ct);
        Assert.Equal(Menus.AskText, sender.Edits[^1].Text);

        sender.Messages.Clear();
        await processor.ProcessAsync(new IncomingMessage(1, AdminId, "Какой срок?"), ct);
        Assert.Equal(2, sender.Messages.Count);
        Assert.Equal("Срок обучения — 4 года.", sender.Messages[0].Text);
        Assert.Contains("Служебная информация", sender.Messages[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inline_home_ask_button_works_for_everyone()
    {
        var sender = new RecordingSender();
        var answers = new StubAnswers(q => Task.FromResult(new AnswerResult("ответ: " + q, AnswerKind.Generated)));
        using var processor = Create(answers, sender);
        var ct = TestContext.Current.CancellationToken;

        await processor.HandleCallbackAsync(new IncomingCallback("c", 1, 2, "nav:ask", 7), ct);
        Assert.Equal(Menus.AskText, sender.Edits[^1].Text);
        Assert.Equal(7, sender.Edits[^1].MessageId);
        Assert.Equal(["nav:home", "nav:home"], CallbackData(sender.Markups[^1]));

        sender.Messages.Clear();
        await processor.ProcessAsync(new IncomingMessage(1, 2, "Какой срок обучения?"), ct);
        Assert.Equal("ответ: Какой срок обучения?", Assert.Single(sender.Messages).Text);
        Assert.DoesNotContain(sender.Messages, m => m.Text.Contains("Служебная", StringComparison.Ordinal));
    }

    private static void AssertPersistentKeyboard(ReplyMarkup? markup, bool admin)
    {
        var keyboard = Assert.IsType<ReplyKeyboardMarkup>(markup);
        Assert.True(keyboard.IsPersistent);
        Assert.True(keyboard.ResizeKeyboard);
        Assert.False(keyboard.OneTimeKeyboard);
        var texts = keyboard.Keyboard.SelectMany(r => r).Select(b => b.Text).ToList();
        Assert.Contains(Menus.AskButton, texts);
        Assert.Contains(Menus.FeedbackButton, texts);
        if (admin)
        {
            Assert.Contains(Menus.AdminButton, texts);
        }
        else
        {
            Assert.DoesNotContain(Menus.AdminButton, texts);
        }
    }

    [Fact]
    public async Task Answers_re_attach_the_persistent_reply_keyboard_for_the_user_role()
    {
        var sender = new RecordingSender();
        var answers = new StubAnswers(_ => Task.FromResult(new AnswerResult("Срок обучения — 4 года.", AnswerKind.Generated)));
        using var processor = Create(answers, sender);
        var ct = TestContext.Current.CancellationToken;

        await processor.ProcessAsync(new IncomingMessage(1, 2, "Какой срок?"), ct);
        AssertPersistentKeyboard(Assert.Single(sender.Markups), admin: false);

        sender.Markups.Clear();
        sender.Messages.Clear();
        await processor.ProcessAsync(new IncomingMessage(2, AdminId, "Какой срок?"), ct);
        AssertPersistentKeyboard(Assert.Single(sender.Markups), admin: true);
    }

    [Fact]
    public async Task Ask_prompt_re_attaches_the_keyboard_and_may_replace_the_previous_holder()
    {
        var sender = new RecordingSender();
        using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException()), sender);
        var ct = TestContext.Current.CancellationToken;

        await processor.ProcessAsync(new IncomingMessage(1, AdminId, "/start", MessageId: 9), ct);
        var startId = sender.Sent[0].MessageId;
        await processor.ProcessAsync(new IncomingMessage(1, AdminId, Menus.AskButton, MessageId: 10), ct);

        Assert.Equal(Menus.AskText, sender.Messages[^1].Text);
        AssertPersistentKeyboard(sender.Markups[^1], admin: true);
        Assert.Contains(9, sender.Deleted);
        Assert.Contains(startId, sender.Deleted);
        Assert.Contains(10, sender.Deleted);
    }

    [Fact]
    public async Task Opening_an_inline_menu_does_not_drop_the_reply_keyboard_holder()
    {
        var sender = new RecordingSender();
        using var processor = Create(new StubAnswers(_ => throw new InvalidOperationException()), sender);
        var ct = TestContext.Current.CancellationToken;

        await processor.ProcessAsync(new IncomingMessage(1, AdminId, "/start", MessageId: 9), ct);
        var startId = sender.Sent[0].MessageId;
        sender.Deleted.Clear();
        await processor.ProcessAsync(new IncomingMessage(1, AdminId, Menus.FaqButton, MessageId: 10), ct);
        await processor.ProcessAsync(new IncomingMessage(1, AdminId, Menus.AdminButton, MessageId: 11), ct);

        Assert.Contains(10, sender.Deleted);
        Assert.Contains(11, sender.Deleted);
        Assert.DoesNotContain(startId, sender.Deleted);
        Assert.IsType<InlineKeyboardMarkup>(sender.Markups[^1]);
    }
}
