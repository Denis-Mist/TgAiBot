using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;
using TgAiBot.Core.KnowledgeBase;
using TgAiBot.Core.Text;
using TgAiBot.Tests.Infrastructure;
using TgAiBot.Tests.Search;

namespace TgAiBot.Tests.Documents;

/// <summary>Builds three separate knowledge bases of the same content: Markdown templates, DOCX+PPTX, PDF.</summary>
public sealed class FormatsFixture : IAsyncLifetime
{
    public static readonly string[] Formats = ["md", "office", "pdf"];

    private readonly List<string> _databases = [];

    public Dictionary<string, (KnowledgeBaseProvider Provider, Retriever Retriever)> Bases { get; } = [];

    public SearchOptions Search { get; } = new();

    public static string TemplatesDirectory => Path.Combine(AppContext.BaseDirectory, "knowledge", "templates");

    public static string PdfDirectory => Path.Combine(AppContext.BaseDirectory, "TestData", "formats");

    public async ValueTask InitializeAsync()
    {
        foreach (var (format, directory) in new[] { ("md", TemplatesDirectory), ("office", TestEnvironment.SourceDirectory), ("pdf", PdfDirectory) })
        {
            var settings = TestEnvironment.KnowledgeBaseOptions();
            settings.SourceDirectory = directory;
            settings.WatchForChanges = false;
            _databases.Add(settings.DatabasePath);
            var options = Options.Create(settings);
            IDocumentExtractor[] extractors =
            [
                new MarkdownExtractor(NullLogger<MarkdownExtractor>.Instance),
                new PptxExtractor(options, NullLogger<PptxExtractor>.Instance),
                new DocxExtractor(NullLogger<DocxExtractor>.Instance),
                new PdfExtractor(NullLogger<PdfExtractor>.Instance),
            ];
            var store = new SqliteKnowledgeStore(options, NullLogger<SqliteKnowledgeStore>.Instance);
            var builder = new KnowledgeBaseBuilder(extractors, new Chunker(options), store, options, NullLogger<KnowledgeBaseBuilder>.Instance);
            var provider = new KnowledgeBaseProvider(builder, store, options, NullLogger<KnowledgeBaseProvider>.Instance);
            await provider.InitializeAsync(forceRebuild: false, CancellationToken.None);
            Bases[format] = (provider, new Retriever(provider, store, Options.Create(Search)));
        }
    }

