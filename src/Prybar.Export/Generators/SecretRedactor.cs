using System.Text;
using System.Text.RegularExpressions;
using Prybar.Core.Utilities;

namespace Prybar.Export.Generators;

/// <summary>
/// Hides values that look like credentials. It knows common forms only, so readers must still check a document before
/// they share it. The text is untrusted, so nothing here may take much longer than linear time: repetitions in the
/// patterns are bounded, atomic or cannot start again inside a failed match, and values are read by a scanner. As a
/// second barrier, a pattern that tests a whole value does not backtrack, and all others have a time limit, after which
/// the text is hidden.
/// </summary>
internal static partial class SecretRedactor
{
    public const string Notice = "Redaction of credentials is best effort: read the file for secrets before you share it. A value that looks like an address can be hidden too.";

    private const string Mark = "[REDACTED]";
    private const RegexOptions Options = RegexOptions.CultureInvariant;
    private const RegexOptions WholeValue = Options | RegexOptions.NonBacktracking;
    private const int TimeLimit = 2_000;

    /// <summary>
    /// Names of secrets, with any prefix, as in client_secret and dbPassword. The weak ones are also common in messages
    /// ("unexpected token: x", "tests pass: 3"). PublicKeyToken identifies a .NET assembly and is public.
    /// </summary>
    private const string Keyword =
        @"(?:(?<strong>pass(?:word|wd|phrase|code)|pwd|secret|(?:api|access|private|secret|account|auth|client|encryption|signing|license|aes|des|rsa|hmac|master|shared|session)[_\- ]?key|(?<![A-Za-z])psk)"
        + @"|(?<sign>signature|(?<![A-Za-z])sig)|(?<!public_?key_?)token|credentials?|session[_\-]?id|(?<![A-Za-z])pass)[0-9]{0,3}";

