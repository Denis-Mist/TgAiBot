namespace TgAiBot.Core.Documents;

/// <summary>
/// Optional YAML-like front matter of a Markdown knowledge file:
/// <code>
/// ---
/// title: Буклет программы
/// source: Менеджмент_организации_буклет2027.docx
/// replaces: Менеджмент_организации_буклет2027.docx
/// competitor: false
/// ---
/// </code>
/// <c>replaces</c> may list several files (comma-separated or as a «- item» list).
/// <c>competitor</c> is <c>true</c>/<c>false</c> or the name of the other university (the whole file is about it).
/// </summary>
public sealed record MarkdownFrontMatter(string? Title, string? Source, IReadOnlyList<string> Replaces, bool Competitor, string? CompetitorName = null)
{
    public static readonly MarkdownFrontMatter Empty = new(null, null, [], false);

    /// <summary>Parses the front matter; returns the remaining body.</summary>
    public static (MarkdownFrontMatter FrontMatter, string Body) Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimStart('\uFEFF');
        if (!text.StartsWith("---\n", StringComparison.Ordinal))
        {
            return (Empty, text);
        }

        var end = text.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0)
        {
            return (Empty, text);
        }

        var bodyStart = text.IndexOf('\n', end + 4);
        var body = bodyStart < 0 ? string.Empty : text[(bodyStart + 1)..];
        string? title = null, source = null;
        var replaces = new List<string>();
        var competitor = false;
        string? competitorName = null;
        string? listKey = null;
        foreach (var raw in text[4..end].Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.TrimStart().StartsWith("- ", StringComparison.Ordinal) && listKey == "replaces")
            {
                replaces.Add(Unquote(line.TrimStart()[2..]));
                continue;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim().ToLowerInvariant();
            var value = Unquote(line[(colon + 1)..]);
            listKey = value.Length == 0 ? key : null;
            switch (key)
            {
                case "title":
                    title = value;
                    break;
                case "source":
                    source = value.Length > 0 ? value : null;
                    break;
                case "replaces":
                    replaces.AddRange(value.Trim('[', ']').Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Unquote));
                    break;
                case "competitor":
                    var flag = value.ToLowerInvariant();
                    competitor = flag is not ("" or "false" or "no" or "нет" or "0");
                    competitorName = competitor && flag is not ("true" or "yes" or "да" or "1") ? value : null;
                    break;
            }
        }

        return (new MarkdownFrontMatter(title, source, [.. replaces.Where(r => r.Length > 0)], competitor, competitorName), body);
    }

    /// <summary>Reads only the front matter of a file (used to apply «replaces» before indexing).</summary>
    public static MarkdownFrontMatter ReadFromFile(string path)
    {
        using var reader = new StreamReader(path);
        var buffer = new char[8192];
        var read = reader.ReadBlock(buffer, 0, buffer.Length);
        return Parse(new string(buffer, 0, read)).FrontMatter;
    }

    /// <summary>File names (case-insensitive) that the Markdown files among <paramref name="files"/> replace.</summary>
    public static IReadOnlySet<string> ReplacedBy(IEnumerable<string> files)
    {
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Where(f => MarkdownExtractor.Extensions.Contains(Path.GetExtension(f).ToLowerInvariant())))
        {
            foreach (var name in ReadFromFile(file).Replaces.Where(n => !string.Equals(n, Path.GetFileName(file), StringComparison.OrdinalIgnoreCase)))
            {
                replaced.Add(name);
            }
        }

        return replaced;
    }

    private static string Unquote(string value) => value.Trim().Trim('"', '\'').Trim();
}
