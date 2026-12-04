using System.Text;
using System.Text.RegularExpressions;

namespace TgAiBot.Core.Answering;

/// <summary>
/// Final formatting of the text a <b>regular user</b> sees: the fragment markers («[3]») and any list of sources are
/// removed — sources are tracked internally (see <see cref="GroundingResult.CitedNumbers"/>) and shown only in the
/// admin service information. Also formats the verbatim-fragments fallback (without document/slide names).
/// </summary>
public static partial class AnswerComposer
{
    public static string Compose(string answer, IReadOnlyList<ContextFragment> fragments)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(fragments);
        var text = SourcesBlockRegex().Replace(answer, string.Empty);
        text = MarkerRegex().Replace(text, string.Empty);
        text = SourceMentionRegex().Replace(text, string.Empty);
        text = SpaceBeforePunctuationRegex().Replace(text, "$1");
        text = DoubleSpaceRegex().Replace(text, " ");
        text = TrailingSpaceRegex().Replace(text, string.Empty);
        return text.Trim();
    }

    public static string ComposeFragments(
        string header, IReadOnlyList<ContextFragment> fragments, int maxFragments, int maxChars, IEnumerable<string> missingParts)
    {
        ArgumentNullException.ThrowIfNull(fragments);
        ArgumentNullException.ThrowIfNull(missingParts);
        var builder = new StringBuilder(header).AppendLine();
        foreach (var fragment in fragments.Take(maxFragments))
        {
            builder.AppendLine().Append("— ").AppendLine(Shorten(WithoutDocumentTitle(fragment.Chunk.Text), maxChars));
        }

        foreach (var part in missingParts)
        {
            builder.AppendLine().Append('«').Append(part).Append("»: ").Append(AnswerTexts.NoInformation).AppendLine(".");
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// Indexed fragments start with a section path «Документ > Раздел:». The document name is a source, not an answer:
    /// it is cut off here so that users do not see it.
    /// </summary>
    private static string WithoutDocumentTitle(string text)
    {
        var lineEnd = text.IndexOf('\n', StringComparison.Ordinal);
        var firstLine = lineEnd < 0 ? text : text[..lineEnd];
        var separator = firstLine.IndexOf(" > ", StringComparison.Ordinal);
        return separator < 0 ? text : text[(separator + 3)..];
    }

    private static string Shorten(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }

        var cut = text.LastIndexOf(' ', maxChars);
        return text[..(cut > maxChars / 2 ? cut : maxChars)].TrimEnd() + "…";
    }

    [GeneratedRegex(@"[ \t]*\[\s*\d+(?:\s*[,;]\s*\d+)*\s*\]")]
    private static partial Regex MarkerRegex();

    /// <summary>A trailing «Источники: …» block the model wrote despite the prompt.</summary>
    [GeneratedRegex(@"(?:\r?\n)+\s*Источники?\s*:.*$", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex SourcesBlockRegex();

    /// <summary>Parenthesised references like «(слайд 3)», «(см. страницу 2)», «(«буклет.docx», стр. 1)».</summary>
    [GeneratedRegex(@"[ \t]*\((?:см\.\s*)?(?:(?:слайд\w*|страниц\w*|стр\.)\s*№?\s*\d|[^()]*?«[^»]+\.(?:pptx|docx|pdf|md)»)[^()]*\)", RegexOptions.IgnoreCase)]
    private static partial Regex SourceMentionRegex();

    [GeneratedRegex(@"[ \t]+([.,;:!?»)])")]
    private static partial Regex SpaceBeforePunctuationRegex();

    [GeneratedRegex(@"(?<=\S)[ \t]{2,}")]
    private static partial Regex DoubleSpaceRegex();

    [GeneratedRegex(@"[ \t]+(?=\r?\n|$)")]
    private static partial Regex TrailingSpaceRegex();
}
