using System.Text;
using System.Text.RegularExpressions;

namespace Iaet.Export.Generators;

/// <summary>
/// Hides values that look like credentials. It knows common forms only, so readers must still check a document before
/// they share it. The text is untrusted, so nothing here may take much longer than linear time: repetitions in the
/// patterns are bounded, atomic or cannot start again inside a failed match, and values are read by a scanner.
/// </summary>
internal static partial class SecretRedactor
{
    public const string Notice = "Redaction of credentials is best effort: read the file for secrets before you share it.";

    private const string Mark = "[REDACTED]";
    private const RegexOptions Options = RegexOptions.CultureInvariant;

    /// <summary>
    /// Names of secrets, with any prefix, as in client_secret and dbPassword. The weak ones are also common in messages
    /// ("unexpected token: x", "tests pass: 3"). PublicKeyToken identifies a .NET assembly and is public.
    /// </summary>
    private const string Keyword =
        @"(?:(?<strong>pass(?:word|wd|phrase|code)|pwd|secret|(?:api|access|private|secret|account|auth|client|encryption|signing|license|aes|des|rsa|hmac|master|shared|session)[_\- ]?key)"
        + @"|(?<sign>signature|(?<![A-Za-z])sig)|(?<!public_?key_?)token|credentials?|(?<![A-Za-z])pass)[0-9]{0,3}";

