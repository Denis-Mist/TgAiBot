using TgAiBot.Core.Text;

namespace TgAiBot.Tests.Text;

public class TextAnalysisTests
{
    [Theory]
    [InlineData("обучения", "обучен")]
    [InlineData("обучение", "обучен")]
    [InlineData("очная", "очн")]
    [InlineData("очной", "очн")]
    [InlineData("дневное", "дневн")]
    [InlineData("учиться", "уч")]
    [InlineData("стоимость", "стоимост")]
    [InlineData("бюджетные", "бюджетн")]
    [InlineData("бюджетных", "бюджетн")]
    [InlineData("общежитие", "общежит")]
    [InlineData("руководитель", "руководител")]
    [InlineData("руководителя", "руководител")]
    [InlineData("партнеры", "партнер")]
    [InlineData("партнёров", "партнер")]
    [InlineData("магистратуре", "магистратур")]
    [InlineData("экзамены", "экзам")]
    [InlineData("дисциплины", "дисциплин")]
    [InlineData("красивейший", "красив")]
    [InlineData("mail", "mail")]
    [InlineData("2027", "2027")]
    public void Russian_stemmer_produces_snowball_stems(string word, string expected)
    {
        var token = Assert.Single(TextAnalyzer.Analyze(word));
        Assert.Equal(expected, token.Stem);
    }

    [Theory]
    [InlineData("бюджетн", "бюджет", true)]
    [InlineData("бюджет", "бюджетн", false)]
    [InlineData("магистратур", "магистр", true)]
    [InlineData("очн", "очн", true)]
    [InlineData("учет", "уч", false)]
    [InlineData("проход", "проходн", false)]
    [InlineData("строк", "срок", false)]
    [InlineData("20271", "2027", false)]
    [InlineData("формирован", "форм", false)]
    [InlineData("формат", "форм", true)]
    public void Text_stem_matches_pattern_by_prefix_only_when_pattern_is_long_enough(
        string candidate, string pattern, bool expected)
    {
        Assert.Equal(expected, TextAnalyzer.StemsMatch(candidate, pattern));
    }

    [Fact]
    public void Analyzer_marks_stop_words_and_numbers_and_normalizes_yo()
    {
        var tokens = TextAnalyzer.Analyze("Сколько ЛЕТ учиться в 2027 году? Ёлка");

        Assert.True(tokens[0].IsStopWord);
        Assert.Equal("лет", tokens[1].Surface);
        Assert.True(tokens.Single(t => t.Surface == "2027").IsNumber);
        Assert.Equal("елк", tokens[^1].Stem);
    }

    [Fact]
    public void Cleaner_removes_template_brackets_and_normalizes_whitespace()
    {
        var cleaned = TextCleaner.CleanDocumentText("Название [ Менеджмент\u00A0 организации]\u000bКороткое имя: [МО]\n\n");

        Assert.Equal("Название Менеджмент организации\nКороткое имя: МО", cleaned);
    }
}
