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
    public void Full_context_prompt_keeps_glossary_and_list_rules()
    {
        var prompt = PromptBuilder.BuildKnowledgeSystemPrompt([Fragment(1, "Факт о программе.", slide: null, page: 1)]);
        Assert.Equal("7", PromptBuilder.Version);
        Assert.Contains("8. Понимай разговорные слова", prompt, StringComparison.Ordinal);
        Assert.Contains("9. Не смешивай списки", prompt, StringComparison.Ordinal);
        Assert.Contains("10. Если сообщение слишком общее", prompt, StringComparison.Ordinal);
        Assert.Contains("11. Ниже — полный текст документов", prompt, StringComparison.Ordinal);
        Assert.Contains("12. Если вопрос состоит из нескольких частей", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("\n8. Ниже", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("\n9. Если вопрос состоит", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Grounded_answer_passes()
    {
        var result = GroundingValidator.Validate("Очно — 4 года, очно-заочно — 5 лет [1]. Звоните (495) 377-77-88 [2].", Fragments, "срок?", true);
        Assert.True(result.IsValid, result.Reason);
        Assert.Equal([1, 2], result.CitedNumbers);
    }

    [Fact]
    public void Canonical_no_information_without_period_gets_the_period()
    {
        var result = GroundingValidator.Validate(AnswerTexts.NoInformation, Fragments, "Какая столица Франции?", requireCitations: true);
        Assert.True(result.IsValid);
        Assert.Equal(AnswerTexts.NoInformation + ".", result.Text);
    }

    [Fact]
    public void Short_clarifying_question_needs_no_citation_but_a_long_one_does()
    {
        var ok = GroundingValidator.Validate("Уточните, пожалуйста, что именно вас интересует: срок обучения, контакты или практика?", Fragments, "а сколько?", true);
        Assert.True(ok.IsValid, ok.Reason);

        var tooLong = GroundingValidator.Validate("Уточните, пожалуйста: " + new string('а', 400), Fragments, "а сколько?", true);
        Assert.False(tooLong.IsValid);
        Assert.Equal(GroundingValidator.NoCitationsReason, tooLong.Reason);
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
    public void Composer_removes_markers_and_sources_for_users()
    {
        var text = AnswerComposer.Compose("Практика: Минпромторг [3] [4]. Срок 4 года [1].", Fragments);

        Assert.Equal("Практика: Минпромторг. Срок 4 года.", text);
    }

    [Theory]
    [InlineData("Срок 4 года (слайд 2) [1].", "Срок 4 года.")]
    [InlineData("Срок 4 года (см. страницу 1).", "Срок 4 года.")]
    [InlineData("Срок 4 года («буклет.docx», стр. 1).", "Срок 4 года.")]
    [InlineData("Срок 4 года [1].\n\nИсточники:\n[1] «буклет.docx», страница 1", "Срок 4 года.")]
    [InlineData("Нужны документы (паспорт, аттестат) [2].", "Нужны документы (паспорт, аттестат).")]
    public void Composer_strips_source_mentions_but_keeps_ordinary_parentheses(string answer, string expected)
    {
        Assert.Equal(expected, AnswerComposer.Compose(answer, Fragments));
    }

    [Fact]
    public void Fragments_fallback_hides_sources_and_shows_missing_parts()
    {
        var text = AnswerComposer.ComposeFragments("Заголовок", Fragments, 2, 30, ["сколько стоит общежитие"]);

        Assert.DoesNotContain("буклет.docx", text, StringComparison.Ordinal);
        Assert.DoesNotContain("страница", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Минпромторг", text, StringComparison.Ordinal);
        Assert.Contains("«сколько стоит общежитие»: " + AnswerTexts.NoInformation, text, StringComparison.Ordinal);
        Assert.Contains("…", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Fragments_fallback_cuts_the_document_name_from_the_section_path()
    {
        ContextFragment[] fragments = [Fragment(1, "Менеджмент_организации_буклет2027 > Срок обучения:\n• 4 года (очная форма)", slide: null, page: 1)];

        var text = AnswerComposer.ComposeFragments("Заголовок", fragments, 3, 700, []);

        Assert.DoesNotContain("буклет2027", text, StringComparison.Ordinal);
        Assert.Contains("— Срок обучения:\n• 4 года (очная форма)", text.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }
}
