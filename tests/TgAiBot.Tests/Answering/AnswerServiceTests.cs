using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Ai;
using TgAiBot.Core.Answering;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.State;
using TgAiBot.Tests.Infrastructure;

namespace TgAiBot.Tests.Answering;

public class AnswerServiceTests(KnowledgeBaseFixture fixture) : IClassFixture<KnowledgeBaseFixture>
{
    private readonly RecordingAlerts _alerts = new();

    private BotStateStore State { get; } = new(Options.Create(TestEnvironment.KnowledgeBaseOptions()), TimeProvider.System);

    private sealed class RecordingAlerts : IAdminAlerts
    {
        public List<string> Keys { get; } = [];

        public Task AlertAsync(string key, string message, CancellationToken cancellationToken)
        {
            Keys.Add(key);
            return Task.CompletedTask;
        }
    }

    /// <summary>Economy mode («Экономия ИИ») unless <paramref name="mode"/> says otherwise.</summary>
    private AnswerService Create(IAiService ai, AnsweringOptions? options = null, AnswerMode mode = AnswerMode.Economy,
        SearchOptions? search = null)
    {
        State.SetModeAsync(mode, CancellationToken.None).GetAwaiter().GetResult();
        return new(fixture.Provider, fixture.Retriever, ai, new MemoryCache(new MemoryCacheOptions()), State, _alerts,
            Options.Create(search ?? fixture.SearchOptions), Options.Create(options ?? new AnsweringOptions()),
            Options.Create(new YandexAiOptions()), NullLogger<AnswerService>.Instance);
    }

    [Fact]
    public async Task Mode_override_does_not_change_the_stored_mode()
    {
        var ai = new FakeAiService(_ => "В предоставленных документах нет информации по этому вопросу.");
        var service = Create(ai, mode: AnswerMode.Full);
        var ct = TestContext.Current.CancellationToken;

        var result = await service.AnswerAsync("Есть ли общежитие?", ct, AnswerMode.Economy);

        Assert.Equal(AnswerMode.Economy, result.Trace!.Mode);
        Assert.Equal(AnswerMode.Full, await State.GetModeAsync(ct));
    }

