using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using TgAiBot.Core.Text;

namespace TgAiBot.Core.Documents;

/// <summary>
/// Markdown (.md, .markdown; .txt is read as Markdown) — the primary knowledge base format.
/// <list type="bullet">
/// <item>Headings form the section path «H1 &gt; H2 &gt; H3».</item>
/// <item>Paragraphs, lists, quotes and code blocks become text units; every GFM table row becomes one unit
/// «Header: value; …» (like PPTX tables).</item>
/// <item>Source markers in HTML comments apply until the next marker:
/// <c>&lt;!-- source: file.docx, page: 1 --&gt;</c>, <c>&lt;!-- page: 2 --&gt;</c>, <c>&lt;!-- slide: 4 --&gt;</c>,
/// <c>&lt;!-- page: none --&gt;</c>. Citations then show the original document and page/slide;
/// without markers — the .md file and the section. Page numbers are never invented.</item>
/// <item><c>&lt;!-- competitor: Name --&gt;</c> … <c>&lt;!-- /competitor --&gt;</c> marks data of other universities;
/// tables with a «Вуз/Университет/Конкурент» column are tagged automatically (rows mentioning ГУУ excluded).</item>
/// </list>
/// </summary>
public sealed partial class MarkdownExtractor(ILogger<MarkdownExtractor> logger) : IDocumentExtractor
{
    public static readonly IReadOnlyList<string> Extensions = [".md", ".markdown", ".txt"];

    public bool CanHandle(string filePath) =>
        Extensions.Contains(Path.GetExtension(filePath).ToLowerInvariant());

    public async Task<ExtractedDocument> ExtractAsync(string filePath, CancellationToken cancellationToken)
    {
        var text = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        var document = Parse(Path.GetFileName(filePath), text);
        LogExtracted(logger, document.FileName, document.Units.Count);
        return document;
    }

    public static ExtractedDocument Parse(string fileName, string text)
    {
        var (frontMatter, body) = MarkdownFrontMatter.Parse(text);
        var parser = new Parser(fileName, frontMatter);
        parser.Run(body.Split('\n'));
        return new ExtractedDocument(fileName, DocumentType.Markdown, null, "markdown-markers", parser.Units, parser.Warnings);
    }

    private sealed class Parser(string fileName, MarkdownFrontMatter frontMatter)
    {
        private readonly List<string> _headings = [];
        private readonly List<string> _paragraph = [];
        private readonly List<string> _list = [];
        private string? _source = frontMatter.Source;
        private int? _page;
        private int? _slide;
        private bool _competitor = frontMatter.Competitor;
        private string? _competitorName = frontMatter.CompetitorName;

        public List<ContentUnit> Units { get; } = [];

        public List<string> Warnings { get; } = [];

        public void Run(string[] lines)
        {
            if (!string.IsNullOrWhiteSpace(frontMatter.Title))
            {
                _headings.Add(frontMatter.Title!);
            }

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd();
                var trimmed = line.Trim();

                if (FenceRegex().Match(trimmed) is { Success: true } fence)
                {
                    Flush();
                    var code = new List<string>();
                    for (i++; i < lines.Length && !lines[i].Trim().StartsWith(fence.Value, StringComparison.Ordinal); i++)
                    {
                        code.Add(lines[i].TrimEnd());
                    }

                    Emit(string.Join('\n', code).Trim(), ContentKind.Text);
                    continue;
                }

                if (CommentRegex().Match(trimmed) is { Success: true } comment)
                {
                    // A comment spanning several lines is skipped as a whole.
                    if (!comment.Groups[2].Success)
                    {
                        while (i + 1 < lines.Length && !lines[i].Contains("-->", StringComparison.Ordinal))
                        {
                            i++;
                        }

                        continue;
                    }

                    Flush();
                    ApplyMarker(comment.Groups[1].Value.Trim());
                    continue;
                }

                if (HeadingRegex().Match(trimmed) is { Success: true } heading)
                {
                    Flush();
                    var level = heading.Groups[1].Value.Length + (string.IsNullOrWhiteSpace(frontMatter.Title) ? 0 : 1);
                    while (_headings.Count >= level)
                    {
                        _headings.RemoveAt(_headings.Count - 1);
                    }

                    while (_headings.Count < level - 1)
                    {
                        _headings.Add(string.Empty);
                    }

                    _headings.Add(CleanInline(heading.Groups[2].Value));
                    continue;
                }

                if (trimmed.Contains('|', StringComparison.Ordinal) && i + 1 < lines.Length && TableSeparatorRegex().IsMatch(lines[i + 1].Trim()))
                {
                    Flush();
                    var header = SplitRow(trimmed);
                    i += 2;
                    var rows = new List<List<string>>();
                    for (; i < lines.Length && lines[i].Contains('|', StringComparison.Ordinal) && lines[i].Trim().Length > 0; i++)
                    {
                        rows.Add(SplitRow(lines[i].Trim()));
                    }

                    i--;
                    EmitTable(header, rows);
                    continue;
                }

                if (trimmed.Length == 0 || HorizontalRuleRegex().IsMatch(trimmed))
                {
                    Flush();
                    continue;
                }

                if (ListItemRegex().Match(line) is { Success: true } item)
                {
                    FlushParagraph();
                    _list.Add("• " + CleanInline(item.Groups[1].Value));
                    continue;
                }

                if (_list.Count > 0 && line.StartsWith("  ", StringComparison.Ordinal))
                {
                    _list[^1] += " " + CleanInline(trimmed);
                    continue;
                }

                FlushList();
                _paragraph.Add(CleanInline(trimmed.StartsWith('>') ? trimmed.TrimStart('>', ' ') : trimmed));
            }

