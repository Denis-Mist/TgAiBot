using TgAiBot.Core.Documents;
using TgAiBot.Tests.Infrastructure;

namespace TgAiBot.Tests.Documents;

public class MarkdownExtractorTests
{
    [Fact]
    public void Headings_become_a_section_path_and_blocks_are_kept()
    {
        var document = MarkdownExtractor.Parse("guide.md", """
            # Поступление
            Вступительный текст.

            ## Документы
            ### Список
            - паспорт
            - аттестат,
              заверенная копия
            1. заявление

            > Важно: оригинал до 1 августа.

            ```
            код программы 38.03.02
            ```
            """);

        Assert.Equal(DocumentType.Markdown, document.DocumentType);
        var intro = document.Units[0];
        Assert.Equal("Поступление", intro.Location.SectionTitle);
        Assert.Equal("Вступительный текст.", intro.Text);
        Assert.Equal("guide.md", intro.Location.DocumentName);
        Assert.Null(intro.Location.PageNumber);

        var list = Assert.Single(document.Units, u => u.Kind == ContentKind.List);
        Assert.Equal("Поступление > Документы > Список", list.Location.SectionTitle);
        Assert.Contains("паспорт", list.Text, StringComparison.Ordinal);
        Assert.Contains("аттестат, заверенная копия", list.Text, StringComparison.Ordinal);
        Assert.Contains("заявление", list.Text, StringComparison.Ordinal);
        Assert.Contains(document.Units, u => u.Text.Contains("оригинал до 1 августа", StringComparison.Ordinal));
        Assert.Contains(document.Units, u => u.Text.Contains("38.03.02", StringComparison.Ordinal));
        Assert.Equal("«guide.md», раздел «Поступление > Документы > Список»", list.Location.ToDisplayString());
    }

    [Fact]
    public void Table_rows_are_stored_with_their_header()
    {
        var document = MarkdownExtractor.Parse("t.md", """
            ## Стоимость
            | Форма | Цена, ₽ | Срок |
            |:------|--------:|------|
            | Очная | 350 000 | 4 года |
            | Заочная \| вечерняя | 180 000 | |
            """);

        var rows = document.Units.Where(u => u.Kind == ContentKind.TableRow).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal("Форма: Очная; Цена, ₽: 350 000; Срок: 4 года", rows[0].Text);
        Assert.Equal("Форма: Заочная | вечерняя; Цена, ₽: 180 000", rows[1].Text);
        Assert.All(rows, r => Assert.Equal(ContentEntity.Program, r.Entity));
    }

    [Fact]
    public void Source_page_and_slide_markers_apply_until_the_next_marker()
    {
        var document = MarkdownExtractor.Parse("b.md", """
            <!-- source: Буклет.docx, page: 1 -->
            Первая страница.
            <!-- page: 3 -->
            Третья страница.
            <!-- page: none -->
            Без страницы.
            <!-- source: Презентация.pptx -->
            <!-- slide: 4 -->
            Слайд четыре.
            <!-- source: none -->
            Сам файл.
            """);

        var units = document.Units;
        Assert.Equal("«Буклет.docx», страница 1", units[0].Location.ToDisplayString());
        Assert.Equal(DocumentType.Docx, units[0].Location.DocumentType);
        Assert.Equal("«Буклет.docx», страница 3", units[1].Location.ToDisplayString());
        Assert.Equal("«Буклет.docx»", units[2].Location.ToDisplayString());
        Assert.Equal("«Презентация.pptx», слайд 4", units[3].Location.ToDisplayString());
        Assert.Equal(DocumentType.Pptx, units[3].Location.DocumentType);
        Assert.Equal("«b.md»", units[4].Location.ToDisplayString());
        Assert.Equal(DocumentType.Markdown, units[4].Location.DocumentType);
    }

    [Fact]
    public void Invalid_page_marker_is_a_warning_and_no_page_is_invented()
    {
        var document = MarkdownExtractor.Parse("b.md", "<!-- page: десять -->\nТекст.");
        Assert.Null(Assert.Single(document.Units).Location.PageNumber);
        Assert.NotEmpty(document.Warnings);
    }