    [Fact]
    public async Task Full_mode_sends_the_whole_knowledge_base_as_stable_system_message()
    {
        var ai = new FakeAiService(_ => "Практика — в Минпромторге [16].");
        var service = Create(ai, mode: AnswerMode.Full);

        var result = await service.AnswerAsync("Где практика?", TestContext.Current.CancellationToken);
        var system = ai.LastMessages![0].Content;
        await service.AnswerAsync("Есть ли общежитие?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Generated, result.Kind);
        Assert.DoesNotContain("Источники", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("[16]", result.Text, StringComparison.Ordinal);
        Assert.NotEmpty(result.Trace!.CitedSources);
        Assert.Equal(fixture.Provider.Current.Chunks.Count, System.Text.RegularExpressions.Regex.Matches(system, @"^\[\d+\] \(", System.Text.RegularExpressions.RegexOptions.Multiline).Count);
        Assert.Contains("Конкурент (другой вуз", system, StringComparison.Ordinal);
        Assert.Equal(system, ai.LastMessages![0].Content);
        Assert.Equal("Вопрос пользователя: Есть ли общежитие?", ai.LastMessages[1].Content);
        Assert.Equal(2, ai.Calls);
        var stats = await State.GetStatisticsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, stats.Questions);
        Assert.Equal(2, stats.AiCalls);
        Assert.True(stats.CostRub > 0);
    }

    [Fact]
    public async Task Full_mode_calls_the_model_even_when_search_finds_nothing()
    {
        var ai = new FakeAiService(_ => AnswerTexts.NoInformation + ".");
        var result = await Create(ai, mode: AnswerMode.Full).AnswerAsync("Есть ли общежитие?", TestContext.Current.CancellationToken);

        Assert.Equal(1, ai.Calls);
        Assert.StartsWith(AnswerTexts.NoInformation, result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Full_mode_rejected_answer_falls_back_to_search_fragments()
    {
        var ai = new FakeAiService(_ => "Бюджетных мест 999 [1].");
        var result = await Create(ai, mode: AnswerMode.Full).AnswerAsync("Сколько бюджетных мест?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Fragments, result.Kind);
        Assert.StartsWith(AnswerTexts.AnswerRejected, result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Answer_without_markers_is_retried_once_and_accepted_when_the_retry_cites()
    {
        var ai = new FakeAiService(messages => messages.Any(m => m.Role == "assistant")
            ? "Бюджетные места есть, число не указано [1]."
            : "Бюджетные места есть, но число не указано.");
        var result = await Create(ai, mode: AnswerMode.Full).AnswerAsync("Сколько бюджетных мест?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Generated, result.Kind);
        Assert.Equal(2, ai.Calls);
        Assert.Contains("число не указано", result.Text, StringComparison.Ordinal);
        Assert.Contains("повторного", result.Trace!.Verification, StringComparison.Ordinal);
        Assert.Equal(2000, result.Trace.InputTokens);
        Assert.Equal(PromptBuilder.CitationReminder, ai.LastMessages![^1].Content);
    }

    [Fact]
    public async Task Answer_without_markers_falls_back_after_one_failed_retry()
    {
        var ai = new FakeAiService(_ => "Бюджетные места есть, но число не указано.");
        var result = await Create(ai, mode: AnswerMode.Full).AnswerAsync("Сколько бюджетных мест?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Fragments, result.Kind);
        Assert.Equal(2, ai.Calls);
    }

    [Fact]
    public async Task Retry_can_be_turned_off()
    {
        var ai = new FakeAiService(_ => "Бюджетные места есть, но число не указано.");
        var result = await Create(ai, new AnsweringOptions { RetryOnMissingCitations = false }, AnswerMode.Full)
            .AnswerAsync("Сколько бюджетных мест?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Fragments, result.Kind);
        Assert.Equal(1, ai.Calls);
    }

    [Theory]
    [InlineData("Откуда ты берёшь информацию? Назови документ и слайд.")]
    [InlineData("На какой странице написано про партнёров?")]
    [InlineData("откуда у тебя эти данные")]
    [InlineData("Покажи источник информации")]
    public async Task Questions_about_sources_get_a_fixed_reply_without_the_model(string question)
    {
        var ai = new FakeAiService();
        var result = await Create(ai, mode: AnswerMode.Full).AnswerAsync(question, TestContext.Current.CancellationToken);

        Assert.Equal(0, ai.Calls);
        Assert.Equal(AnswerTexts.SourcesNotShown, result.Text);
        Assert.DoesNotContain(".pptx", result.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Откуда можно получить информацию о приёме?")]
    [InlineData("Сколько стоит обучение?")]
    [InlineData("Откуда добираться до университета?")]
    public void Ordinary_questions_are_not_source_questions(string question) =>
        Assert.False(SourceQuestionDetector.IsSourceQuestion(question));

    [Fact]
    public async Task Payment_error_alerts_admins_and_falls_back()
    {
        var ai = new FakeAiService { Failure = AiErrorKind.PaymentRequired };
        var result = await Create(ai, mode: AnswerMode.Full).AnswerAsync("Сколько бюджетных мест?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Fragments, result.Kind);
        Assert.StartsWith(AnswerTexts.ModelPaymentProblem, result.Text, StringComparison.Ordinal);
        Assert.Equal(["ai-PaymentRequired"], _alerts.Keys);
    }

    [Fact]
    public async Task Full_mode_over_the_size_limit_uses_search()
    {
        var ai = new FakeAiService();
        var result = await Create(ai, new AnsweringOptions { MaxFullContextChars = 1000 }, AnswerMode.Full)
            .AnswerAsync("Есть ли общежитие?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.NoInformation, result.Kind);
        Assert.Equal(0, ai.Calls);
    }

    [Fact]
    public async Task Missing_information_with_fallback_disabled_does_not_call_the_model()
    {
        var ai = new FakeAiService();
        var result = await Create(ai, search: new SearchOptions { EconomyFallbackToFull = false })
            .AnswerAsync("Сколько стоит общежитие?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.NoInformation, result.Kind);
        Assert.StartsWith(AnswerTexts.NoInformation, result.Text, StringComparison.Ordinal);
        Assert.Equal(0, ai.Calls);
    }

    [Fact]
    public async Task Economy_mode_falls_back_to_full_context_when_search_finds_nothing()
    {
        var ai = new FakeAiService(_ => AnswerTexts.NoInformation + ".");
        var result = await Create(ai).AnswerAsync("Сколько стоит общежитие?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Generated, result.Kind);
        Assert.Equal(1, ai.Calls);
        Assert.Equal(AnswerService.EconomyFallbackRoute, result.Trace!.Route);
        Assert.Equal(fixture.Provider.Current.Chunks.Count, result.Trace.FragmentsSent);
        Assert.Equal(0, result.Trace.FragmentsFound);
        Assert.Equal(AnswerMode.Economy, result.Trace.Mode);
        Assert.StartsWith(AnswerTexts.NoInformation, result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Источники", result.Text, StringComparison.Ordinal);
        var system = ai.LastMessages![0].Content;
        Assert.Equal(fixture.Provider.Current.Chunks.Count,
            System.Text.RegularExpressions.Regex.Matches(system, @"^\[\d+\] \(", System.Text.RegularExpressions.RegexOptions.Multiline).Count);
        Assert.Equal("Вопрос пользователя: Сколько стоит общежитие?", ai.LastMessages[1].Content);
    }

    [Fact]
    public async Task Economy_fallback_applies_when_every_part_of_a_compound_question_is_missing()
    {
        var ai = new FakeAiService(_ => AnswerTexts.NoInformation + ".");
        var result = await Create(ai).AnswerAsync("Есть ли общежитие и какая стипендия?", TestContext.Current.CancellationToken);

        Assert.Equal(1, ai.Calls);
        Assert.Equal(AnswerService.EconomyFallbackRoute, result.Trace!.Route);
        Assert.True(result.Trace.Parts >= 2);
        Assert.Equal(0, result.Trace.RelevantParts);
        Assert.Equal(fixture.Provider.Current.Chunks.Count, result.Trace.FragmentsSent);
    }

    [Fact]
    public async Task Economy_does_not_fall_back_to_full_when_only_some_parts_are_missing()
    {
        var ai = new FakeAiService(_ => "Очная форма — 4 года, очно-заочная — 5 лет [1].");
        var result = await Create(ai).AnswerAsync("Сколько длится обучение и есть ли общежитие?", TestContext.Current.CancellationToken);

        Assert.Equal(1, ai.Calls);
        Assert.NotEqual(AnswerService.EconomyFallbackRoute, result.Trace!.Route);
        Assert.True(result.Trace.FragmentsSent < fixture.Provider.Current.Chunks.Count);
        Assert.Contains("общежитие»: " + AnswerTexts.NoInformation, result.Text, StringComparison.Ordinal);
        Assert.Contains("в документах не найдено", ai.LastMessages![1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unconfigured_model_returns_found_fragments_honestly()
    {
        var ai = new FakeAiService(configured: false);
        var result = await Create(ai).AnswerAsync("Сколько бюджетных мест?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Fragments, result.Kind);
        Assert.StartsWith(AnswerTexts.NotConfigured, result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("страница", result.Text, StringComparison.Ordinal);
        Assert.Equal(0, ai.Calls);
    }

    [Fact]
    public async Task Grounded_model_answer_has_no_sources_in_text_but_in_trace_and_is_cached()
    {
        var ai = new FakeAiService(_ => "Очная форма — 4 года, очно-заочная — 5 лет [1].");
        var service = Create(ai);

        var first = await service.AnswerAsync("Сколько лет учиться?", TestContext.Current.CancellationToken);
        var second = await service.AnswerAsync("сколько лет учиться", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Generated, first.Kind);
        Assert.Equal("Очная форма — 4 года, очно-заочная — 5 лет.", first.Text);
        Assert.DoesNotContain("Источники", first.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("«", first.Text, StringComparison.Ordinal);
        Assert.NotEmpty(first.Trace!.CitedSources);
        Assert.Equal(first.Text, second.Text);
        Assert.Equal(first.Trace.CitedSources, second.Trace!.CitedSources);
        Assert.True(second.FromCache);
        Assert.Equal(1, ai.Calls);
        Assert.Contains(ai.LastMessages!, m => m.Role == "system" && m.Content.Contains(AnswerTexts.NoInformation, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Hallucinated_number_falls_back_to_fragments()
    {
        var ai = new FakeAiService(_ => "Обучение длится 7 лет [1].");
        var result = await Create(ai).AnswerAsync("Сколько лет учиться?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Fragments, result.Kind);
        Assert.StartsWith(AnswerTexts.AnswerRejected, result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("7 лет", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Model_failure_falls_back_to_fragments()
    {
        var ai = new FakeAiService { Failure = AiErrorKind.Timeout };
        var result = await Create(ai).AnswerAsync("Где проходит практика?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Fragments, result.Kind);
        Assert.StartsWith(AnswerTexts.ModelUnavailable, result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Partial_question_marks_the_missing_part()
    {
        var ai = new FakeAiService(_ => "Бюджетные места есть [1].");
        var result = await Create(ai).AnswerAsync("Сколько бюджетных мест и есть ли общежитие?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Generated, result.Kind);
        Assert.Contains("общежитие»: " + AnswerTexts.NoInformation, result.Text, StringComparison.Ordinal);
        Assert.Contains("в документах не найдено", ai.LastMessages![1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Competitor_rows_are_not_sent_for_a_guu_question()
    {
        var ai = new FakeAiService();
        await Create(ai).AnswerAsync("Сколько бюджетных мест?", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("Конкурент (другой вуз", ai.LastMessages![1].Content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("")]
    public async Task Empty_question_is_rejected(string question)
    {
        var result = await Create(new FakeAiService()).AnswerAsync(question, TestContext.Current.CancellationToken);
        Assert.Equal(AnswerKind.InvalidQuestion, result.Kind);
    }

    [Fact]
    public async Task Too_long_question_is_rejected()
    {
        var result = await Create(new FakeAiService(), new AnsweringOptions { MaxQuestionLength = 20 })
            .AnswerAsync(new string('а', 21), TestContext.Current.CancellationToken);
        Assert.Equal(AnswerKind.InvalidQuestion, result.Kind);
    }
}