            Flush();
        }

        private void ApplyMarker(string content)
        {
            var lowered = content.ToLowerInvariant();
            if (lowered is "/competitor" or "program" or "end competitor")
            {
                _competitor = frontMatter.Competitor;
                _competitorName = frontMatter.CompetitorName;
                return;
            }

            foreach (var part in content.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var colon = part.IndexOf(':', StringComparison.Ordinal);
                var key = (colon < 0 ? part : part[..colon]).Trim().ToLowerInvariant();
                var value = colon < 0 ? string.Empty : part[(colon + 1)..].Trim();
                switch (key)
                {
                    case "source":
                        _source = value.Length == 0 || value is "none" or "-" ? null : value;
                        _page = null;
                        _slide = null;
                        break;
                    case "page" or "страница":
                        _page = ParseNumber(value);
                        _slide = null;
                        break;
                    case "slide" or "слайд":
                        _slide = ParseNumber(value);
                        _page = null;
                        break;
                    case "competitor" or "конкурент":
                        _competitor = true;
                        _competitorName = value.Length > 0 ? value : null;
                        break;
                }
            }
        }

        private int? ParseNumber(string value)
        {
            if (value.Length == 0 || value is "none" or "-")
            {
                return null;
            }

            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number > 0)
            {
                return number;
            }

