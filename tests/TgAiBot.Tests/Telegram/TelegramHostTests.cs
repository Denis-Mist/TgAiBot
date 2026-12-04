using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Answering;
using TgAiBot.Host.Configuration;
using TgAiBot.Host.Infrastructure;
using TgAiBot.Host.Telegram;

namespace TgAiBot.Tests.Telegram;

public class TelegramHostTests
{
    private sealed class RecordingSender : ITelegramSender
    {
        public List<(long ChatId, string Text)> Messages { get; } = [];

        public int Typing { get; private set; }

        public Task SendTextAsync(long chatId, string text, CancellationToken cancellationToken)
        {
            lock (Messages)
            {
                Messages.Add((chatId, text));
            }

            return Task.CompletedTask;
        }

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

    private static MessageProcessor Create(IAnswerService answers, ITelegramSender sender, int perMinute = 6) =>
        new(answers, sender, Options.Create(new TelegramOptions { UserRequestsPerMinute = perMinute }), NullLogger<MessageProcessor>.Instance);

    [Theory]
    [InlineData("/start", MessageProcessor.StartText)]
    [InlineData("/help", MessageProcessor.HelpText)]
    [InlineData("/reset", MessageProcessor.ResetText)]
    [InlineData("/start@Valera_He1per_BOT", MessageProcessor.StartText)]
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
