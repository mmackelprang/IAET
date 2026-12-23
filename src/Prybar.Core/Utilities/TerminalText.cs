using System.Globalization;
using System.Text;

namespace Prybar.Core.Utilities;

/// <summary>
/// Makes text from an analyzed file safe to print. Names and strings in a binary can hold escape sequences that
/// drive the terminal, line breaks that forge output lines, and bidi characters that reorder what is shown.
/// </summary>
public static class TerminalText
{
    /// <summary>Writes control, format (bidi, zero-width) and line-separator characters as <c>\u{hex}</c>.</summary>
    /// <param name="text">Untrusted text.</param>
    /// <param name="keepLines">True for pseudocode: newline and tab stay as they are, and CRLF becomes newline.</param>
    public static string Escape(string? text, bool keepLines = false)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        if (keepLines)
            text = text.Replace("\r\n", "\n", StringComparison.Ordinal);

        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var kept = keepLines && rune.Value is ('\n' or '\t');
            var unsafeCategory = Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
            if (unsafeCategory && !kept)
                sb.Append(CultureInfo.InvariantCulture, $"\\u{{{rune.Value:x}}}");
            else
                sb.Append(rune.ToString());
        }
        return sb.ToString();
    }
}
