using System.Text;
using System.Text.RegularExpressions;
using Prybar.Export.Generators;

namespace Prybar.Specification.Documents;

/// <summary>
/// Writes the words of the owner as a Markdown quotation that reads the same in a text editor and in a viewer. A sign gets
/// a backslash only where Markdown would take it for one of its own, so "$5 &amp; 10%" and "C:\Shop" stay as they are.
/// </summary>
internal static partial class OwnerWords
{
    private const char FixedSpace = '\u00A0';

    /// <summary>Each line begins with the sign of a quotation, so none can leave it. The last one has no line break.</summary>
    public static string Quote(string words, string indent)
    {
        var lines = NativeFacts.Redact(words).Replace('\v', '\n').ReplaceLineEndings("\n").Split('\n');
        var (first, last) = (Array.FindIndex(lines, HasText), Array.FindLastIndex(lines, HasText));
        if (first < 0)
            return $"{indent}> “(empty)”";
        lines = lines[first..(last + 1)];

        var signs = new Signs(string.Join('\n', lines));
        var sb = new StringBuilder();
        foreach (var (index, line) in lines.Index())
        {
            var isLast = index == lines.Length - 1;
            if (index > 0)
                sb.Append('\n');
            sb.Append(indent).Append('>');
            var text = NativeFacts.OneLine(line.TrimEnd(), int.MaxValue);
            if (text.Length > 0)
                sb.Append(' ').Append(index == 0 ? "“" : "").Append(Escaped(text, signs, isStart: index > 0));
            // Two spaces at the end keep the line break in a viewer. Before an empty line it is kept anyway.
            sb.Append(isLast ? "”" : text.Length > 0 && HasText(lines[index + 1]) ? "  " : "");
        }
        return sb.ToString();
    }

    private static bool HasText(string line) => !string.IsNullOrWhiteSpace(line);

    /// <summary>Which signs are in the words often enough to work as a pair.</summary>
    private readonly struct Signs(string words)
    {
        public bool Stars { get; } = words.Count(c => c == '*') > 1;
        public bool Lines { get; } = words.Count(c => c == '_') > 1;
        public bool Waves { get; } = words.Count(c => c == '~') > 1;
        public bool Ticks { get; } = words.Count(c => c == '`') > 1;
        public bool Formula { get; } = OwnerWords.Formula().IsMatch(words);
        public int LastBracket { get; } = words.LastIndexOf(']');
    }

    private static string Escaped(string line, Signs signs, bool isStart)
    {
        var indent = line.Length - line.TrimStart().Length;
        // Markdown drops spaces at the start of a line, or makes a block of code of it.
        var sb = new StringBuilder().Append(FixedSpace, indent);
        var text = line[indent..];
        var begins = isStart ? LineStart().Match(text) : Match.Empty;
        for (var i = 0; i < text.Length; i++)
        {
            if ((begins.Success && i == begins.Length - 1) || IsSign(text, i, signs))
                sb.Append('\\');
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    private static bool IsSign(string text, int i, Signs signs)
    {
        var (before, after) = (i == 0 ? ' ' : text[i - 1], i == text.Length - 1 ? ' ' : text[i + 1]);
        var isLoose = char.IsWhiteSpace(before) && char.IsWhiteSpace(after);
        return text[i] switch
        {
            '\\' => i == text.Length - 1 || char.IsAsciiLetterOrDigit(after) is false && char.IsAscii(after) && !char.IsWhiteSpace(after),
            '`' => signs.Ticks,
            '*' => signs.Stars && !isLoose,
            '_' => signs.Lines && !isLoose && !(char.IsLetterOrDigit(before) && char.IsLetterOrDigit(after)),
            '~' => signs.Waves && !isLoose,
            '$' => signs.Formula,
            '[' => signs.LastBracket >= 0,
            '<' => char.IsAsciiLetter(after) || after is '/' or '!' or '?',
            '&' => Entity().IsMatch(text, i),
            _ => false,
        };
    }

    /// <summary>What begins a list, a heading, a quotation, a table or a line at the start of a line. The backslash comes before the last sign.</summary>
    [GeneratedRegex(@"\A(?:[-+*>](?=\s|\z)|>|#(?=#{0,5}(?:\s|\z))|[0-9]{1,9}[.)](?=\s|\z)|[-=*_:|](?=[-=*_:|\s]*\z)|[|:](?=\s*:?-)|~(?=~~)|`(?=``))", RegexOptions.CultureInvariant)]
    private static partial Regex LineStart();

    /// <summary>Between two dollar signs like these, some viewers show a formula.</summary>
    [GeneratedRegex(@"\$\$|\$(?=\S)[^$]*(?<=\S)\$(?![0-9])|\$`", RegexOptions.CultureInvariant)]
    private static partial Regex Formula();

    [GeneratedRegex(@"\G&(?:#[0-9]{1,7}|#[xX][0-9a-fA-F]{1,6}|[A-Za-z][A-Za-z0-9]{1,31});", RegexOptions.CultureInvariant)]
    private static partial Regex Entity();
}
