using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Prybar.Core.Utilities;

/// <summary>
/// Finds known secret values in text, as they are and in the forms that traffic gives them: URL-encoded, JSON-escaped,
/// HTML-escaped and Base64, also inside a longer Base64 text such as <c>user:password</c>.
/// </summary>
public sealed partial class KnownSecrets
{
    /// <summary>A shorter value would also be found in ordinary text, so it is not looked for.</summary>
    public const int MinLength = 4;

    private const int MinBase64Length = 8;

    /// <summary>The longest part of the name of a server.</summary>
    private const int MaxLabelLength = 63;

    /// <summary>
    /// How much of a value the search looks for before the rest is compared. The search needs memory for every character
    /// of every value, and a session can have thousands of long ones.
    /// </summary>
    private const int PrefixLength = 8;

    public static readonly KnownSecrets None = new([]);

    private readonly string[] _values;
    private readonly string[] _names;
    private readonly SearchValues<string> _search;

    /// <param name="secrets">Names and values. When two have the same value, the first name is used.</param>
    /// <param name="found">Values without a name, found in traffic. These are only looked for as they are.</param>
    public KnownSecrets(IEnumerable<KeyValuePair<string, string>> secrets, IEnumerable<string>? found = null)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in secrets)
        {
            if (!IsLongEnough(value))
                continue;
            foreach (var part in PartsOf(value).Where(p => p.Trim().Length >= MinLength))
            {
                foreach (var form in FormsOf(part))
                    names.TryAdd(form, name);
                AddLowerCase(part, name);
            }
        }
        foreach (var value in found ?? [])
        {
            names.TryAdd(value, "");
            AddLowerCase(value, "");
        }

        // In the name of a server, capitals become small letters.
        void AddLowerCase(string value, string name)
        {
            if (value.Length <= MaxLabelLength && !IsCommon(value) && value.Any(char.IsAsciiLetterUpper) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))
            {
#pragma warning disable CA1308 // Servers are written in lower case.
                names.TryAdd(value.ToLowerInvariant(), name);
#pragma warning restore CA1308
            }
        }

        _values = [.. names.Keys];
        _names = [.. names.Values];
        Array.Sort(_values, _names, StringComparer.Ordinal);
        _search = SearchValues.Create([.. _values.Select(v => v[..Math.Min(PrefixLength, v.Length)]).Distinct(StringComparer.Ordinal)], StringComparison.Ordinal);
    }

    /// <summary>Whether a value is looked for. The address of a server is not: hiding it would only damage a document.</summary>
    public static bool IsLongEnough(string? value) => value is not null && PartsOf(value).Any(p => p.Trim().Length >= MinLength);

    /// <summary>
    /// Whether a value also occurs in ordinary text: it is short, a plain word or a short number. Such a value is only
    /// hidden where it is a whole word, and never in names.
    /// </summary>
    public static bool IsCommon(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Length < 8
            || (value.Length < 16 && value.All(char.IsLetter) && (value.All(char.IsUpper) || value.Skip(1).All(char.IsLower)))
            || (value.Length < 12 && value.All(char.IsDigit));
    }

    /// <summary>Replaces every known value, the longest first, with what <paramref name="mark"/> returns for its name.</summary>
    /// <param name="text">The text.</param>
    /// <param name="mark">Gives the marker for the name of a secret.</param>
    /// <param name="inNames">Whether the text is a name or a type, where <see cref="IsCommon"/> values stay.</param>
    public string Replace(string text, Func<string, string> mark, bool inNames = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(mark);
        if (_values.Length == 0)
            return text;

        text = Replace(text, null, text, mark, inNames);
        // An encoder chooses which characters it escapes, so the decoded text is searched instead of all possible forms.
        return Decoded.From(text) is { } decoded ? Replace(decoded.Text, decoded, text, mark, inNames) : text;
    }

    private string Replace(string searched, Decoded? decoded, string text, Func<string, string> mark, bool inNames)
    {
        StringBuilder? result = null;
        var position = 0;
        var copied = 0;
        while (searched.AsSpan(position).IndexOfAny(_search) is var offset and >= 0)
        {
            var start = position + offset;
            var found = FindLongest(searched, start, inNames);
            if (found < 0)
            {
                position = start + 1;
                continue;
            }
            position = start + _values[found].Length;
            var (from, to) = decoded is null ? (start, position) : (decoded.Starts[start], decoded.Starts[position]);
            (result ??= new StringBuilder()).Append(text, copied, from - copied).Append(mark(_names[found]));
            // The lines after it keep their numbers.
            result.Append('\n', text.AsSpan(from, to - from).Count('\n'));
            copied = to;
        }
        return result is null ? text : result.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>
    /// The longest value that the text has at a position. In sorted order, it is the entry before the text, or shorter
    /// than what that entry has in common with the text.
    /// </summary>
    private int FindLongest(string text, int start, bool inNames)
    {
        var limit = text.AsSpan(start);
        while (limit.Length >= MinLength)
        {
            int low = 0, high = _values.Length;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (_values[middle].AsSpan().CompareTo(limit, StringComparison.Ordinal) <= 0)
                    low = middle + 1;
                else
                    high = middle;
            }
            if (low == 0)
                return -1;
            var value = _values[low - 1];
            var common = limit.CommonPrefixLength(value);
            if (common == value.Length && (!IsCommon(value) || (!inNames && IsWholeWord(text, start, value.Length))))
                return low - 1;
            limit = limit[..Math.Min(common, value.Length - 1)];
        }
        return -1;
    }

    private static bool IsWholeWord(string text, int start, int length) =>
        (start == 0 || !char.IsLetterOrDigit(text[start - 1])) && (start + length == text.Length || !char.IsLetterOrDigit(text[start + length]));

    /// <summary>
    /// The parts of a value that are secret on their own. For a URL, that is what comes after the server. A connection
    /// string is a secret as a whole, and the password in it is one too.
    /// </summary>
    private static IEnumerable<string> PartsOf(string value)
    {
        var passwords = PasswordField().Matches(value).Select(m => m.Groups["braced"] is { Success: true } braced ? braced.Value.Replace("}}", "}", StringComparison.Ordinal) : m.Groups["value"].Value.Trim('"', '\'')).ToList();
        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme is < 1 or > 40 || value.Any(char.IsWhiteSpace) || value[..scheme].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('+' or '.' or '-' or ':')))
        {
            yield return value;
        }
        else
        {
            var userEnd = ServerAddress.FindUserEnd(value, scheme + 3);
            if (userEnd >= 0)
            {
                var user = value[(scheme + 3)..userEnd];
                passwords.Add(user[(user.IndexOf(':', StringComparison.Ordinal) + 1)..]);
            }
            if (passwords.Count > 0)
                yield return value;
            var path = value.IndexOfAny(['/', '?', '#'], userEnd >= 0 ? userEnd : scheme + 3);
            // The name of a database is no secret when there is a password.
            if (path >= 0 && value[(path + 1)..] is var tail && (passwords.Count == 0 || !IsCommon(tail)))
                yield return tail;
        }

        foreach (var password in passwords)
        {
            yield return password;
            if (password.Contains('%', StringComparison.Ordinal))
                yield return Uri.UnescapeDataString(password);
        }
    }

    /// <summary>In <c>Server=db;Password=x</c>, <c>sqlserver://db;password={x;y}</c> and <c>jdbc:oracle:thin:ann/x@db</c>.</summary>
    [GeneratedRegex("""(?<=^|[;?&\s])(?:password|pwd|accountkey|sharedaccesskey)[ ]?=[ ]?(?:\{(?<braced>(?:[^}]|\}\})*)\}|(?<value>"[^"]*"|'[^']*'|[^;&\s]+))|(?<=^jdbc:oracle:[a-z0-9]{1,10}:[^/@\s]{0,100}/)(?<value>"[^"]*"|[^@\s]+)(?=@)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex PasswordField();

    private static IEnumerable<string> FormsOf(string value)
    {
        yield return value;
        if (IsCommon(value))
            yield break;
        if (value.Contains('\n', StringComparison.Ordinal))
        {
            var lines = value.Replace("\r\n", "\n", StringComparison.Ordinal);
            yield return lines;
            yield return lines.Replace("\n", "\r\n", StringComparison.Ordinal);
        }
        if (value.Contains(' ', StringComparison.Ordinal))
            yield return value.Replace(' ', '+');

        // The text before the value shifts its bits, so there are three forms. Characters that also hold bits of the
        // neighbours are left out.
        var bytes = Encoding.UTF8.GetBytes(value);
        for (var shift = 0; shift < 3; shift++)
        {
            var encoded = Convert.ToBase64String([.. new byte[shift], .. bytes]);
            var first = (shift * 8 + 5) / 6;
            var end = (shift + bytes.Length) * 8 / 6;
            if (end - first < MinBase64Length)
                continue;
            var form = encoded[first..end];
            yield return form;
            yield return form.Replace('+', '-').Replace('/', '_');
        }
    }

    /// <summary>A text without its URL, JSON and HTML escapes, and where each character was before.</summary>
    private sealed record Decoded(string Text, int[] Starts)
    {
        public static Decoded? From(string text)
        {
            if (text.AsSpan().IndexOfAny('%', '&', '\\') < 0)
                return null;
            var result = new StringBuilder(text.Length);
            var starts = new List<int>(text.Length + 1);
            Span<char> characters = stackalloc char[2];
            for (var i = 0; i < text.Length;)
            {
                var length = Read(text, i, characters, out var written);
                for (var c = 0; c < written; c++)
                {
                    result.Append(characters[c]);
                    starts.Add(i);
                }
                i += length;
            }
            starts.Add(text.Length);
            return result.Length == text.Length ? null : new Decoded(result.ToString(), [.. starts]);
        }

        private static int Read(string text, int i, Span<char> characters, out int written)
        {
            written = 1;
            characters[0] = text[i];
            switch (text[i])
            {
                case '%':
                    Span<byte> bytes = stackalloc byte[4];
                    var count = 0;
                    while (count < 4 && i + count * 3 + 2 < text.Length && text[i + count * 3] == '%'
                        && byte.TryParse(text.AsSpan(i + count * 3 + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
                    {
                        bytes[count++] = value;
                    }
                    if (Rune.DecodeFromUtf8(bytes[..count], out var rune, out var used) != OperationStatus.Done)
                        return 1;
                    written = rune.EncodeToUtf16(characters);
                    return used * 3;

                case '\\' when i + 1 < text.Length:
                    if (text[i + 1] is 'u' && i + 5 < text.Length
                        && ushort.TryParse(text.AsSpan(i + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var unit))
                    {
                        characters[0] = (char)unit;
                        return 6;
                    }
                    if (text[i + 1] is 'x' && i + 3 < text.Length
                        && byte.TryParse(text.AsSpan(i + 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
                    {
                        characters[0] = (char)code;
                        return 4;
                    }
                    characters[0] = text[i + 1] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', var c and ('"' or '\\' or '/' or '\'') => c, _ => '\\' };
                    return characters[0] == '\\' && text[i + 1] != '\\' ? 1 : 2;

                case '&' when text.IndexOf(';', i, Math.Min(12, text.Length - i)) is var end and > 0:
                    var decoded = WebUtility.HtmlDecode(text[i..(end + 1)]);
                    if (decoded.Length > 2 || decoded[0] == '&' && decoded.Length > 1)
                        return 1;
                    written = decoded.Length;
                    decoded.CopyTo(characters);
                    return end + 1 - i;

                default:
                    return 1;
            }
        }
    }
}