    public ValueTask DisposeAsync()
    {
        foreach (var database in _databases)
        {
            File.Delete(database);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// The bot must behave the same whether the knowledge base is loaded from Markdown, DOCX+PPTX or PDF: the same questions
/// are found / not found, the same facts and competitor tags are present, and citations point to the right slide/page.
/// </summary>
public class FormatParityTests(FormatsFixture fixture) : IClassFixture<FormatsFixture>
{
    public static TheoryData<int, string> Cases()
    {
        var data = new TheoryData<int, string>();
        foreach (var question in QuestionSetTests.Load())
        {
            foreach (var format in FormatsFixture.Formats)
            {
                data.Add(question.Id, format);
            }
        }

        return data;
    }

    /// <summary>
    /// Questions whose answer is missing from the LibreOffice-made PDF itself: the text box with «ВОЗМОЖНОСТЬ ПРОДОЛЖЕНИЯ
    /// ОБУЧЕНИЯ в магистратуре по программе «Стратегическое управление в бизнесе»» is clipped when the DOCX is rendered
    /// (the PDF text layer has only «ВОЗМОЖНОСТЬ»). A PDF exported from Word does not have this loss.
    /// </summary>
    private static readonly HashSet<int> KnownPdfGaps = [9];

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Question_is_answered_the_same_in_every_format(int id, string format)
    {
        var question = QuestionSetTests.Load().Single(q => q.Id == id);
        if (format == "pdf" && KnownPdfGaps.Contains(id))
        {
            return;
        }

        var retriever = fixture.Bases[format].Retriever;
        var results = new List<RetrievalResult>();
        foreach (var part in QuestionSplitter.Split(question.Question, fixture.Search.MaxQuestionParts))
        {
            results.Add(await retriever.RetrieveAsync(part, TestContext.Current.CancellationToken));
        }

        var report = $"[{format}] " + string.Join(" | ", results.Select(r => $"'{r.Question}' relevant={r.IsRelevant} best={r.BestCoverage:F2}"));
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
            Assert.True(chunks.Any(c => Flat(c.Text).Contains(Flat(text), StringComparison.Ordinal)), $"'{text}' not found. {report}");
        }

        if (question.MustCite is { } cite)
        {
            var (kind, number) = (cite.Split(':')[0], int.Parse(cite.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture));
            Assert.True(chunks.Any(c => Cites(c, format, kind, number)), $"{cite} not cited. {report}");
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

    /// <summary>
    /// DOCX/MD cite the Word page and the PPTX/MD the slide. A PDF of a presentation cites the slide too; a PDF of the
    /// booklet cites its own pages (LibreOffice lays the booklet out on 4 pages instead of 2, so only page 1 is comparable).
    /// </summary>
    private static bool Cites(KnowledgeChunk c, string format, string kind, int number) => (format, kind) switch
    {
        ("pdf", "docx") => c.Location.DocumentType == DocumentType.Pdf && c.SourceFile.Contains("буклет", StringComparison.Ordinal) &&
                           (number > 1 || c.Location.PageNumber == number),
        ("pdf", _) => c.Location.DocumentType == DocumentType.Pdf && c.Location.SlideNumber == number,
        (_, "docx") => c.Location.DocumentType == DocumentType.Docx && c.Location.PageNumber == number,
        _ => c.Location.DocumentType == DocumentType.Pptx && c.Location.SlideNumber == number,
    };

    private static string Flat(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    public static TheoryData<string> FormatNames() => [.. FormatsFixture.Formats];

    private IReadOnlyList<KnowledgeChunk> AllChunks(string format) => [.. fixture.Bases[format].Provider.Current.Chunks.Select(c => c.Chunk)];

    [Theory]
    [MemberData(nameof(FormatNames))]
    public void Key_facts_are_present_in_every_format(string format)
    {
        var text = Flat(string.Join(' ', AllChunks(format).Select(c => c.Text)));
        string[] facts =
        [
            "4 года (очная форма)", "5 лет (очно-заочная форма)", "Очная, очно-заочная", "БОРИСОВА Виктория Владимировна",
            "(495) 371-00-55", "priem@guu.ru", "kafuom.guu@yandex.ru", "www.guu.ru", "метро «Выхино»", "Балашихинская торгово-промышленная палата",
            "Техническая академия Росатома", "695 000", "750 000", "Менеджер по закупкам и снабжению", "Прикладной менеджмент",
            "Арсений Крылов",
        ];
        foreach (var fact in facts)
        {
            Assert.True(text.Contains(fact, StringComparison.Ordinal), $"[{format}] missing: {fact}");
        }
    }

    [Theory]
    [MemberData(nameof(FormatNames))]
    public void Competitor_table_is_tagged_row_by_row_and_data_stay_separate(string format)
    {
        var competitors = AllChunks(format).Where(c => c.Entity == ContentEntity.Competitor).ToList();

        Assert.Equal(6, competitors.Count);
        Assert.All(competitors, c => Assert.Contains(PptxExtractor.CompetitorPrefix + ": " + c.EntityName, c.Text, StringComparison.Ordinal));
        Assert.All(competitors, c => Assert.Equal(4, c.Location.SlideNumber));
        Assert.Equal(
            new[] { "Государственный академический университет гуманитарных наук", "Международная академия бизнеса и управления", "МИСИС", "НИУ МЭИ", "РАНХиГС", "РЭУ им. Г.В. Плеханова" }.Order(StringComparer.Ordinal),
            competitors.Select(c => c.EntityName!).Order(StringComparer.Ordinal));
        var ranepa = Assert.Single(competitors, c => c.EntityName == "РАНХиГС");
        Assert.Contains("Стоимость, руб./год: 750 000", ranepa.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(AllChunks(format).Where(c => c.Entity == ContentEntity.Program), c => c.Text.Contains("750 000", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(FormatNames))]
    public void Tables_are_split_into_rows_with_headers(string format)
    {
        var rows = AllChunks(format).Where(c => c.Kind == ContentKind.TableRow).ToList();

        Assert.Equal(8, rows.Count(c => c.Text.Contains("Всего, мес.:", StringComparison.Ordinal)));
        Assert.Equal(4, rows.Count(c => c.Text.Contains("Наименование вакансии:", StringComparison.Ordinal)));
        Assert.Contains(rows, c => c.Text.Contains("Фраза: Прикладной менеджмент; Всего, мес.: 619", StringComparison.Ordinal));
        Assert.Contains(rows, c => c.Text.Contains("Менеджер по работе с клиентами; Сайт: hh.ru; Количество вакансий: 25220", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(FormatNames))]
    public void No_garbled_text_duplicates_or_template_noise(string format)
    {
        var chunks = AllChunks(format);
        var text = string.Join('\n', chunks.Select(c => c.Text));

        Assert.DoesNotContain("\uf0b7", text, StringComparison.Ordinal);
        Assert.DoesNotContain("______", text, StringComparison.Ordinal); // running footer «Кафедра ______________ · Комиссия…»
        Assert.DoesNotContain("Комиссия по отбору", text, StringComparison.Ordinal);
        Assert.DoesNotContain('[', text);
        Assert.DoesNotMatch(@"\w @ \w|\w \. (ru|com)\b", text);
        Assert.Equal(chunks.Count, chunks.Select(c => Flat(c.Text)).Distinct().Count());
    }

    [Fact]
    public void Pdf_of_a_presentation_cites_slides_and_pdf_of_a_booklet_cites_pages()
    {
        var chunks = AllChunks("pdf");
        var presentation = chunks.Where(c => c.SourceFile.Contains("Презентации", StringComparison.Ordinal)).ToList();
        var booklet = chunks.Where(c => c.SourceFile.Contains("буклет", StringComparison.Ordinal)).ToList();

        Assert.All(presentation, c => Assert.Null(c.Location.PageNumber));
        Assert.Equal(Enumerable.Range(1, 9), presentation.Select(c => c.Location.SlideNumber!.Value).Distinct().Order());
        Assert.All(booklet, c => Assert.Null(c.Location.SlideNumber));
        Assert.All(booklet, c => Assert.NotNull(c.Location.PageNumber));
        Assert.Equal("«Презентации_ОП_для раздатки.pdf», слайд 4", presentation.First(c => c.Location.SlideNumber == 4).Location.ToDisplayString());
    }

    [Fact]
    public void Slide_titles_are_kept_like_in_the_pptx()
    {
        var pptx = AllChunks("office").Where(c => c.Location.SlideNumber is 3 or 4 or 5 or 6).Select(c => (c.Location.SlideNumber, c.Location.SectionTitle)).Distinct();
        var pdf = AllChunks("pdf").Where(c => c.Location.SlideNumber is 3 or 4 or 5 or 6).Select(c => (c.Location.SlideNumber, c.Location.SectionTitle)).Distinct();

        Assert.Equal(pptx.Order(), pdf.Order());
    }

    [Fact]
    public void Pdf_page_layout_helpers_glue_split_emails_and_sites()
    {
        Assert.Equal("Е-mail: priem@guu.ru", PdfExtractor.FixSpacing("Е-mail: priem @ guu . ru"));
        Assert.Equal("kafuom.guu@yandex.ru и www.guu.ru", PdfExtractor.FixSpacing("kafuom . guu @ yandex . ru и www . guu . ru"));
        Assert.Equal("сайт hh.ru", PdfExtractor.FixSpacing("сайт hh . ru"));
        Assert.Equal("Кафедра. Текст после точки", PdfExtractor.FixSpacing("Кафедра. Текст после точки"));
    }
}