    [Fact]
    public void Front_matter_sets_title_source_replaces_and_competitor()
    {
        var (frontMatter, body) = MarkdownFrontMatter.Parse("""
            ---
            title: "Буклет 2027"
            source: Буклет.docx
            replaces:
              - Буклет.docx
              - Старый.pdf
            ---
            Текст.
            """);

        Assert.Equal("Буклет 2027", frontMatter.Title);
        Assert.Equal("Буклет.docx", frontMatter.Source);
        Assert.Equal(["Буклет.docx", "Старый.pdf"], frontMatter.Replaces);
        Assert.StartsWith("Текст.", body.TrimStart(), StringComparison.Ordinal);
        Assert.Equal(["a.docx", "b.pptx"], MarkdownFrontMatter.Parse("---\nreplaces: a.docx, b.pptx\n---\n").FrontMatter.Replaces);

        var document = MarkdownExtractor.Parse("x.md", "---\ntitle: Буклет\nsource: Буклет.docx\n---\n## Цены\nТекст.");
        var unit = Assert.Single(document.Units);
        Assert.Equal("Буклет > Цены", unit.Location.SectionTitle);
        Assert.Equal("Буклет.docx", unit.Location.DocumentName);

        var competitorFile = MarkdownExtractor.Parse("c.md", "---\ncompetitor: МГУ\n---\nЦена 500 000.");
        Assert.Equal(ContentEntity.Competitor, Assert.Single(competitorFile.Units).Entity);
    }

    [Fact]
    public void Competitor_markers_separate_other_universities_from_guu()
    {
        var document = MarkdownExtractor.Parse("c.md", """
            Стоимость в ГУУ — 350 000.
            <!-- competitor: РЭУ -->
            Стоимость — 420 000.
            <!-- /competitor -->
            После блока.

            | Вуз | Баллы |
            | --- | --- |
            | ГУУ | 250 |
            | ВШЭ | 290 |
            """);

        Assert.Equal(ContentEntity.Program, document.Units[0].Entity);
        var competitor = document.Units[1];
        Assert.Equal(ContentEntity.Competitor, competitor.Entity);
        Assert.Equal("РЭУ", competitor.EntityName);
        Assert.StartsWith(PptxExtractor.CompetitorPrefix + ": РЭУ.", competitor.Text, StringComparison.Ordinal);
        Assert.Equal(ContentEntity.Program, document.Units[2].Entity);
        var rows = document.Units.Where(u => u.Kind == ContentKind.TableRow).ToList();
        Assert.Equal(ContentEntity.Program, rows[0].Entity);
        Assert.Equal(ContentEntity.Competitor, rows[1].Entity);
        Assert.Equal("ВШЭ", rows[1].EntityName);
    }

    [Fact]
    public void Inline_markup_is_cleaned()
    {
        Assert.Equal("Сайт guu.ru (https://guu.ru), очная форма и snake_case_name 5 * 3",
            MarkdownExtractor.CleanInline("Сайт [guu.ru](https://guu.ru), **очная** _форма_ и snake_case_name 5 * 3"));
        Assert.Equal("# не заголовок", MarkdownExtractor.CleanInline("\\# не заголовок"));
    }

    [Fact]
    public async Task Exported_templates_round_trip_with_pages_slides_and_competitors()
    {
        var booklet = await TestEnvironment.ExtractBookletAsync();
        var presentation = await TestEnvironment.ExtractPresentationAsync();

        foreach (var original in new[] { booklet, presentation })
        {
            var markdown = MarkdownExporter.Export(original);
            var parsed = MarkdownExtractor.Parse(Path.ChangeExtension(original.FileName, ".md"), markdown);
            var (frontMatter, _) = MarkdownFrontMatter.Parse(markdown);
            Assert.Equal([original.FileName], frontMatter.Replaces);

            // Every location of the original (page/slide) is preserved, and nothing is invented.
            Assert.All(parsed.Units, u => Assert.Equal(original.FileName, u.Location.DocumentName));
            Assert.Equal(
                original.Units.Select(u => (u.Location.PageNumber, u.Location.SlideNumber)).ToHashSet(),
                parsed.Units.Select(u => (u.Location.PageNumber, u.Location.SlideNumber)).ToHashSet());
            Assert.Equal(original.Units.Count(u => u.Entity == ContentEntity.Competitor) > 0,
                parsed.Units.Any(u => u.Entity == ContentEntity.Competitor));
            Assert.DoesNotContain(parsed.Units, u => u.Entity == ContentEntity.Competitor && u.Text.Contains("ГУУ", StringComparison.Ordinal) && u.EntityName == "ГУУ");
        }
    }

    [Fact]
    public void Table_row_text_is_split_back_into_pairs()
    {
        var pairs = MarkdownExporter.ParsePairs("Вуз: РЭУ; Баллы: 250; Цена: 1; 2");
        Assert.NotNull(pairs);
        Assert.Equal(["Вуз", "Баллы", "Цена"], pairs.Select(p => p.Key));
        Assert.Equal("1; 2", pairs[2].Value);
        Assert.Null(MarkdownExporter.ParsePairs("Просто текст"));
    }
}
