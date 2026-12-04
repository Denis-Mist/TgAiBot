using TgAiBot.Core.Documents;
using TgAiBot.Tests.Infrastructure;

namespace TgAiBot.Tests.Documents;

public class DocxExtractorTests
{
    [Fact]
    public async Task Booklet_has_two_pages_detected_from_word_layout_markers()
    {
        var document = await TestEnvironment.ExtractBookletAsync();

        Assert.Equal(DocumentType.Docx, document.DocumentType);
        Assert.Equal(2, document.PageCount);
        Assert.StartsWith("word-layout-markers", document.PageDetection, StringComparison.Ordinal);
        Assert.Empty(document.Warnings);
        Assert.All(document.Units, u => Assert.NotNull(u.Location.PageNumber));
    }

    [Theory]
    [InlineData("Срок обучения:", 1)]
    [InlineData("Форма обучения:", 1)]
    [InlineData("Руководитель программы", 1)]
    [InlineData("КОНТАКТНАЯ ИНФОРМАЦИЯ", 1)]
    [InlineData("ЧТО МЫ ПОЛУЧИМ В РЕЗУЛЬТАТЕ ОБУЧЕНИЯ?", 2)]
    [InlineData("КАДРОВЫЕ ПОЗИЦИИ ВЫПУСКНИКОВ", 2)]
    [InlineData("ДЕЛОВЫЕ ПАРТНЕРЫ", 2)]
    public async Task Sections_are_placed_on_the_right_page(string heading, int page)
    {
        var document = await TestEnvironment.ExtractBookletAsync();

        var unit = document.Units.First(u => u.Location.SectionTitle?.Contains(heading, StringComparison.Ordinal) == true);
        Assert.Equal(page, unit.Location.PageNumber);
    }

    [Fact]
    public async Task Duration_and_forms_of_study_are_extracted_as_lists()
    {
        var document = await TestEnvironment.ExtractBookletAsync();

        var duration = Assert.Single(document.Units, u => u.Location.SectionTitle == "Срок обучения:");
        Assert.Equal(ContentKind.List, duration.Kind);
        Assert.Contains("• 4 года (очная форма)", duration.Text, StringComparison.Ordinal);
        Assert.Contains("• 5 лет (очно-заочная форма)", duration.Text, StringComparison.Ordinal);
        Assert.Contains("Возможно поступление как на бюджетные, так и на договорные места", duration.Text,
            StringComparison.Ordinal);

        var forms = Assert.Single(document.Units, u => u.Location.SectionTitle == "Форма обучения:");
        Assert.Contains("• Очная, очно-заочная", forms.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Text_box_content_is_extracted_exactly_once()
    {
        var document = await TestEnvironment.ExtractBookletAsync();

        var matches = document.Units.Count(u =>
            u.Text.Contains("ВОЗМОЖНОСТЬ ПРОДОЛЖЕНИЯ ОБУЧЕНИЯ в магистратуре", StringComparison.Ordinal));
        Assert.Equal(1, matches);
        Assert.Contains(document.Units, u => u.Text.Contains("«Стратегическое управление в бизнесе»", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("(495) 371-00-55")]
    [InlineData("priem@guu.ru")]
    [InlineData("kafuom.guu@yandex.ru")]
    [InlineData("(495) 377-77-88 (доб.35-73)")]
    [InlineData("ауд. ЛК-305")]
    [InlineData("Рязанский проспект, 99")]
    [InlineData("ст. метро «Выхино»")]
    [InlineData("БОРИСОВА Виктория Владимировна")]
    [InlineData("38.03.02. «Менеджмент»")]
    [InlineData("№08.037 «Бизнес-аналитик»")]
    [InlineData("• Менеджер маркетплейсов")]
    [InlineData("• Ассоциация текстильщиков России")]
    [InlineData("практика вместо абстракций")]
    [InlineData("www.guu.ru")]
    public async Task Key_facts_are_not_lost(string fact)
    {
        var document = await TestEnvironment.ExtractBookletAsync();

        Assert.Contains(document.Units, u => u.Text.Contains(fact, StringComparison.Ordinal));
    }

    [Fact]
    public async Task List_items_have_bullets_and_heading_path()
    {
        var document = await TestEnvironment.ExtractBookletAsync();

        var positions = Assert.Single(document.Units, u =>
            u.Location.SectionTitle?.EndsWith("КАДРОВЫЕ ПОЗИЦИИ ВЫПУСКНИКОВ", StringComparison.Ordinal) == true);
        Assert.Equal(ContentKind.List, positions.Kind);
        Assert.Contains("• Менеджер-аналитик", positions.Text, StringComparison.Ordinal);
        Assert.Contains("• Менеджер по закупкам и снабжению", positions.Text, StringComparison.Ordinal);
    }
}