    /// <summary>The name and what stands before the value: a separator, or <c>" value="</c> as in .NET settings.</summary>
    [GeneratedRegex(Keyword + @"\\{0,8}[""']?(?:(?<sep>[ \t]{0,5}(?:=>|=|:)[ \t]{0,5})|(?<=[""'])[ \t]{1,5}value[ \t]{0,3}(?<sep>=)[ \t]{0,3})", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex SecretName();

    [GeneratedRegex("^[^=:]{0,60}?" + Keyword + "[=:]", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex StartsWithOtherName();

    [GeneratedRegex(@"^[&,;][A-Za-z0-9_.\-\[\] ]{1,40}[=:]", Options)]
    private static partial Regex NextName();

    [GeneratedRegex("<[A-Za-z0-9_:.-]{0,40}" + Keyword + @">(?<value>[^<\r\n]+)</", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex Element();

    [GeneratedRegex(@"[?&;](?:key|auth|sig)=(?<value>[^&\s""'<>#;\\]+)", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex QueryValue();

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]{0,40}PRIVATE KEY(?: BLOCK)?-----(?<value>[\s\S]*?)(?<end>-----END [A-Z0-9 ]{0,40}PRIVATE KEY(?: BLOCK)?-----|\z)", Options | RegexOptions.ExplicitCapture)]
    private static partial Regex PrivateKey();

    [GeneratedRegex("""
        (?<=://)[^/@\s"'?\#]+(?=@)
        | (?<![A-Za-z0-9])(?:AKIA|ASIA)[0-9A-Z]{16}
        | (?<![A-Za-z0-9])gh[pousr]_[A-Za-z0-9]{16,}
        | (?<![A-Za-z0-9])github_pat_[A-Za-z0-9_]{16,}
        | (?<![A-Za-z0-9])npm_[A-Za-z0-9]{30,}
        | (?<![A-Za-z0-9])SG\.[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}
        | (?<=hooks\.slack\.com/(?:services|workflows|triggers)/)[A-Za-z0-9/_-]{8,}
        | (?<![A-Za-z0-9])glpat-[A-Za-z0-9_-]{16,}
        | (?<![A-Za-z0-9])AIza[A-Za-z0-9_-]{20,}
        | (?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}(?:\.[A-Za-z0-9_-]*)?
        | (?<![A-Za-z0-9])xox[a-z]-[A-Za-z0-9-]{10,}
        | (?<![A-Za-z0-9])[rs]k_(?:live|test)_[A-Za-z0-9]{10,}
        | (?<=\bBearer[ ])[A-Za-z0-9\-._~+/]{16,}=*
        | (?<![A-Za-z0-9])MII[A-Za-z0-9+/]{40,}={0,2}
        """, Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Token();

    // These beginnings also occur in ordinary text, so the rest has to look generated.
    [GeneratedRegex(@"(?<![A-Za-z0-9])sk-(?!ssh-|ecdsa-)[A-Za-z0-9_-]{16,}|(?<=\bBasic )[A-Za-z0-9+/]{8,}={0,2}", Options)]
    private static partial Regex PossibleToken();

    // Always tested against the whole value: %40dmin is a password with an encoded @, not the format %40d.
    [GeneratedRegex(@"^(?:(?:0x)?%[-+ #0]*(?:[0-9]+|\*)?(?:\.(?:[0-9]+|\*)?)?(?:hh|h|ll|l|z|j|t|I64)?[diouxXeEfgGcspnS@]|\{[0-9]*(?::[^{}]*)?\}|[\[\]():/.,!?-])+$", Options)]
    private static partial Regex Format();

    [GeneratedRegex(@"^(?:\$\{[^{}]*\}|\$\([^()]*\)|\$[A-Z_]+|#\{[^{}]*\}|%[A-Z_]+%|<[^<>]*>|[*.]+|x{3,}|(?:null|nil|none|undefined|true|false|yes|no|on|off|required|optional|incorrect|invalid|missing|empty|wrong|expired|failed|unknown|accepted|rejected|denied|string|str|text|bool|int|char|bytes|object)[.,!?)}\]]*)$", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Placeholder();

    // YOUR_PASSWORD, [SECRET] or {password}, but not {hunter2}, which is how ODBC quotes a password.
    [GeneratedRegex(@"^(?:[A-Z_-]*|[\[{(%][A-Za-z_. -]*[\]})%])$", Options)]
    private static partial Regex NameOfValue();

    [GeneratedRegex(Keyword, Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex AnyKeyword();

    [GeneratedRegex("^(?:0x)?[0-9A-Fa-f]{1,16}h?[.,)]?$", Options)]
    private static partial Regex ShortHex();

    [GeneratedRegex(@"[A-Za-z0-9+/]{20,}={0,2}", Options)]
    private static partial Regex Base64Run();

    // The closing quote is optional: without it, a line full of quotes would be searched again from every quote.
    [GeneratedRegex(@"""(?>\\.|[^""\\\n])*""?", Options)]
    private static partial Regex StringLiteral();

    public static string Redact(string text)
    {
        text = PrivateKey().Replace(text, m => string.IsNullOrWhiteSpace(m.Groups["value"].Value) ? m.Value : Hide(m));
        return RedactValues(text);
    }

    /// <summary>In code, only string literals are changed, because <c>token = read()</c> is not a secret.</summary>
    public static string RedactCode(string code)
    {
        // A key can be split over several literals, so it is looked for before the literals are taken one by one.
        code = PrivateKey().Replace(code, m =>
        {
            // A program that reads keys holds only the first and last line, with code in between.
            var body = Base64Run().Replace(m.Groups["value"].Value, run => run.Value.Any(char.IsDigit) && run.Value.Any(char.IsUpper) && run.Value.Any(char.IsLower) ? Mark : run.Value);
            return !body.Contains(Mark, StringComparison.Ordinal) ? m.Value
                : m.Groups["end"].Length > 0 ? Hide(m)
                : m.Value.Replace(m.Groups["value"].Value, body, StringComparison.Ordinal);
        });
        return StringLiteral().Replace(code, m => RedactValues(m.Value));
    }

    private static string RedactValues(string text)
    {
        text = Element().Replace(text, m => IsPlaceholder(m.Groups["value"].Value) ? m.Value : Hide(m));
        text = RedactAssignments(text);
        text = QueryValue().Replace(text, m => IsPlaceholder(m.Groups["value"].Value) ? m.Value : Hide(m));
        text = Token().Replace(text, Mark);
        return PossibleToken().Replace(text, m => m.Value.EndsWith('=') || (m.Value.Any(char.IsDigit) && m.Value.Any(char.IsLetter)) ? Mark : m.Value);
    }

    /// <summary>A rejected value is searched again, because it can hold the real name: <c>Invalid token: password=x</c>.</summary>
    private static string RedactAssignments(string text)
    {
        StringBuilder? result = null;
        var copied = 0;
        for (var name = SecretName().Match(text); name.Success;)
        {
            var next = name.Index + name.Length;
            if (FindSecret(text, name) is var (start, end))
            {
                (result ??= new StringBuilder()).Append(text, copied, start - copied).Append(Mark);
                copied = next = end;
            }
            name = SecretName().Match(text, next);
        }
        return result is null ? text : result.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>
    /// The decision looks at no more than this many characters, and a longer value is a secret. So a rejected value
    /// costs little and an accepted one is passed only once, which keeps the time linear.
    /// </summary>
    private const int DecisionLength = 256;

    private static (int Start, int End)? FindSecret(string text, Match name)
    {
        var start = name.Index + name.Length;
        var slashes = 0;
        while (start + slashes < text.Length && text[start + slashes] == '\\')
            slashes++;
        var isQuoted = start + slashes < text.Length && text[start + slashes] is '"' or '\'';
        if (isQuoted)
            start += slashes + 1;

        int End(int limit) => isQuoted ? QuotedEnd(text, start, slashes, limit) : BareEnd(text, start, limit);
        var end = End(Math.Min(text.Length, start + DecisionLength));
        if (end - start >= DecisionLength)
            return (start, End(text.Length));
        return IsSecret(text, name, text[start..end], end, isQuoted) ? (start, end) : null;
    }

    /// <summary>
    /// The end of a value after a quote with <paramref name="slashes"/> backslashes in front. A quote inside the value
    /// has more: <c>\"</c> inside <c>"</c>, and <c>\\\"</c> inside <c>\"</c>.
    /// </summary>
    private static int QuotedEnd(string text, int start, int slashes, int limit)
    {
        var quote = text[start - 1];
        var run = 0;
        for (var i = start; i < limit; i++)
        {
            if (text[i] is '\r' or '\n')
                return i;
            if (text[i] == quote && (run < slashes || run % (2 * (slashes + 1)) == slashes))
                return i - Math.Min(run, slashes);
            run = text[i] == '\\' ? run + 1 : 0;
        }
        return limit;
    }

    /// <summary>
    /// The end of a value without quotes. The characters <c>&amp; , ;</c> can be part of a password, so they end it only
    /// before a space, the end, or another <c>name=</c>. Hiding a little too much is better than half a password.
    /// </summary>
    private static int BareEnd(string text, int start, int limit)
    {
        if (start < limit && text[start] == '{' && text.IndexOf('}', start, limit - start) is var close and > 0 && text.AsSpan(start, close - start).IndexOfAny('\r', '\n') < 0)
            return close + 1;
        var run = 0;
        for (var i = start; i < limit; i++)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c) || c is '"' or '\'' or '<' or '>')
                return i - (c is '"' or '\'' ? run : 0); // The backslash belongs to the quote.
            if (c is '&' or ',' or ';' && (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1]) || NextName().IsMatch(text.AsSpan(i, Math.Min(42, text.Length - i)))))
                return i;
            run = c == '\\' ? run + 1 : 0;
        }
        return limit;
    }

    /// <summary>
    /// After "=" or in quotes, every value counts, except placeholders. After ":" or with spaces around, the text can be
    /// a message, so a bare value counts only when
    /// - it has a digit or changes from lower to upper case inside the word, or
    /// - the name is a strong one (password, secret, some key) and the value is a single word: nothing follows on the
    ///   line but a separator. "password: letmein" is hidden, "password: wrong or missing" is a sentence and stays.
    /// </summary>
    private static bool IsSecret(string text, Match name, string value, int end, bool isQuoted)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed[0] is '=' or ':' || trimmed.StartsWith(Mark, StringComparison.Ordinal) || IsPlaceholder(trimmed))
            return false;
        // The signature of a file format is a fact worth reading. Real signatures are longer than 8 bytes.
        if (name.Groups["sign"].Success && ShortHex().IsMatch(trimmed))
            return false;
        if (isQuoted || name.Groups["sep"].ValueSpan is "=")
            return true;
        if (trimmed.Length < 4 || StartsWithOtherName().IsMatch(trimmed))
            return false;
        for (var i = 0; i < trimmed.Length; i++)
        {
            if (char.IsDigit(trimmed[i]) || (i > 0 && char.IsUpper(trimmed[i]) && char.IsLower(trimmed[i - 1])))
                return true;
        }
        return name.Groups["strong"].Success && trimmed.Any(char.IsLetter)
            && (end == text.Length || text[end] is '\r' or '\n' or '"' or '\'' or '<' || (end + 1 == text.Length && text[end] is ',' or ';') || NextName().IsMatch(text.AsSpan(end, Math.Min(42, text.Length - end))));
    }

    private static bool IsPlaceholder(string value)
    {
        // Decompilers print a line break as \n, which is not part of a format.
        if (value.IndexOf('\\', StringComparison.Ordinal) is var escape and > 0 && escape + 1 < value.Length && value[escape + 1] is 'n' or 'r' or 't' or '0')
            value = value[..escape];
        return value.Length <= DecisionLength
            && (Format().IsMatch(value) || Placeholder().IsMatch(value) || (NameOfValue().IsMatch(value) && AnyKeyword().IsMatch(value)));
    }

    /// <summary>Replaces the value and keeps what is around it.</summary>
    private static string Hide(Match match)
    {
        var value = match.Groups["value"];
        var start = value.Index - match.Index;
        return string.Concat(match.ValueSpan[..start], Mark, match.ValueSpan[(start + value.Length)..]);
    }
}