            Warnings.Add($"invalid page/slide number «{value}» ignored");
            return null;
        }

        private SourceLocation Location()
        {
            var section = string.Join(" > ", _headings.Where(h => h.Length > 0));
            var title = section.Length == 0 ? null : section;
            if (_source is { } source)
            {
                return new SourceLocation(source, TypeOf(source), _slide, _page, title);
            }

            return new SourceLocation(fileName, DocumentType.Markdown, _slide, _page, title);
        }

        private static DocumentType TypeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".pptx" => DocumentType.Pptx,
            ".docx" => DocumentType.Docx,
            ".pdf" => DocumentType.Pdf,
            _ => DocumentType.Markdown,
        };

        private void Emit(string text, ContentKind kind)
        {
            if (text.Length == 0)
            {
                return;
            }

            if (_competitor)
            {
                var prefix = PptxExtractor.CompetitorPrefix + (_competitorName is null ? string.Empty : ": " + _competitorName);
                Units.Add(new ContentUnit(Location(), $"{prefix}. {text}", kind, ContentEntity.Competitor, _competitorName));
            }
            else
            {
                Units.Add(new ContentUnit(Location(), text, kind));
            }
        }

        private void EmitTable(List<string> header, List<List<string>> rows)
        {
            var competitorColumn = header.FindIndex(h =>
                TextAnalyzer.Normalize(h) is var n && (n == "вуз" || n.Contains("университет", StringComparison.Ordinal)
                                                       || n.Contains("конкурент", StringComparison.Ordinal)));
            foreach (var row in rows)
            {
                var pairs = new List<string>();
                for (var c = 0; c < row.Count; c++)
                {
                    if (row[c].Length == 0)
                    {
                        continue;
                    }

                    var name = c < header.Count && header[c].Length > 0 ? header[c] : $"Столбец {c + 1}";
                    pairs.Add($"{name}: {row[c]}");
                }

                if (pairs.Count == 0)
                {
                    continue;
                }

                var text = string.Join("; ", pairs);
                var rowName = competitorColumn >= 0 && competitorColumn < row.Count ? row[competitorColumn] : null;
                var isOwn = rowName is not null && (rowName.Contains("ГУУ", StringComparison.Ordinal) ||
                    rowName.Contains("Государственный университет управления", StringComparison.OrdinalIgnoreCase));
                if ((_competitor || (rowName is { Length: > 0 } && !isOwn)))
                {
                    var name = _competitorName ?? (rowName is { Length: > 0 } ? rowName : null);
                    Units.Add(new ContentUnit(Location(),
                        $"{PptxExtractor.CompetitorPrefix}{(name is null ? string.Empty : ": " + name)}. {text}",
                        ContentKind.TableRow, ContentEntity.Competitor, name));
                }
                else
                {
                    Units.Add(new ContentUnit(Location(), text, ContentKind.TableRow));
                }
            }
        }

        private void Flush()
        {
            FlushParagraph();
            FlushList();
        }

        private void FlushParagraph()
        {
            if (_paragraph.Count > 0)
            {
                Emit(string.Join(' ', _paragraph).Trim(), ContentKind.Text);
                _paragraph.Clear();
            }
        }

        private void FlushList()
        {
            if (_list.Count > 0)
            {
                Emit(string.Join('\n', _list), ContentKind.List);
                _list.Clear();
            }
        }

        private static List<string> SplitRow(string line)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('|'))
            {
                trimmed = trimmed[1..];
            }

            if (trimmed.EndsWith('|') && !trimmed.EndsWith("\\|", StringComparison.Ordinal))
            {
                trimmed = trimmed[..^1];
            }

            return [.. CellSplitRegex().Split(trimmed).Select(c => CleanInline(c.Replace("\\|", "|", StringComparison.Ordinal).Replace("<br>", "; ", StringComparison.OrdinalIgnoreCase)))];
        }
    }

    /// <summary>Removes inline Markdown: emphasis, code ticks, images, links (keeps «text (url)»), simple HTML tags.</summary>
    internal static string CleanInline(string text)
    {
        text = ImageRegex().Replace(text, "$1");
        text = LinkRegex().Replace(text, m => m.Groups[1].Value == m.Groups[2].Value ? m.Groups[1].Value : $"{m.Groups[1].Value} ({m.Groups[2].Value})");
        text = EmphasisRegex().Replace(text, "$2");
        text = text.Replace("`", string.Empty, StringComparison.Ordinal);
        text = HtmlTagRegex().Replace(text, string.Empty);
        text = EscapeRegex().Replace(text, "$1");
        return TextCleaner.CleanDocumentText(text).Trim();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{File}: {Units} text blocks (Markdown)")]
    private static partial void LogExtracted(ILogger logger, string file, int units);

    [GeneratedRegex(@"\\([\\`*_#>|.+!()\[\]-])")]
    private static partial Regex EscapeRegex();

    [GeneratedRegex(@"^(`{3,}|~{3,})")]
    private static partial Regex FenceRegex();

    [GeneratedRegex(@"^<!--(.*?)(-->)?$")]
    private static partial Regex CommentRegex();

    [GeneratedRegex(@"^(#{1,6})\s+(.+?)\s*#*$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)*\|?$")]
    private static partial Regex TableSeparatorRegex();

    [GeneratedRegex(@"^(\*\s*\*\s*\*[\s*]*|-\s*-\s*-[\s-]*|_\s*_\s*_[\s_]*)$")]
    private static partial Regex HorizontalRuleRegex();

    [GeneratedRegex(@"^\s{0,3}(?:[-*+]|\d{1,3}[.)])\s+(.*)$")]
    private static partial Regex ListItemRegex();

    [GeneratedRegex(@"(?<!\\)\|")]
    private static partial Regex CellSplitRegex();

    [GeneratedRegex(@"!\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex ImageRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)")]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"(?<!\w)(\*\*|__|\*|_)(\S(?:.*?\S)?)\1(?!\w)")]
    private static partial Regex EmphasisRegex();

    [GeneratedRegex(@"</?[a-zA-Z][^>]*>")]
    private static partial Regex HtmlTagRegex();
}
