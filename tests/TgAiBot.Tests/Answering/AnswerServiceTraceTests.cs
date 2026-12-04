using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Ai;
using TgAiBot.Core.Answering;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.State;
using TgAiBot.Tests.Infrastructure;

namespace TgAiBot.Tests.Answering;

/// <summary>The service information (<see cref="AnswerTrace"/>) attached to answers.</summary>
public class AnswerServiceTraceTests(KnowledgeBaseFixture fixture) : IClassFixture<KnowledgeBaseFixture>
{
    private BotStateStore State { get; } = new(Options.Create(TestEnvironment.KnowledgeBaseOptions()), TimeProvider.System);

    private sealed class NoAlerts : IAdminAlerts
    {
        public Task AlertAsync(string key, string message, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private AnswerService Create(IAiService ai, AnswerMode mode, SearchOptions? search = null)
    {
        State.SetModeAsync(mode, CancellationToken.None).GetAwaiter().GetResult();
        return new(fixture.Provider, fixture.Retriever, ai, new MemoryCache(new MemoryCacheOptions()), State, new NoAlerts(),
            Options.Create(search ?? fixture.SearchOptions), Options.Create(new AnsweringOptions()),
            Options.Create(new YandexAiOptions()), NullLogger<AnswerService>.Instance);
    }

    [Fact]
    public async Task Economy_answer_reports_tokens_cost_fragments_sources_and_verification()
    {
        var service = Create(new FakeAiService(_ => "Срок обучения — 4 года [1]."), AnswerMode.Economy);
        var result = await service.AnswerAsync("Какой срок обучения?", TestContext.Current.CancellationToken);

        var trace = Assert.IsType<AnswerTrace>(result.Trace);
        Assert.Equal(AnswerKind.Generated, result.Kind);
        Assert.Equal(AnswerMode.Economy, trace.Mode);
        Assert.Equal("fake-model", trace.Model);
        Assert.True(trace.ModelCalled);
        Assert.Equal(1000, trace.InputTokens);
        Assert.Equal(800, trace.CachedTokens);
        Assert.Equal(50, trace.OutputTokens);
        Assert.Equal((1000 * 0.5 + 50 * 1.2) / 1000, trace.CostRub, 6);
        Assert.InRange(trace.FragmentsSent, 1, fixture.SearchOptions.MaxChunks);
        Assert.True(trace.FragmentsFound >= trace.FragmentsSent);
        Assert.Equal(fixture.Provider.Current.Chunks.Count, trace.FragmentsTotal);
        Assert.NotEmpty(trace.FoundSources);
        Assert.Single(trace.CitedSources);
        Assert.True(trace.Relevance > 0);
        Assert.Equal("пройдена", trace.Verification);
        Assert.False(trace.FromCache);
        Assert.NotNull(trace.ModelElapsed);
    }

    [Fact]
    public async Task Follow_up_part_about_a_competitor_is_searched_with_competitors_allowed()
    {
        var ai = new FakeAiService(_ => "ГУУ отличается практической направленностью [1], в МИСИС обучение стоит 390 000 рублей [2].");
        var service = Create(ai, AnswerMode.Economy);

        var result = await service.AnswerAsync("Чем ГУУ лучше МИСИС и сколько стоит там обучение?", TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Trace!.Parts);
        Assert.Equal(2, result.Trace.RelevantParts);
        Assert.Equal(1, ai.Calls);
        Assert.DoesNotContain(ai.LastMessages!, m => m.Content.Contains("в документах не найдено", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Missing_concepts_are_reported_in_the_service_info_only()
    {
        var ai = new FakeAiService(_ => "Срок обучения — 4 года [1].");
        var service = Create(ai, AnswerMode.Economy);

        var result = await service.AnswerAsync("Какой срок обучения и есть ли общежитие?", TestContext.Current.CancellationToken);

        Assert.Contains("общежитие", result.Trace!.MissingConcepts);
        Assert.Contains(AnswerTraceFormatter.Lines(result.Trace, result.Kind), l => l.StartsWith("Не подтверждено документами:", StringComparison.Ordinal) && l.Contains("общежитие", StringComparison.Ordinal));
        Assert.DoesNotContain("Не подтверждено", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cached_answer_is_marked_and_costs_nothing()
    {
        var ai = new FakeAiService(_ => "Срок обучения — 4 года [1].");
        var service = Create(ai, AnswerMode.Economy);
        await service.AnswerAsync("Какой срок обучения?", TestContext.Current.CancellationToken);
        var second = await service.AnswerAsync("Какой срок обучения?", TestContext.Current.CancellationToken);

        Assert.Equal(1, ai.Calls);
        Assert.True(second.FromCache);
        Assert.True(second.Trace!.FromCache);
        Assert.False(second.Trace.ModelCalled);
        Assert.Equal(1000, second.Trace.InputTokens);
        Assert.Equal(800, second.Trace.CachedTokens);
        Assert.Equal(50, second.Trace.OutputTokens);
        Assert.Equal((1000 * 0.5 + 50 * 1.2) / 1000, second.Trace.CostRub, 6);
        var tokens = AnswerTraceFormatter.TokensLine(second.Trace);
        Assert.StartsWith("Токены: 0 — ответ из кэша (исходно вход 1000 (из кэша 800) · выход 50 · стоимость ≈ 0,56 ₽)", tokens, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_information_in_economy_mode_does_not_call_the_model_when_fallback_is_off()
    {
        var ai = new FakeAiService();
        var result = await Create(ai, AnswerMode.Economy, new SearchOptions { EconomyFallbackToFull = false })
            .AnswerAsync("Есть ли общежитие?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.NoInformation, result.Kind);
        Assert.False(result.Trace!.ModelCalled);
        Assert.Equal(0, result.Trace.FragmentsSent);
        Assert.Equal("не выполнялась", result.Trace.Verification);
        Assert.Equal("в документах не найдено", result.Trace.SkipReason);
        Assert.Equal("Токены: 0 — модель не вызывалась (в документах не найдено)", AnswerTraceFormatter.TokensLine(result.Trace));
    }

    [Fact]
    public async Task Economy_fallback_to_full_is_visible_in_service_info()
    {
        var ai = new FakeAiService(_ => AnswerTexts.NoInformation + ".");
        var result = await Create(ai, AnswerMode.Economy).AnswerAsync("Есть ли общежитие?", TestContext.Current.CancellationToken);

        Assert.Equal(AnswerKind.Generated, result.Kind);
        Assert.True(result.Trace!.ModelCalled);
        Assert.Equal(AnswerService.EconomyFallbackRoute, result.Trace.Route);
        var footer = string.Join("\n", AnswerTraceFormatter.Lines(result.Trace, result.Kind));
        Assert.Contains(AnswerService.EconomyFallbackRoute, footer, StringComparison.Ordinal);
        Assert.Contains("💰 Экономия ИИ", footer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Full_mode_sends_everything_and_rejection_reason_is_reported()
    {
        var result = await Create(new FakeAiService(_ => "Бюджетных мест 999 [1]."), AnswerMode.Full)
            .AnswerAsync("Сколько бюджетных мест?", TestContext.Current.CancellationToken);

        var trace = result.Trace!;
        Assert.Equal(AnswerKind.Fragments, result.Kind);
        Assert.Equal(fixture.Provider.Current.Chunks.Count, trace.FragmentsSent);
        Assert.StartsWith("отклонён: number '999'", trace.Verification, StringComparison.Ordinal);
        Assert.Equal(1000, trace.InputTokens);
        Assert.Contains("вход 1000 (из кэша 800) · выход 50", AnswerTraceFormatter.TokensLine(trace), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Model_failure_is_reported()
    {
        var ai = new FakeAiService { Failure = AiErrorKind.Timeout };
        var result = await Create(ai, AnswerMode.Economy).AnswerAsync("Какой срок обучения?", TestContext.Current.CancellationToken);

        Assert.StartsWith("Timeout", result.Trace!.Error, StringComparison.Ordinal);
        Assert.Contains("Ошибка модели: Timeout", string.Join("\n", AnswerTraceFormatter.Lines(result.Trace, result.Kind)), StringComparison.Ordinal);
        Assert.Equal("Токены: 0 — модель не ответила (Timeout)", AnswerTraceFormatter.TokensLine(result.Trace));
    }

    [Fact]
    public void Model_uri_is_shown_without_the_folder_id()
    {
        Assert.Equal("aliceai-llm/latest", AnswerTraceFormatter.ShortModel("gpt://b1gsecretfolder/aliceai-llm/latest"));
        Assert.Equal("fake-model", AnswerTraceFormatter.ShortModel("fake-model"));
    }
}
