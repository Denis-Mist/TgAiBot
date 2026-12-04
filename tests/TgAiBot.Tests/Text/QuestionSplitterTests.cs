using TgAiBot.Core.Text;

namespace TgAiBot.Tests.Text;

public class QuestionSplitterTests
{
    [Fact]
    public void Compound_question_with_and_is_split()
    {
        var parts = QuestionSplitter.Split("Сколько бюджетных мест и сколько стоит обучение?", 4);
        Assert.Equal(["Сколько бюджетных мест", "сколько стоит обучение"], parts);
    }

    [Fact]
    public void Question_words_in_oblique_cases_start_a_new_part()
    {
        var parts = QuestionSplitter.Split("Какие партнёры у программы и кем работают выпускники и сколько получают?", 4);
        Assert.Equal(["Какие партнёры у программы", "кем работают выпускники", "сколько получают"], parts);
    }

    [Fact]
    public void Sentences_are_split()
    {
        var parts = QuestionSplitter.Split("Какой срок обучения? Где проходит практика?", 4);
        Assert.Equal(2, parts.Count);
    }

    [Fact]
    public void And_inside_a_noun_phrase_does_not_split()
    {
        var parts = QuestionSplitter.Split("Какие дисциплины по логистике и маркетингу?", 4);
        Assert.Single(parts);
    }

    [Fact]
    public void Number_of_parts_is_limited()
    {
        var parts = QuestionSplitter.Split("Где? Когда? Сколько стоит? Какой адрес? Кто декан? Какой сайт?", 3);
        Assert.Equal(3, parts.Count);
    }

    [Fact]
    public void Parts_without_meaningful_words_are_merged()
    {
        var parts = QuestionSplitter.Split("А что? Какой адрес университета?", 4);
        Assert.Single(parts);
        Assert.Contains("адрес", parts[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_question_returns_itself()
    {
        Assert.Equal([string.Empty], QuestionSplitter.Split("   ", 4));
    }
}
