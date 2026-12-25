using System.Globalization;
using System.Text;

namespace Prybar.Native.Zword;

/// <summary>
/// Finds literals and comments in pseudocode. The text can come from a hostile file: a literal can begin at any quote
/// and never end, and a search that starts again at every quote takes quadratic time. So the end of a literal is worked
/// out once for every position, from the last character to the first.
/// </summary>
internal sealed class PseudocodeLiterals(string code)
{
    /// <summary>How many literals can follow the first one and still be the same text.</summary>
    private const int MaxParts = 64;

    /// <summary>The longest character literal, between its quotes, in code that can hold names with a quote. An escape such as <c>\U0001F600</c> fits.</summary>
    private const int MaxCharacter = 12;

    /// <param name="Parts">Start and end of the text between the quotes of each literal.</param>
    /// <param name="Length">The length that zword states when it cut the text.</param>
    public sealed record Resolved(IReadOnlyList<(int Start, int End)> Parts, bool IsWide, ulong? Address, bool IsCut, int? Length);

    /// <summary>Texts printed as <c>"text" /* 0xaddress */</c> or <c>"te" "xt" /* 0xaddress, truncated, 9 bytes */</c>.</summary>
    public IEnumerable<Resolved> ResolvedTexts()
    {
        if (!code.Contains("\" /* 0x", StringComparison.Ordinal))
            yield break;
        var ends = LiteralEnds('"');
        var parts = new List<(int Start, int End)>();
        var last = 0;
        for (var i = code.IndexOf('"', StringComparison.Ordinal); i >= 0; i = code.IndexOf('"', i))
        {
            parts.Clear();
            var after = i;
            for (var open = i; open >= 0 && parts.Count <= MaxParts && ends[open + 1] is var end and >= 0; open = NextPart(after))
            {
                parts.Add((open + 1, end));
                after = end + 1;
            }
            if (parts.Count == 0 || !Follows(after, " /* 0x") || DigitsEnd(after + 6, char.IsAsciiHexDigitLower) is var addressEnd && addressEnd == after + 6)
            {
                i++;
                continue;
            }

            var isWide = i > last && code[i - 1] == 'L';
            ulong? address = ulong.TryParse(code.AsSpan(after + 6, addressEnd - after - 6), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var number) ? number : null;
            const string cut = ", truncated, ";
            var digits = addressEnd + cut.Length;
            var digitsEnd = Follows(addressEnd, cut) ? DigitsEnd(digits, char.IsAsciiDigit) : digits;
            var isCut = digitsEnd > digits && Follows(digitsEnd, " bytes");
            int? length = isCut && int.TryParse(code.AsSpan(digits, digitsEnd - digits), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) ? bytes : null;
            yield return new Resolved([.. parts], isWide, address, isCut, length);
            i = last = isCut ? digitsEnd + " bytes".Length : addressEnd;
        }
    }

    /// <summary>The code with a space in place of each literal and comment. One that does not end stays.</summary>
    public string WithoutLiteralsAndComments()
    {
        var result = new StringBuilder(code.Length);
        var done = 0;
        foreach (var (start, end) in LiteralsAndComments())
        {
            result.Append(code, done, start - done).Append(' ');
            done = end;
        }
        return result.Append(code, done, code.Length - done).ToString();
    }

    /// <summary>
    /// The code with every comment and every part between literals and comments changed. The function is told whether it
    /// gets a comment. A text that does not end, because the code was cut in it, stays to the end of its line.
    /// Names in the code can hold a path, and with it single quotes and two slashes.
    /// </summary>
    public string ChangeAllButLiterals(Func<string, bool, string> change)
    {
        var result = new StringBuilder(code.Length);
        var done = 0;
        foreach (var (start, end) in LiteralsAndComments(withPaths: true))
        {
            result.Append(change(code[done..start], false));
            result.Append(code[start] == '/' ? change(code[start..end], true) : code[start..end]);
            done = end;
        }
        return result.Append(change(code[done..], false)).ToString();
    }

    /// <summary>Where each literal and comment starts, and the position after it. One that does not end is left out.</summary>
    /// <param name="withPaths">Quotes and slashes of a path in a name are left out, and a text that was cut is not.</param>
    private IEnumerable<(int Start, int End)> LiteralsAndComments(bool withPaths = false)
    {
        int[]? texts = null;
        int[]? characters = null;
        var commentsEnd = true;
        for (var i = 0; i < code.Length;)
        {
            var end = -1;
            if (code[i] == '"')
            {
                end = (texts ??= LiteralEnds('"'))[i + 1] + 1; // Is 0 when it does not end.
                if (end == 0 && withPaths)
                    end = code.IndexOf('\n', i) is var cut and >= 0 ? cut : code.Length;
            }
            else if (code[i] == '\'')
            {
                end = (characters ??= LiteralEnds('\''))[i + 1] + 1;
                if (withPaths && (end - i - 2 > MaxCharacter || IsInName(i)))
                    end = -1;
            }
            else if (Follows(i, "//") && !(withPaths && i > 0 && !char.IsWhiteSpace(code[i - 1]) && code[i - 1] is not (';' or '{' or '}')))
                end = code.IndexOf('\n', i) is var line and >= 0 ? line : code.Length;
            else if (commentsEnd && Follows(i, "/*"))
            {
                var close = code.IndexOf("*/", i + 2, StringComparison.Ordinal);
                commentsEnd = close >= 0; // When this one does not end, no later one does.
                end = commentsEnd ? close + 2 : -1;
            }
            if (end > i)
            {
                yield return (i, end);
                i = end;
            }
            else
            {
                i++;
            }
        }
    }

    /// <summary>Whether the quote follows a letter, a digit or an underscore that is not the prefix of a literal, such as <c>L'a'</c>.</summary>
    private bool IsInName(int quote)
    {
        bool IsNamePart(int i) => i >= 0 && (char.IsLetterOrDigit(code[i]) || code[i] == '_');
        return IsNamePart(quote - 1) && (code[quote - 1] is not ('L' or 'u' or 'U') || IsNamePart(quote - 2));
    }

    /// <summary>For each position, where a literal ends whose text goes on from there, or -1 when the line ends first.</summary>
    private int[] LiteralEnds(char quote)
    {
        var ends = new int[code.Length + 2];
        ends[^1] = ends[^2] = -1;
        for (var i = code.Length - 1; i >= 0; i--)
        {
            ends[i] = code[i] == quote ? i
                : code[i] == '\n' ? -1
                : code[i] != '\\' ? ends[i + 1]
                : i + 1 < code.Length && code[i + 1] == '\n' ? -1 : ends[i + 2];
        }
        return ends;
    }

    /// <summary>The quote of a literal that follows after at most three spaces, or -1.</summary>
    private int NextPart(int i)
    {
        for (var spaces = 0; spaces < 3 && Follows(i, " "); spaces++)
            i++;
        i += Follows(i, "u8") ? 2 : Follows(i, "L") || Follows(i, "u") || Follows(i, "U") ? 1 : 0;
        return Follows(i, "\"") ? i : -1;
    }

    private bool Follows(int i, string text) => string.CompareOrdinal(code, i, text, 0, text.Length) == 0;

    private int DigitsEnd(int i, Func<char, bool> isDigit)
    {
        while (i < code.Length && isDigit(code[i]))
            i++;
        return i;
    }
}
