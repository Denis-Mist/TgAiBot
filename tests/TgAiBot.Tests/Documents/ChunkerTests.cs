using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;
using TgAiBot.Core.Text;
using TgAiBot.Tests.Infrastructure;

namespace TgAiBot.Tests.Documents;

public class ChunkerTests
{
    private static async Task<(IReadOnlyList<ExtractedDocument> Documents, IReadOnlyList<KnowledgeChunk> Chunks)> BuildAsync(int maxChars = 1500)
    {
        var documents = new[] { await TestEnvironment.ExtractPresentationAsync(), await TestEnvironment.ExtractBookletAsync() };
        var options = TestEnvironment.KnowledgeBaseOptions();
        options.MaxChunkChars = maxChars;
        return (documents, new Chunker(Options.Create(options)).CreateChunks(documents));
    }

    [Fact]
    public async Task Chunks_respect_the_size_limit_plus_title()
    {
        var (_, chunks) = await BuildAsync(maxChars: 600);

        Assert.All(chunks, c => Assert.True(
            c.Text.Length <= 600 + (c.Location.SectionTitle?.Length ?? 0) + 1, $"chunk {c.Id} is {c.Text.Length} chars"));
    }

    [Fact]
    public async Task No_word_is_lost_between_extraction_and_chunking()
    {
        var (documents, chunks) = await BuildAsync(maxChars: 400);

        var chunkWords = chunks.SelectMany(c => TextAnalyzer.Analyze(c.Text)).Select(t => t.Surface).ToHashSet();
        var unitWords = documents.SelectMany(d => d.Units).SelectMany(u => TextAnalyzer.Analyze(u.Text)).Select(t => t.Surface);
        Assert.All(unitWords, w => Assert.Contains(w, chunkWords));
    }

    [Fact]
    public async Task Every_chunk_starts_with_its_section_title_and_keeps_the_source()
    {
        var (_, chunks) = await BuildAsync();

        Assert.All(chunks, c =>
        {
            if (c.Location.SectionTitle is { } title)
            {
                Assert.StartsWith(title, c.Text, StringComparison.Ordinal);
            }

            Assert.True(c.Location.SlideNumber is not null || c.Location.PageNumber is not null);
        });
        Assert.Equal(chunks.Count, chunks.Select(c => c.Id).Distinct().Count());
    }

    [Fact]
    public async Task Competitor_rows_stay_separate_fragments()
    {
        var (_, chunks) = await BuildAsync();

        var competitors = chunks.Where(c => c.Entity == ContentEntity.Competitor).ToList();
        Assert.Equal(6, competitors.Count);
        Assert.All(competitors, c => Assert.Equal(1, c.Text.Split("Конкурент (другой вуз", StringSplitOptions.None).Length - 1));
        Assert.DoesNotContain(chunks.Where(c => c.Entity == ContentEntity.Program),
            c => c.Text.Contains("695 000", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Duration_fact_is_in_one_fragment_with_page_1()
    {
        var (_, chunks) = await BuildAsync();

        var chunk = Assert.Single(chunks, c => c.Text.Contains("4 года (очная форма)", StringComparison.Ordinal));
        Assert.Equal("«Менеджмент_организации_буклет2027.docx», страница 1", chunk.Location.ToDisplayString());
        Assert.Contains("5 лет (очно-заочная форма)", chunk.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Oversized_text_is_split_by_lines_then_sentences()
    {
        var text = string.Join('\n', Enumerable.Repeat("Первое предложение. Второе предложение.", 10));

        var pieces = Chunker.SplitOversized(text, 100).ToList();

        Assert.True(pieces.Count > 1);
        Assert.All(pieces, p => Assert.True(p.Length <= 100));
        Assert.Equal(TextAnalyzer.Analyze(text).Count, pieces.Sum(p => TextAnalyzer.Analyze(p).Count));
    }

    [Theory]
    [InlineData(DocumentType.Pptx, 4, null, null, "«a.pptx», слайд 4")]
    [InlineData(DocumentType.Docx, null, 1, "Срок", "«a.pptx», страница 1")]
    [InlineData(DocumentType.Docx, null, null, "Срок обучения", "«a.pptx», раздел «Срок обучения»")]
    [InlineData(DocumentType.Docx, null, null, null, "«a.pptx»")]
    public void Source_reference_is_formatted_without_inventing_pages(
        DocumentType type, int? slide, int? page, string? section, string expected)
    {
        Assert.Equal(expected, new SourceLocation("a.pptx", type, slide, page, section).ToDisplayString());
    }

    [Fact]
    public void Default_options_are_sane()
    {
        var options = new KnowledgeBaseOptions();
        Assert.False(options.IncludeSpeakerNotes);
        Assert.True(options.MaxChunkChars >= 500);
    }
}
