using TgAiBot.Core.Answering;
using TgAiBot.Core.State;
using TgAiBot.Host.Telegram;

namespace TgAiBot.Tests.Telegram;

/// <summary>
/// The admin footer must always show a tokens line, and that line must sit above Telegram's expandable
/// blockquote (clients show only the first three lines of a collapsed quote).
/// </summary>
public class ServiceInfoHtmlTests
{
    [Theory]
    [MemberData(nameof(AllPaths))]
    public void Tokens_line_is_always_present_and_visible_without_expanding(string name, AnswerTrace trace, AnswerKind kind, string expectedTokens)
    {
        var html = MessageProcessor.ServiceInfoHtml(trace, kind);
        var quote = html.IndexOf("<blockquote expandable>", StringComparison.Ordinal);
        Assert.True(quote > 0, name + ": missing expandable quote");
        var visible = html[..quote];
        var actual = AnswerTraceFormatter.TokensLine(trace);
        Assert.Equal(expectedTokens, actual);
        Assert.StartsWith("🛠 <b>Служебная информация</b>\nТокены: ", visible, StringComparison.Ordinal);
        Assert.Contains(expectedTokens, visible, StringComparison.Ordinal);
        Assert.DoesNotContain("Токены:", html[quote..], StringComparison.Ordinal);
        Assert.Equal(expectedTokens, AnswerTraceFormatter.Lines(trace, kind)[0]);
    }

    public static TheoryData<string, AnswerTrace, AnswerKind, string> AllPaths() => new()
    {
        { "generated-full", Generated(AnswerMode.Full, "модель, вся база", 5210, 0, 67, 2.605), AnswerKind.Generated,
            "Токены: вход 5210 (из кэша 0) · выход 67 · стоимость ≈ 2,61 ₽" },
        { "generated-economy", Generated(AnswerMode.Economy, "модель, найденные фрагменты", 580, 0, 32, 0.3284), AnswerKind.Generated,
            "Токены: вход 580 (из кэша 0) · выход 32 · стоимость ≈ 0,33 ₽" },
        { "generated-full-cached-prompt", Generated(AnswerMode.Full, "модель, вся база", 5210, 4288, 67, 2.605), AnswerKind.Generated,
            "Токены: вход 5210 (из кэша 4288) · выход 67 · стоимость ≈ 2,61 ₽" },
        { "no-information", new AnswerTrace
            {
                Mode = AnswerMode.Economy,
                Route = "без модели: в документах не найдено",
                SkipReason = "в документах не найдено",
                FragmentsTotal = 37,
            }, AnswerKind.NoInformation,
            "Токены: 0 — модель не вызывалась (в документах не найдено)" },
        { "cache-hit", new AnswerTrace
            {
                Mode = AnswerMode.Full,
                Route = "модель, вся база",
                Model = "gpt://folder/aliceai-llm/latest",
                FromCache = true,
                SkipReason = "ответ из кэша",
                InputTokens = 5210,
                CachedTokens = 4288,
                OutputTokens = 67,
                CostRub = 2.605,
                FragmentsSent = 37,
                FragmentsTotal = 37,
                Verification = "пройдена (ответ из кэша)",
            }, AnswerKind.Generated,
            "Токены: 0 — ответ из кэша (исходно вход 5210 (из кэша 4288) · выход 67 · стоимость ≈ 2,61 ₽)" },
        { "model-error", new AnswerTrace
            {
                Mode = AnswerMode.Economy,
                Route = "модель, найденные фрагменты",
                Model = "aliceai-llm/latest",
                ModelCalled = true,
                Error = "Timeout: The language model did not answer in time.",
                FragmentsSent = 2,
                FragmentsTotal = 37,
                FragmentsFound = 2,
            }, AnswerKind.Fragments,
            "Токены: 0 — модель не ответила (Timeout)" },
        { "fallback-rejected", new AnswerTrace
            {
                Mode = AnswerMode.Full,
                Route = "модель, вся база",
                Model = "aliceai-llm/latest",
                ModelCalled = true,
                InputTokens = 5210,
                CachedTokens = 0,
                OutputTokens = 40,
                CostRub = 2.653,
                FragmentsSent = 37,
                FragmentsTotal = 37,
                Verification = "отклонён: number '999' is not in the documents",
            }, AnswerKind.Fragments,
            "Токены: вход 5210 (из кэша 0) · выход 40 · стоимость ≈ 2,65 ₽" },
        { "model-not-configured", new AnswerTrace
            {
                Mode = AnswerMode.Economy,
                Route = "без модели: модель не подключена",
                SkipReason = "модель не подключена",
                FragmentsSent = 2,
                FragmentsTotal = 37,
                FragmentsFound = 2,
            }, AnswerKind.Fragments,
            "Токены: 0 — модель не вызывалась (модель не подключена)" },
    };

    private static AnswerTrace Generated(AnswerMode mode, string route, int input, int cached, int output, double cost) => new()
    {
        Mode = mode,
        Route = route,
        Model = "gpt://folder/aliceai-llm/latest",
        ModelCalled = true,
        InputTokens = input,
        CachedTokens = cached,
        OutputTokens = output,
        CostRub = cost,
        FragmentsSent = mode == AnswerMode.Full ? 37 : 2,
        FragmentsTotal = 37,
        FragmentsFound = 2,
        Verification = "пройдена",
    };
}
