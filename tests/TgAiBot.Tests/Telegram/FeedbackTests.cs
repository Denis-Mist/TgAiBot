using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Telegram.Bot.Types.ReplyMarkups;
using TgAiBot.Core.Answering;
using TgAiBot.Core.Billing;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;
using TgAiBot.Core.KnowledgeBase;
using TgAiBot.Core.State;
using TgAiBot.Host.Configuration;
using TgAiBot.Host.Telegram;
using TgAiBot.Tests.Infrastructure;

namespace TgAiBot.Tests.Telegram;

public class FeedbackTests(KnowledgeBaseFixture fixture) : IClassFixture<KnowledgeBaseFixture>, IDisposable
{
    private const long AdminA = TelegramHostTests.AdminId;
    private const long AdminB = 12345;
    private const long UserId = 2;
    private const long UserChat = 1;

    private readonly KnowledgeBaseOptions _stateOptions = TestEnvironment.KnowledgeBaseOptions();
    private readonly List<IDisposable> _dispose = [];

    public void Dispose()
    {
        foreach (var item in _dispose)
        {
            item.Dispose();
        }

        try
        {
            File.Delete(_stateOptions.StateDatabasePath);
        }
        catch (IOException)
        {
        }
    }

    private sealed class CountingAnswers : IAnswerService
    {
        public int Calls;