    /// <summary>
    /// The name and what stands before the value: a separator, <c>" value="</c> as in .NET settings, or only spaces,
    /// which count when the name is an option (<c>--password x</c>).
    /// </summary>
    [GeneratedRegex(Keyword + @"(?:\\{0,8}[""']?(?:(?<sep>[ \t]{0,40}(?:=>|:=|=|:)[ \t]{0,40}|%3D)|(?<=[""'])[ \t]{1,5}value[ \t]{0,3}(?<sep>=)[ \t]{0,3})|(?<space>[ \t]{1,5}))", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex SecretName();

    [GeneratedRegex("^[^=:]{0,60}?" + Keyword + "[=:]", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex StartsWithOtherName();

    [GeneratedRegex(@"^[&,;][A-Za-z0-9_.\-\[\] ]{1,40}[=:]", Options, TimeLimit)]
    private static partial Regex NextWords();

    [GeneratedRegex(@"^[&,;][A-Za-z0-9_.\-\[\]]{1,40}[=:]", Options, TimeLimit)]
    private static partial Regex NextName();

    [GeneratedRegex("<[A-Za-z0-9_:.-]{0,40}" + Keyword + @"(?:[ \t][^<>]{0,300})?>(?:(?<value>[^<\r\n]+)</|\s{0,20}<!\[CDATA\[(?<value>(?>[^\]]|\](?!\]>))+))", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex Element();

    // Settings files of macOS and iOS keep the name and the value in two elements.
    [GeneratedRegex("<key>[^<]{0,60}" + Keyword + @"</key>\s{0,40}<(?:string|data)>(?<value>[^<]+)", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex PropertyList();

    [GeneratedRegex(@"authorization[""']?[ \t]{0,3}[:=][ \t]{0,3}[""']?(?:token|bearer|api-?key)[ \t]{1,3}(?<value>[^\s""',;\\]{4,})", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex Authorization();

    [GeneratedRegex(@"[?&;](?:key|auth|sig)=(?<value>[^&\s""'<>#;\\]+)", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex QueryValue();

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]{0,40}PRIVATE KEY(?: BLOCK)?-----(?<value>[\s\S]*?)(?<end>-----END [A-Z0-9 ]{0,40}PRIVATE KEY(?: BLOCK)?-----|\z)", Options | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex PrivateKey();

    [GeneratedRegex("""
        (?<![A-Za-z0-9])(?:AKIA|ASIA)[0-9A-Z]{16}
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
        """, Options | RegexOptions.IgnorePatternWhitespace, TimeLimit)]
    private static partial Regex Token();

    // These beginnings also occur in ordinary text, so the rest has to look generated.
    [GeneratedRegex(@"(?<![A-Za-z0-9])sk-(?!ssh-|ecdsa-)[A-Za-z0-9_-]{16,}|(?<=\bBasic )[A-Za-z0-9+/]{8,}={0,2}|(?<=\b(?i:bearer) )[A-Za-z0-9\-._~+/]{16,}={0,2}", Options, TimeLimit)]
    private static partial Regex PossibleToken();

    // Always tested against the whole value: %40dmin is a password with an encoded @, not the format %40d.
    [GeneratedRegex(@"^(?:(?:0x)?%[-+ #0]*(?:[1-9][0-9]*|\*)?(?:\.(?:[0-9]+|\*)?)?(?:hh|h|ll|l|z|j|t|I64)?[diouxXeEfgGcspnS@]|\{[0-9]*(?::[^{}]*)?\}|[\[\]():/.,!?_-])+$", WholeValue)]
    private static partial Regex Format();

    [GeneratedRegex(@"^(?:\$\{[^{}]*\}|\$\([^()]*\)|\$[A-Z_]+|#\{[^{}]*\}|%[A-Z_]+%|<[^<>]*>|[*.]+|x{3,}|(?:null|nil|none|undefined|true|false|yes|no|on|off|required|optional|redacted|\(redacted\)|incorrect|invalid|missing|empty|wrong|expired|failed|unknown|accepted|rejected|denied|string|str|text|bool|int|char|bytes|object)[.,!?)}\]]*)$", WholeValue | RegexOptions.IgnoreCase)]
    private static partial Regex Placeholder();

    private const string NameWord =
        "(?:YOUR|MY|THE|NEW|OLD|SOME|DB|USER|ADMIN|APP|API|ACCESS|CLIENT|AUTH|REFRESH|BEARER|ID|INSERT|ENTER|HERE|KEY|APIKEY|REDACTED|PASSWORD|PASSWD|PASSPHRASE|PASSCODE|PASS|PWD|SECRET|TOKEN|CREDENTIALS?|SIGNATURE)";

    // YOUR_PASSWORD, [SECRET] or {password}. TOPSECRET can be a password, and {hunter2} is how ODBC quotes one.
    [GeneratedRegex("^(?:" + NameWord + "(?:[_-]" + NameWord + @")*|[\[{(%](?i:" + NameWord + "(?:[_. -]" + NameWord + @")*)[\]})%])$", WholeValue)]
    private static partial Regex NameOfValue();

    // "password: UTF8 encoded", "signature: RSA2048", "Access key: Ctrl+F5".
    [GeneratedRegex(@"^(?:UTF-?(?:8|16|32)(?:LE|BE)?|ASCII|BASE-?64|MD[245]|(?:HMAC-?)?SHA-?[0-9]{1,3}|RSA-?[0-9]{0,4}|AES-?[0-9]{0,3}|EC?DSA|ED25519|(?:Ctrl|Alt|Shift|Cmd|Win)(?:\+[A-Za-z0-9]{1,6})+)[.,;)]?$", WholeValue | RegexOptions.IgnoreCase)]
    private static partial Regex AlgorithmOrShortcut();

    [GeneratedRegex(Keyword, Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex AnyKeyword();

    [GeneratedRegex("^(?:0x)?[0-9A-Fa-f]{1,16}h?[.,)]?$", WholeValue)]
    private static partial Regex ShortHex();

    [GeneratedRegex(@"[A-Za-z0-9+/]{20,}={0,2}", Options, TimeLimit)]
    private static partial Regex Base64Run();

    public static string Redact(string text) => OrHide(() => Hide(text, Find(text)));

    /// <summary>In code, only string literals are changed, because <c>token = read()</c> is not a secret.</summary>
    /// <param name="code">C#, C, JavaScript or what a decompiler writes.</param>
    /// <param name="isCSharp">Whether <c>@"..."</c> is a C# text, in which a backslash is only a character. Objective-C writes the same sign before a text with escapes.</param>
    public static string RedactCode(string code, bool isCSharp = false) => OrHide(() =>
    {
        // A key can be split over several literals, so it is looked for before the literals are taken one by one.
        code = PrivateKey().Replace(code, m =>
        {
            // A program that reads keys holds only the first and last line, with code in between.
            var value = m.Groups["value"].Value;
            var body = Base64Run().Replace(value, run => run.Value.Any(char.IsDigit) && run.Value.Any(char.IsUpper) && run.Value.Any(char.IsLower) ? Mark : run.Value);
            return !body.Contains(Mark, StringComparison.Ordinal) ? m.Value
                : m.Value[..(m.Groups["value"].Index - m.Index)] + (m.Groups["end"].Length > 0 ? MarkLines(value) : body) + m.Groups["end"].Value;
        });
        return RedactLiterals(code, isCSharp: isCSharp);
    });

    /// <summary>The mark, once for each line of the hidden text, so that the lines after it keep their numbers.</summary>
    internal static string MarkLines(ReadOnlySpan<char> hidden, string mark = Mark) =>
        hidden.Count('\n') is > 0 and var lines ? string.Join('\n', Enumerable.Repeat(mark, lines + 1)) : mark;

    /// <summary>
    /// The texts in code that only the names around them show to be secrets. In a list of the texts of a function, nothing
    /// else tells what they are.
    /// </summary>
    public static HashSet<string> NamedSecrets(string code)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        OrHide(() => RedactLiterals(code, found));
        return found;
    }

    /// <summary>Hides everything when a pattern runs out of time: a gap in the output is better than a leak or a crash.</summary>
    internal static string OrHide(Func<string> redact)
    {
        try
        {
            return redact();
        }
        catch (RegexMatchTimeoutException)
        {
            return Mark;
        }
    }

    /// <summary>
    /// Reads each literal as the text it stands for. Literals with only spaces between them are one text: zword ends a
    /// literal after <c>\x2f</c> when the next letter could be read as a hexadecimal digit.
    /// </summary>
    private static string RedactLiterals(string code, ISet<string>? found = null, bool isCSharp = false)
    {
        var secrets = new List<(int Start, int End)>();
        var text = new StringBuilder();
        var positions = new List<int>();
        var names = new CodeNames(secrets, found);
        for (var i = 0; i < code.Length;)
        {
            // Not a literal, but a character: '"' or '('.
            if (code[i] == '\'' && CharacterEnd(code, i) is > 0 and var next)
            {
                i = next;
                continue;
            }
            if (code[i] == '/' && i + 1 < code.Length && code[i + 1] is '/' or '*')
            {
                var close = code[i + 1] == '/' ? code.IndexOf('\n', i) : code.IndexOf("*/", i + 2, StringComparison.Ordinal);
                var start = i;
                i = close < 0 ? code.Length : close;
                // In documentation, "The default is "Password:".</returns>" has no value.
                foreach (var (from, to) in Find(code[start..i]).Where(s => code.AsSpan(start + s.Start, s.End - s.Start).IndexOf("</") < 0))
                    secrets.Add((start + from, start + to));
                i = Math.Min(code.Length, i + (code[start + 1] == '*' ? 2 : 0));
                continue;
            }
            if (code[i] != '"')
            {
                if (char.IsLetter(code[i]) || code[i] == '_')
                {
                    var start = i;
                    while (i < code.Length && (char.IsLetterOrDigit(code[i]) || code[i] == '_'))
                        i++;
                    // The L of L"text" is no name.
                    if (i == code.Length || code[i] != '"')
                        names.Word(code[start..Math.Min(i, start + 200)]);
                }
                else
                {
                    i += char.IsWhiteSpace(code[i]) ? 1 : names.Symbol(code, i);
                }
                continue;
            }

            var isVerbatim = isCSharp && ((i > 0 && code[i - 1] == '@') || (i > 1 && code[i - 1] == '$' && code[i - 2] == '@'));
            var isFormat = (i > 0 && code[i - 1] == '$') || (i > 1 && code[i - 1] == '@' && code[i - 2] == '$');
            text.Clear();
            positions.Clear();
            int end;
            for (var open = i; ;)
            {
                if (isVerbatim)
                {
                    end = ReadVerbatim(code, open + 1, text, positions);
                }
                else
                {
                    end = LiteralEnd(code, open + 1);
                    CStringEscapes.Decode(code, open + 1, end, text, positions);
                }
                i = Math.Min(code.Length, end + 1);
                open = NextLiteral(code, i);
                if (open < 0 || end == code.Length || code[end] != '"')
                    break;
            }
            var value = text.ToString();
            // In $"userToken:{userToken}" the value is not in the code.
            foreach (var (from, to) in Find(value).Where(s => !isFormat || s.End - s.Start > DecisionLength || !OnlyHole().IsMatch(value[s.Start..s.End])))
                secrets.Add((positions[from], to < positions.Count ? positions[to] : end));
            if (positions.Count > 0)
                names.Text(new Literal(positions[0], end, value, isFormat));
            else
                names.Text(new Literal(end, end, string.Empty, isFormat));
        }
        names.End();
        return Hide(code, secrets);
    }

    /// <summary>The position behind <c>'x'</c>, <c>'\n'</c> or <c>'\u0041'</c>, or -1 for another use of the quote.</summary>
    private static int CharacterEnd(string code, int i)
    {
        if (i + 2 >= code.Length)
            return -1;
        if (code[i + 1] != '\\')
            return code[i + 2] == '\'' && code[i + 1] != '\'' ? i + 3 : -1;
        for (var end = i + 3; end < Math.Min(code.Length, i + 12) && code[end] != '\n'; end++)
        {
            if (code[end] == '\'')
                return end + 1;
        }
        return -1;
    }

    /// <summary>The position of the closing quote, or of the line end when there is none.</summary>
    private static int LiteralEnd(string code, int i)
    {
        while (i < code.Length && code[i] is not ('"' or '\n'))
            i += code[i] == '\\' && i + 1 < code.Length && code[i + 1] != '\n' ? 2 : 1;
        return i;
    }

    /// <summary>
    /// Reads a C# text such as <c>@"C:\"</c>, which can have several lines and has a quote written twice.
    /// </summary>
    /// <returns>The position of the closing quote, or the end of the code.</returns>
    private static int ReadVerbatim(string code, int i, StringBuilder text, List<int> positions)
    {
        for (; i < code.Length; i++)
        {
            var at = i;
            if (code[i] == '"' && (++i == code.Length || code[i] != '"'))
                return at;
            text.Append(code[at]);
            positions.Add(at);
        }
        return code.Length;
    }

    /// <summary>The position of the quote of a literal that follows after nothing but spaces, or -1.</summary>
    private static int NextLiteral(string code, int i)
    {
        while (i < code.Length && char.IsWhiteSpace(code[i]))
            i++;
        if (i < code.Length && code[i] is 'L' or 'u' or 'U')
            i += string.CompareOrdinal(code, i, "u8", 0, 2) == 0 ? 2 : 1;
        return i < code.Length && code[i] == '"' ? i : -1;
    }

    /// <summary>
    /// Finds secrets in the text as it is, and as it reads when its escapes are decoded: a decompiler can print
    /// <c>//</c> as <c>\x2f\x2f</c>, and nothing says whether a text was decoded before.
    /// </summary>
    private static List<(int Start, int End)> Find(string text)
    {
        var secrets = FindPlain(text);
        if (text.Contains('\\', StringComparison.Ordinal))
        {
            var decoded = new StringBuilder(text.Length);
            var positions = new List<int>(text.Length);
            CStringEscapes.Decode(text, 0, text.Length, decoded, positions);
            if (decoded.Length != text.Length)
                secrets.AddRange(FindPlain(decoded.ToString()).Select(s => (positions[s.Start], s.End < positions.Count ? positions[s.End] : text.Length)));
        }
        return secrets;
    }

    private static List<(int Start, int End)> FindPlain(string text)
    {
        var secrets = new List<(int Start, int End)>();
        Add(PrivateKey(), string.IsNullOrWhiteSpace);
        Add(Element(), IsPlaceholder);
        Add(PropertyList(), IsPlaceholder);
        FindAssignments(text, secrets);
        FindSql(text, secrets);
        Add(QueryValue(), IsPlaceholder);
        Add(Authorization(), v => IsPlaceholder(v) || AnyKeyword().Match(v).Length == v.Length);
        FindUserInfo(text, secrets);
        foreach (var token in Token().EnumerateMatches(text))
            secrets.Add((token.Index, token.Index + token.Length));
        foreach (var token in PossibleToken().EnumerateMatches(text))
        {
            var value = text.AsSpan(token.Index, token.Length);
            if (value[^1] == '=' || (value.ContainsAnyInRange('0', '9') && value.IndexOfAnyExceptInRange('0', '9') >= 0))
                secrets.Add((token.Index, token.Index + token.Length));
        }
        return secrets;

        void Add(Regex pattern, Func<string, bool> isHarmless)
        {
            for (var match = pattern.Match(text); match.Success; match = match.NextMatch())
            {
                var value = match.Groups["value"];
                if (!isHarmless(value.Value))
                    secrets.Add((value.Index, value.Index + value.Length));
            }
        }
    }

    /// <summary>
    /// Finds the user and password of web addresses. A password can hold <c>@ / ? #</c>, so everything up to the last
    /// <c>@</c> before a space or quote counts, once the part up to the first slash holds a <c>:</c> or <c>@</c>.
    /// This also hides the port in <c>http://host:80/@name</c>, because it could be a password.
    /// </summary>
    private static void FindUserInfo(string text, List<(int Start, int End)> secrets)
    {
        for (var i = text.IndexOf("://", StringComparison.Ordinal); i >= 0;)
        {
            var end = i;
            while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not ('"' or '\''))
                end++;
            var at = text.LastIndexOf('@', end - 1, end - i);
            while (i >= 0 && i + 3 <= at)
            {
                var start = i + 3;
                var first = text.AsSpan(start, end - start).IndexOfAny(UserInfoEnd);
                if (first >= 0 && text[start + first] is ':' or '@')
                {
                    if (at > start && !IsPlaceholder(text[start..Math.Min(at, start + DecisionLength + 1)]))
                        secrets.Add((start, at));
                    break;
                }
                i = text.IndexOf("://", start, end - start, StringComparison.Ordinal);
            }
            i = text.IndexOf("://", end, StringComparison.Ordinal);
        }
    }

    private static readonly System.Buffers.SearchValues<char> UserInfoEnd = System.Buffers.SearchValues.Create(":@/?#");

    /// <summary>Replaces each part, and parts that overlap or touch only once.</summary>
    private static string Hide(string text, List<(int Start, int End)> secrets)
    {
        if (secrets.Count == 0)
            return text;
        secrets.Sort();
        var result = new StringBuilder(text.Length);
        var copied = 0;
        foreach (var (start, end) in secrets)
        {
            if (start > copied || copied == 0)
                result.Append(text, copied, start - copied).Append(MarkLines(text.AsSpan(start, end - start)));
            copied = Math.Max(copied, end);
        }
        return result.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>A rejected value is searched again, because it can hold the real name: <c>Invalid token: password=x</c>.</summary>
    private static void FindAssignments(string text, List<(int Start, int End)> secrets)
    {
        var quotes = new ValueEnds.Quotes();
        for (var name = SecretName().Match(text); name.Success;)
        {
            var next = name.Index + name.Length;
            if ((!name.Groups["space"].Success || IsOption(text, name.Index)) && FindSecret(text, name, quotes) is var (start, end))
            {
                secrets.Add((start, end));
                next = AddParts(text, start, Math.Max(next, end), secrets);
            }
            else if (HiddenText().Match(text, next) is { Success: true } hidden)
            {
                next = AddParts(text, next + 1, next + hidden.Length, secrets);
            }
            name = SecretName().Match(text, next);
        }
    }

    /// <summary>Adds the other parts of a value that is put together: <c>'a' + 'b'</c>.</summary>
    /// <returns>Where to go on.</returns>
    private static int AddParts(string text, int start, int end, List<(int Start, int End)> secrets)
    {
        if (text[start - 1] is not ('"' or '\''))
            return end;
        var next = end;
        while (NextPart().Match(text, next) is { Success: true } join)
        {
            var from = next + join.Length;
            end = QuotedEnd(text, from, 0, text.Length);
            secrets.Add((from, end));
            next = end;
        }
        return end;
    }

    /// <summary>A value that another reader has hidden already.</summary>
    [GeneratedRegex(@"\G[""']\[REDACTED\]", Options, TimeLimit)]
    private static partial Regex HiddenText();

    [GeneratedRegex(@"\G(?<quote>[""'])\s{0,40}(?:\+|\|\|)\s{0,40}[Nn]?\k<quote>(?!\k<quote>)", Options, TimeLimit)]
    private static partial Regex NextPart();

    /// <summary>True when the word that goes on at <paramref name="i"/> is a command line option, as in <c>--db-password</c>.</summary>
    private static bool IsOption(string text, int i)
    {
        var start = i;
        while (start > 0 && i - start < 40 && (char.IsAsciiLetterOrDigit(text[start - 1]) || text[start - 1] is '-' or '_'))
            start--;
        return start < i && text[start] == '-';
    }

    /// <summary>
    /// The decision looks at no more than this many characters, and a longer value is a secret. So a rejected value
    /// costs little and an accepted one is passed only once, which keeps the time linear.
    /// </summary>
    private const int DecisionLength = 256;

    private static (int Start, int End)? FindSecret(string text, Match name, ValueEnds.Quotes quotes)
    {
        var start = name.Index + name.Length;
        // PASSWORD=(N'x')
        if (start < text.Length && text[start] == '(' && AfterSpace(text, start + 1) is var inBracket && SqlTextAt(text, inBracket, 1) is not null)
            start = inBracket;
        if (SqlTextAt(text, start, DecisionLength) is var (sqlStart, sqlEnd))
        {
            if (sqlEnd - sqlStart >= DecisionLength)
                return SqlTextAt(text, start);
            return IsSecret(text, name, text[sqlStart..sqlEnd], sqlEnd, isQuoted: true) ? (sqlStart, sqlEnd) : null;
        }
        var slashes = 0;
        while (start + slashes < text.Length && text[start + slashes] == '\\')
            slashes++;
        var isQuoted = start + slashes < text.Length && text[start + slashes] is '"' or '\'';
        if (isQuoted)
            start += slashes + 1;

        int End(int limit) => isQuoted ? QuotedEnd(text, start, slashes, limit) : BareEnd(text, start, limit);
        var end = End(Math.Min(text.Length, start + DecisionLength));
        if (end - start >= DecisionLength)
            end = End(text.Length);
        else if (!IsSecret(text, name, text[start..end], end, isQuoted) && !(!isQuoted && IsSecretBeforeWords(text, name, start, end)))
            return null;
        return (start, isQuoted ? end : ValueEnds.WithNextSecret(text, start, end, quotes));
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
        if (start < limit && text[start] == '{')
        {
            var close = text.AsSpan(start, limit - start).IndexOfAny('}', '\r', '\n');
            if (close >= 0 && text[start + close] == '}')
                return start + close + 1;
            // Without an end, the rest of the line counts. It is not read again, however many such values it holds.
            if (limit == text.Length && limit - start > DecisionLength)
                return close >= 0 ? start + close : limit;
        }
        var run = 0;
        for (var i = start; i < limit; i++)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c) || c is '"' or '\'' or '<' or '>')
                return i - (c is '"' or '\'' ? run : 0); // The backslash belongs to the quote.
            if (c is '&' or ',' or ';' && (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1]) || IsBeforeName(text, i)))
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
        if (isQuoted || name.Groups["sep"].ValueSpan is "=" or "%3D" or "%3d" || name.Groups["sep"].ValueSpan.Contains(":=", StringComparison.Ordinal))
            return true;
        // In a list of names and values, a short value is no word of a message.
        var isInList = IsBeforeName(text, end);
        if ((trimmed.Length < 4 && !isInList) || StartsWithOtherName().IsMatch(trimmed) || AlgorithmOrShortcut().IsMatch(trimmed))
            return false;
        // How parsers complain about source text.
        if (trimmed.Length < 16 && text.AsSpan(0, name.Index).EndsWith("unexpected ", StringComparison.OrdinalIgnoreCase))
            return false;
        for (var i = 0; i < trimmed.Length; i++)
        {
            if (char.IsDigit(trimmed[i]) || (i > 0 && char.IsUpper(trimmed[i]) && char.IsLower(trimmed[i - 1])))
                return true;
        }
        return isInList || (name.Groups["strong"].Success && trimmed.Any(char.IsLetter)
            && (end == text.Length || text[end] is '\r' or '\n' or '"' or '\'' or '<' || (end + 1 == text.Length && text[end] is ',' or ';')
                || (name.Groups["space"].Success && text.AsSpan(end).TrimStart(' ') is ['-', ..]) || NextWords().IsMatch(text.AsSpan(end, Math.Min(42, text.Length - end)))));
    }

    /// <summary>
    /// Whether the value is a secret when it ends before the first words with a sign after them. In
    /// <c>password: ab;cd,my thing = 5</c>, "my" can be a part of the password or of the name. It does not decide
    /// whether something is hidden, only how much.
    /// </summary>
    private static bool IsSecretBeforeWords(string text, Match name, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            if (text[i] is '&' or ',' or ';' && NextWords().IsMatch(text.AsSpan(i, Math.Min(42, text.Length - i))))
                return IsSecret(text, name, text[start..i], i, isQuoted: false);
        }
        return false;
    }

    private static bool IsBeforeName(string text, int at) =>
        (at < text.Length && NextName().IsMatch(text.AsSpan(at, Math.Min(42, text.Length - at)))) || ValueEnds.IsBeforeName(text, at);

    private static bool IsPlaceholder(string value)
    {
        // Decompilers print a line break as \n, which is not part of a format.
        if (value.IndexOf('\\', StringComparison.Ordinal) is var escape and > 0 && escape + 1 < value.Length && value[escape + 1] is 'n' or 'r' or 't' or '0')
            value = value[..escape];
        return value.Length <= DecisionLength
            && (Format().IsMatch(value) || Placeholder().IsMatch(value) || (NameOfValue().IsMatch(value) && AnyKeyword().IsMatch(value)));
    }
}
