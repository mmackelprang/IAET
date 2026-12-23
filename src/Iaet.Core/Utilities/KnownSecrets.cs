using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Iaet.Core.Utilities;

/// <summary>
/// Finds known secret values in text, as they are and in the forms that traffic gives them: URL-encoded, JSON-escaped,
/// HTML-escaped and Base64, also inside a longer Base64 text such as <c>user:password</c>.
/// </summary>
public sealed class KnownSecrets
{
    /// <summary>A shorter value would also be found in ordinary text, so it is not looked for.</summary>
    public const int MinLength = 4;

    private const int MinBase64Length = 8;

    public static readonly KnownSecrets None = new([]);

    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    private readonly int[] _lengths;
    private readonly SearchValues<string> _search;

    /// <param name="secrets">Names and values. When two have the same value, the first name is used.</param>
    public KnownSecrets(IEnumerable<KeyValuePair<string, string>> secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        foreach (var (name, value) in secrets)
        {
            if (!IsLongEnough(value))
                continue;
            foreach (var form in FormsOf(value))
                _names.TryAdd(form, name);
        }
        _lengths = [.. _names.Keys.Select(k => k.Length).Distinct().OrderDescending()];
        _search = SearchValues.Create([.. _names.Keys], StringComparison.Ordinal);
    }

    public static bool IsLongEnough(string? value) => value?.Trim().Length >= MinLength;

    /// <summary>Replaces every known value, the longest first, with what <paramref name="mark"/> returns for its name.</summary>
    public string Replace(string text, Func<string, string> mark)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(mark);
        if (_names.Count == 0)
            return text;

        StringBuilder? result = null;
        var names = _names.GetAlternateLookup<ReadOnlySpan<char>>();
        var copied = 0;
        while (text.AsSpan(copied).IndexOfAny(_search) is var offset and >= 0)
        {
            var start = copied + offset;
            foreach (var length in _lengths)
            {
                if (start + length > text.Length || !names.TryGetValue(text.AsSpan(start, length), out var name))
                    continue;
                (result ??= new StringBuilder()).Append(text, copied, offset).Append(mark(name));
                copied = start + length;
                break;
            }
        }
        return result is null ? text : result.Append(text, copied, text.Length - copied).ToString();
    }

    private static IEnumerable<string> FormsOf(string value)
    {
        yield return value;

        var escaped = Uri.EscapeDataString(value);
        foreach (var url in (string[])[escaped, WebUtility.UrlEncode(value)])
        {
            yield return url;
            yield return LowerCaseEscapes(url);
        }

        yield return JsonEncodedText.Encode(value).ToString();
        yield return JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString();
        yield return value.Replace("/", "\\/", StringComparison.Ordinal);
        yield return WebUtility.HtmlEncode(value);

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

    private static string LowerCaseEscapes(string url)
    {
        var characters = url.ToCharArray();
        for (var i = 0; i + 2 < characters.Length; i++)
        {
            if (characters[i] != '%')
                continue;
            characters[i + 1] = char.ToLowerInvariant(characters[i + 1]);
            characters[i + 2] = char.ToLowerInvariant(characters[i + 2]);
            i += 2;
        }
        return new string(characters);
    }
}
