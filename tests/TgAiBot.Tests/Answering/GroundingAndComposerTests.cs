using TgAiBot.Core.Answering;
using TgAiBot.Core.Documents;

namespace TgAiBot.Tests.Answering;

public class GroundingAndComposerTests
{
    private static readonly ContextFragment[] Fragments =
    [
        Fragment(1, "Срок обучения: 4 года (очная форма), 5 лет (очно-заочная форма).", slide: null, page: 1),
        Fragment(2, "Телефон приёмной комиссии (495) 377-77-88, e-mail: priem@guu.ru, сайт www.guu.ru", slide: null, page: 1),
        Fragment(3, "Практика: Минобрнауки, Минпромторг", slide: 2, page: null),
        Fragment(4, "Ещё о практике на том же слайде", slide: 2, page: null),
    ];

    private static ContextFragment Fragment(int number, string text, int? slide, int? page) =>
        new(number, new KnowledgeChunk(number, new SourceLocation(slide is null ? "буклет.docx" : "презентация.pptx",
            slide is null ? DocumentType.Docx : DocumentType.Pptx, slide, page, null), text, ContentKind.Text,
            ContentEntity.Program, null, number));

    [Fact]
    public void Grounded_answer_passes()
    {
        var result = GroundingValidator.Validate("Очно — 4 года, очно-заочно — 5 лет [1]. Звоните (495) 377-77-88 [2].", Fragments, "срок?", true);
        Assert.True(result.IsValid, result.Reason);
        Assert.Equal([1, 2], result.CitedNumbers);
    }

    [Theory]
    [InlineData("Обучение длится 6 лет [1].")]
    [InlineData("Стоимость 350 000 рублей [1].")]
    [InlineData("Пишите на info@guu.ru [2].")]
    [InlineData("Подробнее на https://example.com [2].")]
    public void Facts_not_in_documents_are_rejected(string answer)
    {
        Assert.False(GroundingValidator.Validate(answer, Fragments, "вопрос", true).IsValid);
    }

    [Fact]
    public void Numbers_from_the_question_are_allowed()
    {
        Assert.True(GroundingValidator.Validate("Про 2030 год данных нет, срок обучения 4 года [1].", Fragments, "что будет в 2030?", true).IsValid);
    }

    [Fact]
    public void Unknown_markers_are_removed_and_uncited_answer_is_rejected()
    {
        var result = GroundingValidator.Validate("Практика в министерствах [9].", Fragments, "где практика", true);
        Assert.False(result.IsValid);
        Assert.Equal("Практика в министерствах.", result.Text);
    }

    [Fact]
    public void Canonical_no_information_reply_needs_no_citation()
    {
        Assert.True(GroundingValidator.Validate(AnswerTexts.NoInformation + ".", Fragments, "общежитие?", true).IsValid);
    }

    [Fact]
    public void Composer_numbers_sources_by_slide_or_page_and_lists_them()
    {
        var text = AnswerComposer.Compose("Практика: Минпромторг [3] [4]. Срок 4 года [1].", Fragments);

        Assert.StartsWith("Практика: Минпромторг [1]. Срок 4 года [2].", text, StringComparison.Ordinal);
        Assert.Contains("Источники:\n[1] «презентация.pptx», слайд 2\n[2] «буклет.docx», страница 1", text.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public void Fragments_fallback_shows_sources_and_missing_parts()
    {
        var text = AnswerComposer.ComposeFragments("Заголовок", Fragments, 2, 30, ["сколько стоит общежитие"]);

        Assert.Contains("— «буклет.docx», страница 1:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Минпромторг", text, StringComparison.Ordinal);
        Assert.Contains("«сколько стоит общежитие»: " + AnswerTexts.NoInformation, text, StringComparison.Ordinal);
        Assert.Contains("…", text, StringComparison.Ordinal);
    }
}
