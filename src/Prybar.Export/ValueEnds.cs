using System.Text.RegularExpressions;

namespace Prybar.Export;

/// <summary>
/// Where a value without quotes ends when another name follows: <c>Password=x;ApiKey = y</c>. When a part can be the
/// rest of the value as well as a name, it belongs to the value, because hiding too much is better than half a password.
/// </summary>
internal static partial class ValueEnds
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture;

    /// <summary>How far a name and the sign after it can reach.</summary>
    private const int Reach = 200;

    private const int MaxName = 80;

    /// <summary>Whether the character at <paramref name="at"/>, which can also be part of a password, stands before the name of another value.</summary>
    public static bool IsBeforeName(string text, int at)
    {
        if (NextPair().Match(text, at, Math.Min(Reach, text.Length - at)) is not { Success: true } pair)
            return false;
        var name = pair.Groups["name"].Value;
        if (!name.Contains(' ', StringComparison.Ordinal))
        {
            if (!pair.Groups["space"].Success)
                return true;
            // "MyPin12 =" is more likely the rest of a password than a name. Then the value after it is hidden too.
            var isSecret = SecretNames.Of(name, isParameter: true) != NameKind.Ordinary;
            return isSecret ? !name.Any(char.IsAsciiDigit) : pair.Groups["sign"].Value == "=";
        }
        return TrafficRedactor.IsConnectionPart(name) || IsSecretOfWords(name);
    }

    /// <summary>
    /// Whether a text is a name and nothing else, when the rest of a password can stand before it: "ApiKey" and
    /// "Api Key", but not "cd) ApiKey".
    /// </summary>
    public static bool IsWholeName(string text) =>
        text.Contains(' ', StringComparison.Ordinal) ? IsSecretOfWords(text) : text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    /// <summary>
    /// Whether a name needs its words together to be that of a secret, as "Api Key". In "Password=ab;cd ApiKey = y",
    /// "cd" is the rest of the password, and in "Password=ab;Pin12 user = y", it is "Pin12".
    /// </summary>
    private static bool IsSecretOfWords(string name)
    {
        var space = name.IndexOf(' ', StringComparison.Ordinal);
        return name.All(c => char.IsAsciiLetter(c) || c == ' ') && SecretNames.WordsOf(name[..space]).Count == 1 && IsNameWith(name[..space], name[space..].TrimStart());
    }

    /// <summary>
    /// The end of a hidden value that is, or ends with, the name of another secret. In <c>Password= ApiKey = y</c>,
    /// nobody can tell whether "ApiKey" is a value, so "y" is hidden with it.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="start">Where the hidden value begins.</param>
    /// <param name="end">Where it ends.</param>
    /// <param name="quotes">The quotes of the text.</param>
    public static int WithNextSecret(string text, int start, int end, Quotes quotes)
    {
        while (true)
        {
            var nameEnd = end;
            if (nameEnd > start && text[nameEnd - 1] is '=' or ':')
                nameEnd--;
            var nameStart = nameEnd;
            while (nameStart > start && nameEnd - nameStart < MaxName && (char.IsAsciiLetterOrDigit(text[nameStart - 1]) || text[nameStart - 1] is '_' or '-' or '.'))
                nameStart--;
            if (nameStart == nameEnd
                || SignAndValue().Match(text, nameEnd, Math.Min(Reach, text.Length - nameEnd)) is not { Success: true } sign
                || !IsNameWith(text[nameStart..nameEnd], sign.Groups["word"].Value))
            {
                return end;
            }
            start = nameEnd + sign.Length;
            var quote = start;
            while (quote < text.Length && text[quote] == '\\')
                quote++;
            if (quote < text.Length && text[quote] is '"' or '\'' or '`')
                return quotes.IsOpenAt(text, quote) ? end : EndOfQuoted(text, start, quote) ?? end;
            end = start;
            while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not ('"' or '\'' or '`' or '<' or '>')
                && !(text[end] is '&' or ',' or ';' && IsBeforeName(text, end)))
            {
                end++;
            }
        }
    }

    /// <summary>The position after a value in quotes, or null when the quote seems to end a text.</summary>
    private static int? EndOfQuoted(string text, int start, int quote)
    {
        var slashes = 0;
        var i = quote + 1;
        for (; i < text.Length && text[i] is not ('\r' or '\n'); i++)
        {
            if (text[i] == text[quote] && slashes <= quote - start)
            {
                // In token="+t,r.password="x", the first quote ends a text, and the next one begins the password.
                return i + 1 < text.Length && (char.IsLetterOrDigit(text[i + 1]) || text[i + 1] == '_') ? null : i + 1;
            }
            slashes = text[i] == '\\' ? slashes + 1 : 0;
        }
        return i; // A text that was cut off: the rest of the line belongs to the value.
    }

    /// <summary>Whether the end of a value is a name of a secret, alone or with the word after it: "Api" and "Key".</summary>
    private static bool IsNameWith(string name, string word) => word.Length == 0
        ? IsSecretName(name)
        : SecretNames.Of($"{name} {word}") == NameKind.Secret && SecretNames.Of(name) != NameKind.Secret && SecretNames.Of(word) != NameKind.Secret;

    private static bool IsSecretName(string name) => SecretNames.Of(name, isParameter: true) is NameKind.Secret or NameKind.Cookie or NameKind.Unsure;

    /// <summary>A name can have several words, as in "Initial Catalog". A longer word is more likely a part of the value.</summary>
    [GeneratedRegex(@"\G[&,;)}\]][""']?(?<name>[A-Za-z_][A-Za-z0-9_.\-\[\]]{0,39}(?:[ ]{1,3}[A-Za-z0-9_.\-]{1,40}){0,3})[""']?(?<space>\s{1,40})?(?<sign>[=:])", Options)]
    private static partial Regex NextPair();

    [GeneratedRegex(@"\G(?:([ ]{1,3}(?<word>[A-Za-z]{1,40}))?[ \t]{0,40}(?:=>|:=|:|=)|(?<=[=:]))[ \t]{0,40}(?![=\s])", Options)]
    private static partial Regex SignAndValue();

    /// <summary>
    /// Knows which quotes of a line are open. It reads the text once, so the positions that it is asked for must not
    /// go back.
    /// </summary>
    internal sealed class Quotes
    {
        /// <summary>The open quotes with the number of backslashes before them, the outermost first.</summary>
        private readonly List<(char Quote, int Slashes)> _open = [];
        private int _position;
        private int _slashes;

        /// <summary>Whether the quote at a position closes one that was opened before it on the line.</summary>
        public bool IsOpenAt(string text, int at)
        {
            for (; _position < at; _position++)
            {
                var c = text[_position];
                if (c is '\r' or '\n')
                    _open.Clear();
                else if (c is '"' or '`' || (c == '\'' && !IsApostrophe(text, _position)))
                    Pass((c, _slashes));
                _slashes = c == '\\' ? _slashes + 1 : 0;
            }
            return _open.Contains((text[at], _slashes));
        }

        private void Pass((char Quote, int Slashes) quote)
        {
            // A quote inside a text can stay open, as in '5" disk'.
            if (_open.IndexOf(quote) is var index and >= 0)
                _open.RemoveRange(index, _open.Count - index);
            else if (quote.Slashes < 8)
                _open.Add(quote);
        }

        private static bool IsApostrophe(string text, int at) =>
            at > 0 && char.IsLetter(text[at - 1]) && at + 1 < text.Length && char.IsLetter(text[at + 1]);
    }
}