        public Task<AnswerResult> AnswerAsync(string question, CancellationToken cancellationToken, AnswerMode? mode = null)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new AnswerResult("ai:" + question, AnswerKind.Generated));
        }
    }

    private (MessageProcessor Processor, IFeedbackStore Store, TelegramHostTests.RecordingSender Sender, CountingAnswers Answers, FakeTimeProvider Time)
        Create(FeedbackOptions? options = null, TimeProvider? time = null)
    {
        var clock = time as FakeTimeProvider ?? new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 14, 30, 0, TimeSpan.Zero));
        var telegram = Options.Create(new TelegramOptions { AdminIds = $"{AdminA}, {AdminB}" });
        var feedbackOptions = Options.Create(options ?? new FeedbackOptions());
        var store = new FeedbackStore(Options.Create(_stateOptions), clock);
        var library = new DocumentLibrary(
            fixture.Provider,
            [new MarkdownExtractor(NullLogger<MarkdownExtractor>.Instance)],
            Options.Create(fixture.KnowledgeOptions),
            NullLogger<DocumentLibrary>.Instance);
        var state = new BotStateStore(Options.Create(_stateOptions), clock);
        var panel = new AdminPanel(
            telegram, Options.Create(new BillingOptions()), Options.Create(new YandexAiOptions()), feedbackOptions,
            Options.Create(new SearchOptions()),
            fixture.Provider, library, state, store, new FakeAiService(configured: false),
            new UnconfiguredBilling(), NullLogger<AdminPanel>.Instance);
        var sender = new TelegramHostTests.RecordingSender();
        var answers = new CountingAnswers();
        var processor = new MessageProcessor(
            answers, sender, panel, store, telegram, feedbackOptions, clock, NullLogger<MessageProcessor>.Instance);
        _dispose.Add(processor);
        _dispose.Add(store);
        _dispose.Add(state);
        return (processor, store, sender, answers, clock);
    }

    private sealed class UnconfiguredBilling : IBillingClient
    {
        public bool IsConfigured => false;

        public Task<BillingBalance> GetBalanceAsync(CancellationToken cancellationToken) => throw new BillingException("n/a");
    }

    private static IncomingMessage UserText(string text, int messageId = 20, bool photo = false, IncomingDocument? document = null) =>
        new(UserChat, UserId, text, document, messageId, "Иван", "Петров", "ivan", null, photo);

    private static IReadOnlyList<string> CallbackData(ReplyMarkup? markup) =>
        markup is InlineKeyboardMarkup inline
            ? [.. inline.InlineKeyboard.SelectMany(r => r).Select(b => b.CallbackData ?? "")]
            : [];

    [Fact]
    public void Main_keyboard_and_inline_home_include_feedback_for_regular_users()
    {
        var keyboard = Menus.MainKeyboard(isAdmin: false);
        Assert.Contains(Menus.FeedbackButton, keyboard.Keyboard.SelectMany(r => r).Select(b => b.Text));
        Assert.DoesNotContain(Menus.AdminButton, keyboard.Keyboard.SelectMany(r => r).Select(b => b.Text));
        Assert.Contains("nav:feedback", CallbackData(Menus.Home(isAdmin: false)));
    }

    [Fact]
    public async Task Feedback_button_does_not_call_the_model_and_forwards_an_escaped_message_to_all_admins()
    {
        var (processor, store, sender, answers, _) = Create();
        var ct = TestContext.Current.CancellationToken;

        await processor.ProcessAsync(UserText(Menus.FeedbackButton), ct);
        Assert.Contains("Обратная связь", sender.Messages[^1].Text, StringComparison.Ordinal);
        Assert.Contains("fb:cancel", CallbackData(sender.Markups[^1]));
        Assert.Equal(0, answers.Calls);

        await processor.ProcessAsync(UserText("Привет <b>всем</b> & коту"), ct);

        Assert.Equal(0, answers.Calls);
        Assert.Equal(FeedbackFormatter.Confirmation, sender.Messages.Last(m => m.ChatId == UserChat).Text);
        var toAdmins = sender.Messages.Where(m => m.ChatId is AdminA or AdminB).Select(m => m.Text).ToList();
        Assert.Equal(2, toAdmins.Count);
        Assert.All(toAdmins, text =>
        {
            Assert.Contains("Иван Петров", text, StringComparison.Ordinal);
            Assert.Contains("@ivan", text, StringComparison.Ordinal);
            Assert.Contains("<code>2</code>", text, StringComparison.Ordinal);
            Assert.Contains("04.12.2026 17:30", text, StringComparison.Ordinal);
            Assert.Contains("(МСК)", text, StringComparison.Ordinal);
            Assert.Contains("Привет &lt;b&gt;всем&lt;/b&gt; &amp; коту", text, StringComparison.Ordinal);
            Assert.DoesNotContain("<b>всем</b>", text, StringComparison.Ordinal);
        });
        Assert.Contains(sender.Markups, m => CallbackData(m).Contains("fb:reply:1"));
        Assert.Equal(1, await store.CountUnansweredAsync(ct));
    }

    [Fact]
    public async Task Photo_caption_is_accepted_as_feedback_and_the_media_is_copied()
    {
        var (processor, _, sender, answers, _) = Create();
        var ct = TestContext.Current.CancellationToken;
        await processor.ProcessAsync(UserText(Menus.FeedbackButton), ct);
        await processor.ProcessAsync(UserText("Смотрите фото", messageId: 55, photo: true), ct);

        Assert.Equal(0, answers.Calls);
        Assert.Contains(sender.Messages, m => m.ChatId == AdminA && m.Text.Contains("Смотрите фото", StringComparison.Ordinal));
        Assert.Contains(sender.Messages, m => m.ChatId == AdminA && m.Text.Contains("приложено фото", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, sender.Copied.Count);
        Assert.All(sender.Copied, c => Assert.Equal(55, c.MessageId));
    }

    [Fact]
    public async Task Rate_limit_and_max_length_are_enforced()
    {
        var (processor, _, sender, answers, _) = Create(new FeedbackOptions { MaxMessagesPerHour = 2, MaxMessageLength = 20 });
        var ct = TestContext.Current.CancellationToken;

        await processor.ProcessAsync(UserText(Menus.FeedbackButton), ct);
        await processor.ProcessAsync(UserText("один"), ct);
        await processor.ProcessAsync(UserText(Menus.FeedbackButton), ct);
        await processor.ProcessAsync(UserText(new string('я', 21)), ct);
        Assert.Contains(FeedbackFormatter.TooLong(20), sender.Messages.Select(m => m.Text));

        await processor.ProcessAsync(UserText("два"), ct);
        sender.Messages.Clear();
        await processor.ProcessAsync(UserText(Menus.FeedbackButton), ct);
        Assert.Equal(FeedbackFormatter.RateLimited, sender.Messages[^1].Text);
        Assert.Equal(0, answers.Calls);
    }

    [Fact]
    public async Task Session_expires_and_the_next_text_goes_to_the_model()
    {
        var (processor, _, sender, answers, time) = Create(new FeedbackOptions { SessionTimeoutMinutes = 10 });
        var ct = TestContext.Current.CancellationToken;
        await processor.ProcessAsync(UserText(Menus.FeedbackButton), ct);
        time.Advance(TimeSpan.FromMinutes(11));
        await processor.ProcessAsync(UserText("Какой срок обучения?"), ct);

        Assert.Equal(1, answers.Calls);
        Assert.Contains(sender.Messages, m => m.Text == "ai:Какой срок обучения?");
        Assert.DoesNotContain(sender.Messages, m => m.ChatId == AdminA && m.Text.Contains("Обращение", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancel_returns_to_the_menu_without_sending_a_ticket()
    {
        var (processor, store, sender, answers, _) = Create();
        var ct = TestContext.Current.CancellationToken;
        await processor.HandleCallbackAsync(new IncomingCallback("c", UserChat, UserId, "nav:feedback", 7), ct);
        await processor.HandleCallbackAsync(new IncomingCallback("c2", UserChat, UserId, "fb:cancel", 7), ct);

        Assert.Contains(FeedbackFormatter.Cancelled, sender.Messages[^1].Text, StringComparison.Ordinal);
        Assert.Equal(0, await store.CountUnansweredAsync(ct));
        await processor.ProcessAsync(UserText("обычный вопрос"), ct);
        Assert.Equal(1, answers.Calls);
    }

    [Fact]
    public async Task Admin_session_reply_with_media_is_refused_and_the_ticket_stays_open()
    {
        var (processor, store, sender, answers, _) = Create();
        var ct = TestContext.Current.CancellationToken;
        await processor.ProcessAsync(UserText(Menus.FeedbackButton), ct);
        await processor.ProcessAsync(UserText("Нужна помощь"), ct);
        sender.Messages.Clear();
        await processor.HandleCallbackAsync(new IncomingCallback("r", AdminA, AdminA, "fb:reply:1"), ct);
        await processor.ProcessAsync(new IncomingMessage(AdminA, AdminA, "смотрите видео", HasMedia: true), ct);

        Assert.Equal(0, answers.Calls);
        Assert.Contains(sender.Messages, m => m.ChatId == AdminA && m.Text == FeedbackFormatter.ReplyEmpty);
        Assert.DoesNotContain(sender.Messages, m => m.ChatId == UserChat);
        Assert.Equal(1, await store.CountUnansweredAsync(ct));
    }

    [Fact]
    public async Task Admin_reply_button_and_native_reply_are_delivered_to_the_user()
    {
        var (processor, store, sender, answers, _) = Create();
        var ct = TestContext.Current.CancellationToken;
        await processor.ProcessAsync(UserText(Menus.FeedbackButton), ct);
        await processor.ProcessAsync(UserText("Нужна помощь"), ct);
        var forward = sender.Sent.First(s => s.ChatId == AdminA && s.Text.Contains("Обращение #", StringComparison.Ordinal));

        sender.Messages.Clear();
        await processor.HandleCallbackAsync(new IncomingCallback("r", AdminA, AdminA, "fb:reply:1"), ct);
        Assert.Contains(FeedbackFormatter.ReplyPrompt, sender.Messages[^1].Text, StringComparison.Ordinal);
        await processor.ProcessAsync(new IncomingMessage(AdminA, AdminA, "Здравствуйте, ответим завтра"), ct);

        Assert.Equal(0, answers.Calls);
        Assert.Contains(sender.Messages, m => m.ChatId == UserChat && m.Text.Contains("Ответ от администратора", StringComparison.Ordinal)
            && m.Text.Contains("Здравствуйте, ответим завтра", StringComparison.Ordinal));
        Assert.Contains(sender.Messages, m => m.ChatId == AdminA && m.Text == FeedbackFormatter.ReplySent);
        Assert.Equal(0, await store.CountUnansweredAsync(ct));

        // After a "restart" (new processor, same store) a native Telegram reply still works.
        var (processor2, store2, sender2, answers2, _) = Create();
        await processor2.ProcessAsync(UserText(Menus.FeedbackButton, messageId: 30), ct);
        await processor2.ProcessAsync(UserText("Второй вопрос", messageId: 31), ct);
        var secondForward = sender2.Sent.First(s => s.ChatId == AdminB && s.Text.Contains("Обращение #2", StringComparison.Ordinal));
        sender2.Messages.Clear();
        await processor2.ProcessAsync(new IncomingMessage(
            AdminB, AdminB, "Ответ реплаем", MessageId: 80, ReplyToMessageId: secondForward.MessageId), ct);
        Assert.Equal(0, answers2.Calls);
        Assert.Contains(sender2.Messages, m => m.ChatId == UserChat && m.Text.Contains("Ответ реплаем", StringComparison.Ordinal));
        Assert.Equal(0, await store2.CountUnansweredAsync(ct));
    }

    [Fact]
    public async Task Native_reply_with_a_photo_is_refused_and_the_ticket_stays_open()
    {
        var (processor, store, sender, answers, _) = Create();
        var ct = TestContext.Current.CancellationToken;
        await processor.ProcessAsync(UserText(Menus.FeedbackButton), ct);
        await processor.ProcessAsync(UserText("Нужна помощь"), ct);
        var forward = sender.Sent.First(s => s.ChatId == AdminA && s.Text.Contains("Обращение #", StringComparison.Ordinal));
        sender.Messages.Clear();

        await processor.ProcessAsync(new IncomingMessage(
            AdminA, AdminA, "смотри фото", MessageId: 80, ReplyToMessageId: forward.MessageId, HasMedia: true), ct);

        Assert.Equal(0, answers.Calls);
        Assert.Contains(sender.Messages, m => m.ChatId == AdminA && m.Text == FeedbackFormatter.ReplyEmpty);
        Assert.DoesNotContain(sender.Messages, m => m.ChatId == UserChat);
        Assert.Equal(1, await store.CountUnansweredAsync(ct));
    }

    [Fact]
    public async Task Reply_to_the_copied_photo_reaches_the_user()
    {
        var (processor, store, sender, answers, _) = Create();
        var ct = TestContext.Current.CancellationToken;
        await processor.ProcessAsync(UserText(Menus.FeedbackButton), ct);
        await processor.ProcessAsync(UserText("Смотрите", messageId: 55, photo: true), ct);
        var copyId = sender.Copied.First(c => c.ToChatId == AdminA).CopyId;

        sender.Messages.Clear();
        await processor.ProcessAsync(new IncomingMessage(AdminA, AdminA, "Вижу фото", MessageId: 90, ReplyToMessageId: copyId), ct);

        Assert.Equal(0, answers.Calls);
        Assert.Contains(sender.Messages, m => m.ChatId == UserChat && m.Text.Contains("Вижу фото", StringComparison.Ordinal));
        Assert.Equal(0, await store.CountUnansweredAsync(ct));
    }

    [Fact]
    public async Task Failed_delivery_keeps_the_ticket_unanswered()
    {
        var (processor, store, sender, answers, _) = Create();
        var ct = TestContext.Current.CancellationToken;
        await processor.ProcessAsync(UserText(Menus.FeedbackButton), ct);
        await processor.ProcessAsync(UserText("Нужна помощь"), ct);
        sender.UndeliverableChatId = UserChat;
        sender.Messages.Clear();

        await processor.HandleCallbackAsync(new IncomingCallback("r", AdminA, AdminA, "fb:reply:1"), ct);
        await processor.ProcessAsync(new IncomingMessage(AdminA, AdminA, "Ответ, который не дойдёт"), ct);

        Assert.Equal(0, answers.Calls);
        Assert.Contains(sender.Messages, m => m.ChatId == AdminA && m.Text == FeedbackFormatter.ReplyNotDelivered);
        Assert.DoesNotContain(sender.Messages, m => m.ChatId == UserChat && m.Text.Contains("Ответ от администратора", StringComparison.Ordinal));
        Assert.Equal(1, await store.CountUnansweredAsync(ct));

        sender.UndeliverableChatId = null;
        sender.Messages.Clear();
        await processor.HandleCallbackAsync(new IncomingCallback("r2", AdminA, AdminA, "fb:reply:1"), ct);
        await processor.ProcessAsync(new IncomingMessage(AdminA, AdminA, "Теперь дойдёт"), ct);
        Assert.Contains(sender.Messages, m => m.ChatId == UserChat && m.Text.Contains("Теперь дойдёт", StringComparison.Ordinal));
        Assert.Equal(0, await store.CountUnansweredAsync(ct));
    }

    [Fact]
    public async Task Admin_inbox_lists_unanswered_tickets()
    {
        var (processor, _, sender, _, _) = Create();
        var ct = TestContext.Current.CancellationToken;
        await processor.ProcessAsync(UserText(Menus.FeedbackButton), ct);
        await processor.ProcessAsync(UserText("Есть ли общежитие?"), ct);

        sender.Messages.Clear();
        sender.Markups.Clear();
        await processor.HandleCallbackAsync(new IncomingCallback("m", AdminA, AdminA, "adm:menu"), ct);
        var menu = Assert.IsType<InlineKeyboardMarkup>(sender.Markups[^1]);
        Assert.Contains(menu.InlineKeyboard.SelectMany(r => r), b => b.Text == "📬 Обращения (1)" && b.CallbackData == "adm:inbox");

        await processor.HandleCallbackAsync(new IncomingCallback("i", AdminA, AdminA, "adm:inbox"), ct);
        var inbox = sender.Messages[^1].Text;
        Assert.Contains("Неотвеченных: 1", inbox, StringComparison.Ordinal);
        Assert.Contains("Есть ли общежитие?", inbox, StringComparison.Ordinal);
        Assert.Contains("fb:reply:1", CallbackData(sender.Markups[^1]));
    }
}
