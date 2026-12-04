using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Ai;
using TgAiBot.Core.Answering;
using TgAiBot.Core.Configuration;
using TgAiBot.Tests.Infrastructure;

namespace TgAiBot.Tests.Answering;

public class AnswerServiceTests(KnowledgeBaseFixture fixture) : IClassFixture<KnowledgeBaseFixture>
{
    private AnswerService Create(IAiService ai, AnsweringOptions? options = null) =>
        new(fixture.Provider, fixture.Retriever, ai, new MemoryCache(new MemoryCacheOptions()),
            Options.Create(fixture.SearchOptions), Options.Create(options ?? new AnsweringOptions()),
            NullLogger<AnswerService>.Instance);

    [Fact]
    public async Task Missing_information_returns_canonical_reply_without_calling_the_model()
    {
        var ai = new FakeAiService();
        var result = await Create(ai).AnswerAsync("Сколько стоит общежитие?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.NoInformation, result.Kind);
        Assert.StartsWith(AnswerTexts.NoInformation, result.Text, StringComparison.Ordinal);
        Assert.Equal(0, ai.Calls);
    }

    [Fact]
    public async Task Unconfigured_model_returns_found_fragments_honestly()
    {
        var ai = new FakeAiService(configured: false);
        var result = await Create(ai).AnswerAsync("Сколько бюджетных мест?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Fragments, result.Kind);
        Assert.StartsWith(AnswerTexts.NotConfigured, result.Text, StringComparison.Ordinal);
        Assert.Contains("страница 1", result.Text, StringComparison.Ordinal);
        Assert.Equal(0, ai.Calls);
    }

    [Fact]
    public async Task Grounded_model_answer_gets_sources_and_is_cached()
    {
        var ai = new FakeAiService(_ => "Очная форма — 4 года, очно-заочная — 5 лет [1].");
        var service = Create(ai);

        var first = await service.AnswerAsync("Сколько лет учиться?", TestContext.Current.CancellationToken);
        var second = await service.AnswerAsync("сколько лет учиться", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Generated, first.Kind);
        Assert.Contains("Источники:", first.Text, StringComparison.Ordinal);
        Assert.Contains("[1] «", first.Text, StringComparison.Ordinal);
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
