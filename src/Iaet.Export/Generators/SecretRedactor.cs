using System.Text.RegularExpressions;

namespace Iaet.Export.Generators;

/// <summary>
/// Hides values that look like credentials. It knows common forms only, so readers must still check a document before
/// they share it. The text is untrusted: every pattern runs in linear time, because repetitions are atomic, bounded,
/// or cannot start again inside a failed match.
/// </summary>
internal static partial class SecretRedactor
{
    public const string Notice = "Redaction of credentials is best effort: read the file for secrets before you share it.";

    private const string Mark = "[REDACTED]";
    private const RegexOptions Options = RegexOptions.CultureInvariant;

    private const string Keyword =
        @"(?:pass(?:word|wd|phrase|code)|pwd|secret|token|credentials?|signature|(?<![A-Za-z])sig|(?:api|access|private|secret|account|auth|client|encryption|signing|license)[_\- ]?key)[0-9]{0,3}";

    // Three kinds of value: in escaped quotes (JSON inside a string), in plain quotes, or bare. The name may have any
    // prefix, as in client_secret and dbPassword, so nothing is required in front of it.
    [GeneratedRegex(Keyword + @"\\*[""']?(?<sep>[ \t]{0,5}(?:=>|=|:)[ \t]{0,5})(?:(?<open>\\+"")(?<value>(?>\\{3,}""|\\[^""\r\n]|[^""\\\r\n])*)|(?<open>\\*')(?<value>[^'\r\n]*)|(?<open>"")(?<value>(?>\\[^\r\n]|[^""\\\r\n])*)|(?<value>(?>[^\s&;,""'<>\\]+)))", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex Assignment();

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
    [GeneratedRegex(@"(?<![A-Za-z0-9])sk-[A-Za-z0-9_-]{16,}|(?<=\bBasic )[A-Za-z0-9+/]{8,}={0,2}", Options)]
    private static partial Regex PossibleToken();

    [GeneratedRegex(@"^(?:0x)?%[-+ #0-9.*]*(?:hh|h|ll|l|z|j|t|I64)?[diouxXeEfgGcspnS@]|^\{|^\$[{(]|^\$[A-Z_]+$|^<|^[*.]+$|^(?:null|nil|none|undefined|true|false|required|optional|incorrect|invalid|missing|empty)\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Placeholder();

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
        text = Element().Replace(text, m => IsPlaceholder(m) ? m.Value : Hide(m));
        text = Assignment().Replace(text, m => IsSecretAssignment(m) ? Hide(m) : m.Value);
        text = QueryValue().Replace(text, m => IsPlaceholder(m) ? m.Value : Hide(m));
        text = Token().Replace(text, Mark);
        return PossibleToken().Replace(text, m => m.Value.EndsWith('=') || (m.Value.Any(char.IsDigit) && m.Value.Any(char.IsLetter)) ? Mark : m.Value);
    }

    private static bool IsPlaceholder(Match match) => Placeholder().IsMatch(match.Groups["value"].ValueSpan);

    private static bool IsSecretAssignment(Match match)
    {
        var value = match.Groups["value"].ValueSpan.Trim();
        if (value.IsEmpty || value[0] is '=' or ':' || IsPlaceholder(match) || value.StartsWith(Mark, StringComparison.Ordinal))
            return false;
        if (match.Groups["open"].Success || match.Groups["sep"].ValueSpan is "=")
            return true;
        // "password: wrong" is a message, so a bare value behind a colon or a space has to look like a password.
        if (value.Length < 4)
            return false;
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsDigit(value[i]) || (i > 0 && char.IsUpper(value[i]) && char.IsLower(value[i - 1])))
                return true;
        }
        return false;
    }

    /// <summary>Replaces the value and keeps what is around it.</summary>
    private static string Hide(Match match)
    {
        var value = match.Groups["value"];
        var start = value.Index - match.Index;
        return string.Concat(match.ValueSpan[..start], Mark, match.ValueSpan[(start + value.Length)..]);
    }
}
