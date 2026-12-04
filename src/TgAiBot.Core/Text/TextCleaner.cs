using System.Text;
using System.Text.RegularExpressions;

namespace TgAiBot.Core.Text;

/// <summary>Cleans text extracted from documents without changing its meaning.</summary>
public static partial class TextCleaner
{
    /// <summary>
    /// Normalizes whitespace and line breaks, removes template brackets "[ ... ]" used in the presentation
    /// template and invisible characters. Keeps line structure (lists, table rows).
    /// </summary>
    public static string CleanDocumentText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '\u000B': // vertical tab = soft line break in PowerPoint
                case '\r':
                    sb.Append('\n');
                    break;
                case '\u00A0':
                case '\u2007':
                case '\u202F':
                case '\t':
                    sb.Append(' ');
                    break;
                case '\u00AD': // soft hyphen
                case '\u200B':
                case '\uFEFF':
                case '[':
                case ']':
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }

        var lines = sb.ToString()
            .Split('\n')
            .Select(line => MultiSpace().Replace(line, " ").Trim())
            .Where(line => line.Length > 0);
        return string.Join('\n', lines);
    }

    [GeneratedRegex(@" {2,}")]
    private static partial Regex MultiSpace();
}
