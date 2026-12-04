using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;

namespace TgAiBot.Core.Documents;

/// <summary>
/// Turns extracted content units into searchable fragments.
/// Consecutive plain-text units of the same slide/section are merged up to <see cref="KnowledgeBaseOptions.MaxChunkChars"/>;
/// table rows are always separate fragments (one row = one fact, keeps competitor rows isolated);
/// oversized units are split by lines and then by sentences. Each fragment starts with its section title,
/// so the context is not lost when the fragment is read alone.
/// </summary>
public sealed partial class Chunker(IOptions<KnowledgeBaseOptions> options)
{
    public IReadOnlyList<KnowledgeChunk> CreateChunks(IEnumerable<ExtractedDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var maxChars = options.Value.MaxChunkChars;
        var result = new List<KnowledgeChunk>();
        var id = 0;

        foreach (var document in documents)
        {
            var ordinal = 0;
            foreach (var group in GroupUnits(document.Units, maxChars))
            {
                foreach (var piece in SplitOversized(group.Text, maxChars))
                {
                    id++;
                    ordinal++;
                    result.Add(new KnowledgeChunk(
                        id, group.Location, WithTitle(group.Location.SectionTitle, piece), group.Kind, group.Entity,
                        group.EntityName, ordinal, document.FileName, document.DocumentType));
                }
            }
        }

        return result;
    }

    private static IEnumerable<ContentUnit> GroupUnits(IReadOnlyList<ContentUnit> units, int maxChars)
    {
        ContentUnit? current = null;
        foreach (var unit in units)
        {
            if (current is not null && CanMerge(current, unit) &&
                current.Text.Length + unit.Text.Length + 1 <= maxChars)
            {
                current = current with { Text = current.Text + "\n" + unit.Text };
                continue;
            }

            if (current is not null)
            {
                yield return current;
            }

            current = unit;
        }

        if (current is not null)
        {
            yield return current;
        }
    }

    private static bool CanMerge(ContentUnit a, ContentUnit b) =>
        a.Location == b.Location && a.Kind != ContentKind.TableRow && b.Kind != ContentKind.TableRow &&
        a.Entity == ContentEntity.Program && b.Entity == ContentEntity.Program;

    internal static IEnumerable<string> SplitOversized(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            yield return text;
            yield break;
        }

        var current = new List<string>();
        var length = 0;
        foreach (var piece in text.Split('\n').SelectMany(line => SplitLine(line, maxChars)))
        {
            if (length > 0 && length + piece.Length + 1 > maxChars)
            {
                yield return string.Join('\n', current);
                current.Clear();
                length = 0;
            }

            current.Add(piece);
            length += piece.Length + 1;
        }

        if (current.Count > 0)
        {
            yield return string.Join('\n', current);
        }
    }

    private static IEnumerable<string> SplitLine(string line, int maxChars)
    {
        if (line.Length <= maxChars)
        {
            yield return line;
            yield break;
        }

        var buffer = string.Empty;
        foreach (var sentence in SentenceEnd().Split(line))
        {
            if (buffer.Length > 0 && buffer.Length + sentence.Length + 1 > maxChars)
            {
                yield return buffer;
                buffer = string.Empty;
            }

            buffer = buffer.Length == 0 ? sentence : buffer + " " + sentence;
            while (buffer.Length > maxChars)
            {
                // A single sentence longer than the limit: cut at the last space before the limit.
                var cut = buffer.LastIndexOf(' ', maxChars - 1);
                if (cut <= 0)
                {
                    cut = maxChars;
                }

                yield return buffer[..cut].TrimEnd();
                buffer = buffer[cut..].TrimStart();
            }
        }

        if (buffer.Length > 0)
        {
            yield return buffer;
        }
    }

    private static string WithTitle(string? title, string body) =>
        string.IsNullOrWhiteSpace(title) || body.StartsWith(title, StringComparison.Ordinal)
            ? body
            : title + "\n" + body;

    [GeneratedRegex(@"(?<=[.!?…])\s+")]
    private static partial Regex SentenceEnd();
}
