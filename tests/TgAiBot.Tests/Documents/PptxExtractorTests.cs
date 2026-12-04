using TgAiBot.Core.Documents;
using TgAiBot.Tests.Infrastructure;

namespace TgAiBot.Tests.Documents;

public class PptxExtractorTests
{
    [Fact]
    public async Task Extracts_all_nine_slides_with_real_slide_numbers()
    {
        var document = await TestEnvironment.ExtractPresentationAsync();

        Assert.Equal(DocumentType.Pptx, document.DocumentType);
        Assert.Equal(9, document.PageCount);
        var slides = document.Units.Select(u => u.Location.SlideNumber!.Value).Distinct().Order().ToList();
        Assert.Equal(Enumerable.Range(1, 9), slides);
        Assert.All(document.Units, u => Assert.Null(u.Location.PageNumber));
    }

    [Fact]
    public async Task Slide_titles_are_used_as_section_titles()
    {
        var document = await TestEnvironment.ExtractPresentationAsync();

        Assert.Contains(document.Units, u => u.Location is { SlideNumber: 4, SectionTitle: "Анализ конкурентов и УТП программы" });
        Assert.Contains(document.Units, u => u.Location is { SlideNumber: 6, SectionTitle: "Позиционирование программы" });
    }

    [Fact]
    public async Task Competitor_table_rows_are_extracted_completely_and_marked_as_competitors()
    {
        var document = await TestEnvironment.ExtractPresentationAsync();

        var rows = document.Units.Where(u => u.Location.SlideNumber == 4 && u.Kind == ContentKind.TableRow).ToList();
        Assert.Equal(6, rows.Count);
        Assert.All(rows, r => Assert.Equal(ContentEntity.Competitor, r.Entity));
        Assert.All(rows, r => Assert.StartsWith("Конкурент (другой вуз, не ГУУ)", r.Text, StringComparison.Ordinal));

        var plekhanov = Assert.Single(rows, r => r.EntityName == "РЭУ им. Г.В. Плеханова");
        Assert.Contains("Стоимость, руб./год: 695 000", plekhanov.Text, StringComparison.Ordinal);
        Assert.Contains("Чем программа ГУУ отличается: Практико-ориентированное образование", plekhanov.Text,
            StringComparison.Ordinal);
        Assert.Contains(rows, r => r.EntityName == "РАНХиГС" && r.Text.Contains("750 000", StringComparison.Ordinal));
        Assert.Contains(rows, r => r.EntityName == "НИУ МЭИ" && r.Text.Contains("энергетическую", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Other_tables_are_extracted_row_by_row_with_headers()
    {
        var document = await TestEnvironment.ExtractPresentationAsync();

        var wordstat = document.Units.Where(u => u.Location.SlideNumber == 3 && u.Kind == ContentKind.TableRow).ToList();
        Assert.Equal(8, wordstat.Count);
        Assert.Contains(wordstat, r => r.Text == "Фраза: Прикладной менеджмент; Всего, мес.: 619");

        var vacancies = document.Units.Where(u => u.Location.SlideNumber == 5 && u.Kind == ContentKind.TableRow).ToList();
        Assert.Equal(4, vacancies.Count);
        Assert.All(vacancies, r => Assert.Equal(ContentEntity.Program, r.Entity));
        Assert.Contains(vacancies, r =>
            r.Text.Contains("Наименование вакансии: Менеджер по закупкам и снабжению", StringComparison.Ordinal) &&
            r.Text.Contains("Средняя заработная плата: 80-200 т.руб.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Template_brackets_are_removed()
    {
        var document = await TestEnvironment.ExtractPresentationAsync();

        Assert.DoesNotContain(document.Units, u => u.Text.Contains('[') || u.Text.Contains(']'));
        Assert.Contains(document.Units, u => u.Text.Contains("Название программы Менеджмент организации", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Captions_are_joined_with_their_content()
    {
        var document = await TestEnvironment.ExtractPresentationAsync();
        var all = string.Join('\n', document.Units.Select(u => u.Text));

        Assert.Contains("Ключевое отличие от других программ ГУУ: Прикладной менеджмент", all, StringComparison.Ordinal);
        Assert.Contains("Отличие: Практико-ориентированное образование", all, StringComparison.Ordinal);
        Assert.Contains("Для кого: Для абитуриента", all, StringComparison.Ordinal);
        Assert.Contains("Профессиональные дисциплины: Управление бизнес-системами", all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Speaker_notes_are_not_indexed_by_default()
    {
        var document = await TestEnvironment.ExtractPresentationAsync();
        var all = string.Join('\n', document.Units.Select(u => u.Text));

        Assert.DoesNotContain("проходной балл", all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ЕГЭ", all, StringComparison.Ordinal);
        Assert.DoesNotContain("Колонка «На что делает упор название»", all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Speaker_notes_can_be_enabled()
    {
        var document = await TestEnvironment.ExtractPresentationAsync(includeNotes: true);

        Assert.Contains(document.Units, u =>
            u.Location.SlideNumber == 3 && u.Text.Contains("проходной балл", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Graduate_reviews_are_extracted()
    {
        var document = await TestEnvironment.ExtractPresentationAsync();
        var all = string.Join('\n', document.Units.Select(u => u.Text));

        Assert.Contains("Арсений Крылов", all, StringComparison.Ordinal);
        Assert.Contains("Ангелина Новикова", all, StringComparison.Ordinal);
        Assert.Contains("Афанасьева Софья", all, StringComparison.Ordinal);
        Assert.Contains("Лилия Горшкова", all, StringComparison.Ordinal);
    }
}
