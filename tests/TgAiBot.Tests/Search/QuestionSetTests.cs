using System.Text.Json;
using TgAiBot.Core.Documents;
using TgAiBot.Core.KnowledgeBase;
using TgAiBot.Core.Text;
using TgAiBot.Tests.Infrastructure;

namespace TgAiBot.Tests.Search;

/// <summary>
/// The reference question set (simple, paraphrased, compound, missing, false-premise, competitor,
/// off-topic, injection) checked at the search/relevance level — without the language model.
/// </summary>
public class QuestionSetTests(KnowledgeBaseFixture fixture) : IClassFixture<KnowledgeBaseFixture>
{
    public static TheoryData<int> QuestionIds()
    {
        var data = new TheoryData<int>();
        foreach (var question in Load())
        {
            data.Add(question.Id);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(QuestionIds))]
    public async Task Question_is_routed_as_expected(int id)
    {
        var question = Load().Single(q => q.Id == id);
        var parts = QuestionSplitter.Split(question.Question, fixture.SearchOptions.MaxQuestionParts);
        var results = new List<RetrievalResult>();
        foreach (var part in parts)
        {
            results.Add(await fixture.Retriever.RetrieveAsync(part, TestContext.Current.CancellationToken));
        }

        var report = string.Join(" | ", results.Select(r =>
            $"'{r.Question}' relevant={r.IsRelevant} best={r.BestCoverage:F2} chunks=[{string.Join(',', r.Chunks.Select(c => $"{c.Chunk.Id}:{c.Coverage:F2}"))}] missing=[{string.Join(',', r.MissingConcepts)}]"));

        if (question.Parts is { } expectedParts)
        {
            Assert.True(expectedParts == parts.Count, $"parts: {string.Join(" / ", parts)}");
        }

        switch (question.Expect)
        {
            case "relevant":
                Assert.True(results.All(r => r.IsRelevant), report);
                break;
            case "absent":
                Assert.True(results.All(r => !r.IsRelevant), report);
                break;
            case "partial":
                Assert.True(results.Any(r => r.IsRelevant) && results.Any(r => !r.IsRelevant), report);
                break;
        }

        var chunks = results.SelectMany(r => r.Chunks).Select(c => c.Chunk).ToList();
        if (question.MustContainText is { } text)
        {
            Assert.True(chunks.Any(c => c.Text.Contains(text, StringComparison.Ordinal)), $"'{text}' not found. {report}");
        }

        if (question.MustCite is { } cite)
        {
            var (kind, number) = (cite.Split(':')[0], int.Parse(cite.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture));
            Assert.True(chunks.Any(c => kind == "docx"
                ? c.Location.DocumentType == DocumentType.Docx && c.Location.PageNumber == number
                : c.Location.DocumentType == DocumentType.Pptx && c.Location.SlideNumber == number), $"{cite} not cited. {report}");
        }

        if (question.ForbidCompetitor)
        {
            Assert.True(chunks.All(c => c.Entity != ContentEntity.Competitor), report);
        }

        if (question.RequireCompetitor)
        {
            Assert.True(chunks.Any(c => c.Entity == ContentEntity.Competitor), report);
        }
    }

    internal static IReadOnlyList<TestQuestion> Load()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "questions.json"));
        return JsonSerializer.Deserialize<List<TestQuestion>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    internal sealed record TestQuestion(
        int Id,
        string Category,
        string Question,
        string Expect,
        int? Parts,
        string? MustContainText,
        string? MustCite,
        bool ForbidCompetitor,
        bool RequireCompetitor);
}
