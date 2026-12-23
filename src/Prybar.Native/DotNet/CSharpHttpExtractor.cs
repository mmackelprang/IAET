using System.Text;
using System.Text.RegularExpressions;
using Prybar.Core.Models;
using Prybar.Core.Utilities;

namespace Prybar.Native.DotNet;

/// <summary>
/// Finds addresses and HTTP calls in decompiled C#. Many classes have methods like <c>Get</c> and <c>Delete</c>, so a call
/// counts only when the source shows that it is made on an <c>HttpClient</c>. A wrong endpoint is worse than a missing one.
/// Every search has a fixed reach, so time grows with the length of the source only.
/// </summary>
internal static partial class CSharpHttpExtractor
{
    private const int MaxContext = 160;
    private const int MaxAddress = 2_000;

    /// <summary>How far the parts that the program adds to a text are followed.</summary>
    private const int MaxContinuation = 1_000;

    /// <param name="source">The source of one file.</param>
    /// <param name="sourceFile">Its name, for the findings.</param>
    /// <param name="loaded">
    /// The paths that the code of the program loads. The compiler writes a constant into the code where it is used, so one
    /// that is not among them is used nowhere. Null when they are not known.
    /// </param>
    /// <param name="unused">Receives the constants that were left out for this reason.</param>
    public static IEnumerable<ExtractedUrl> Extract(string source, string sourceFile, IReadOnlySet<string>? loaded = null, ISet<string>? unused = null)
    {
        var names = FindNames(source);
        var hasRefit = source.Contains("using Refit;", StringComparison.Ordinal);
        var hasMvc = source.Contains("using Microsoft.AspNetCore.Mvc;", StringComparison.Ordinal) || source.Contains("using System.Web.Http;", StringComparison.Ordinal) || source.Contains("using System.Web.Mvc;", StringComparison.Ordinal);
        var hasRequests = source.Contains("System.Net.Http", StringComparison.Ordinal);

        var number = 0;
        foreach (var line in source.Split('\n'))
        {
            number++;
            var read = 0;
            if (!line.Contains('"', StringComparison.Ordinal))
                continue;
            string? context = null;
            ExtractedUrl Found(string url, string? method, ConfidenceLevel confidence) => new()
            {
                Url = url,
                HttpMethod = method?.ToUpperInvariant(),
                SourceFile = sourceFile,
                LineNumber = number,
                Confidence = confidence,
                Context = context ??= ShortText.Of(line, MaxContext),
            };

            foreach (Match match in ClientCall().Matches(line))
            {
                if (ReadText(line, match.Index + match.Length, out _) is not { Length: > 1 } url || url.Contains(' ', StringComparison.Ordinal))
                    continue;
                var receiver = match.Groups["receiver"].Value;
                var uses = names.GetValueOrDefault(receiver);
                // Other libraries have classes with the name HttpClient too.
                if (hasRequests && uses.HasFlag(NameUse.Client) && !uses.HasFlag(NameUse.Other))
                    yield return Found(url, match.Groups["method"].Value, ConfidenceLevel.Medium);
                // A class around the client. Caches and stores have methods with these names too, and keys like paths.
                else if (IsServerPath(url) && (uses.HasFlag(NameUse.Remote) || IsRemote().IsMatch(receiver)) && !uses.HasFlag(NameUse.Store) && !IsStore().IsMatch(receiver))
                    yield return Found(url, null, ConfidenceLevel.Low);
            }
            if (hasRequests)
            {
                foreach (Match match in Message().Matches(line))
                {
                    if (ReadText(line, match.Index + match.Length, out _) is { Length: > 1 } url && !url.Contains(' ', StringComparison.Ordinal))
                        yield return Found(url, match.Groups["method"].Value, ConfidenceLevel.Medium);
                }
            }
            if ((hasRefit || hasMvc) && Route().Match(line) is { Success: true } route && (route.Groups["server"].Success ? hasMvc : hasRefit)
                && ReadText(line, route.Index + route.Length, out _) is { Length: > 1 } path && !path.Contains(' ', StringComparison.Ordinal))
            {
                yield return Found(path, route.Groups["method"].Value, ConfidenceLevel.Medium);
            }
            if (hasRequests)
            {
                foreach (Match match in ServerPath().Matches(line))
                {
                    if (ReadText(line, match.Index + match.Length, out _) is not { Length: > 2 } url || url.Contains(' ', StringComparison.Ordinal) || !IsServerPath(url))
                        continue;
                    if (loaded?.Contains(url) == false && line.AsSpan(0, match.Index).Contains("const string ", StringComparison.Ordinal))
                        unused?.Add(url);
                    else
                        yield return Found(url, null, ConfidenceLevel.Low);
                }
            }
            foreach (Match match in Address().Matches(line))
            {
                // A part of the address before.
                if (match.Index < read)
                    continue;
                if (ReadText(line, match.Index, out read) is { } text)
                    yield return Found(text.Split(' ', 2)[0], null, ConfidenceLevel.High);
            }
        }
    }

    [Flags]
    private enum NameUse
    {
        None = 0,
        Client = 1,
        Other = 2,

        /// <summary>Its type sounds like something that sends requests.</summary>
        Remote = 4,

        /// <summary>Its type sounds like something that keeps values.</summary>
        Store = 8,
    }

    /// <summary>
    /// What this file declares each name as. One name can have several types, because the scopes are not followed.
    /// </summary>
    private static Dictionary<string, NameUse> FindNames(string source)
    {
        var names = new Dictionary<string, NameUse>(StringComparer.Ordinal);
        foreach (Match match in Declaration().Matches(source))
        {
            var type = match.Groups["type"].Value;
            if (Keywords.Contains(type))
                continue;
            var use = type is "HttpClient" or "HttpClient?" or "System.Net.Http.HttpClient" ? NameUse.Client : NameUse.Other;
            if (IsRemote().IsMatch(type))
                use |= NameUse.Remote;
            if (IsStore().IsMatch(type))
                use |= NameUse.Store;
            var name = match.Groups["name"].Value;
            names[name] = names.GetValueOrDefault(name) | use;
        }
        return names;
    }

    [GeneratedRegex(@"http|api|client|rest(?!or)|web|request|server|endpoint|remote|proxy|gateway|backend", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex IsRemote();

    [GeneratedRegex(@"cache|redis|storage|dictionary|database|settings|registry", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex IsStore();

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "return", "await", "new", "in", "is", "as", "out", "ref", "throw", "else", "case", "goto", "using", "yield", "not", "and", "or", "when", "where", "this", "base",
    };

    private enum Reading
    {
        Done,

        /// <summary>The text goes on, but was too long or could not be followed.</summary>
        Cut,
        NoText,
    }

    /// <summary>
    /// Reads the text that starts here with <c>"</c> or <c>$"</c>, and what the program adds to it with <c>+</c>. A variable
    /// part becomes its name or a placeholder. Null when the first text does not end.
    /// </summary>
    /// <param name="line">The line.</param>
    /// <param name="at">Where the text starts.</param>
    /// <param name="end">The texts before this position belong to the result.</param>
    private static string? ReadText(string line, int at, out int end)
    {
        var start = end = at;
        var text = new StringBuilder();
        var reading = ReadLiteral(line, ref at, text);
        if (reading == Reading.NoText)
            return null;
        var last = Math.Min(line.Length, at + MaxContinuation);
        var hasInnerText = false;
        while (reading == Reading.Done && IsContinued(line, ref at))
        {
            var before = text.Length;
            if (at >= last)
                reading = Reading.Cut;
            else if (line[at] == '"' || (line[at] == '$' && at + 1 < line.Length && line[at + 1] == '"'))
                reading = ReadLiteral(line, ref at, text) == Reading.Done ? Reading.Done : Reading.Cut;
            else if (line[at] == '\'' && at + 2 < line.Length && line[at + 1] != '\\' && line[at + 2] == '\'')
                (_, at) = (text.Append(line[at + 1]), at + 3);
            else if (!SkipOperand(line, ref at, last, ref hasInnerText))
                reading = Reading.Cut;
            else if (!text.ToString(Math.Max(0, text.Length - AddressText.Placeholder.Length), Math.Min(text.Length, AddressText.Placeholder.Length)).Equals(AddressText.Placeholder, StringComparison.Ordinal))
                text.Append(AddressText.Placeholder);

            // An address has no spaces, so what follows is another text.
            if (text.Length > before && text.ToString(before, text.Length - before).IndexOf(' ', StringComparison.Ordinal) is >= 0 and var space)
            {
                text.Length = before + space;
                break;
            }
            if (text.Length > MaxAddress)
            {
                Shorten(text);
                reading = Reading.Cut;
            }
        }
        // Behind a call with texts of its own, the search goes on right after the start, so that these are found too.
        end = hasInnerText ? start + 1 : at;
        return (reading == Reading.Cut ? text.Append(AddressText.EndNotRead) : text).ToString();
    }

    /// <summary>Reads one text and goes behind it.</summary>
    private static Reading ReadLiteral(string line, ref int at, StringBuilder text)
    {
        var isFormat = line[at] == '$';
        at += isFormat ? 2 : 1;
        for (; at < line.Length; at++)
        {
            if (text.Length > MaxAddress)
            {
                Shorten(text);
                return Reading.Cut;
            }
            var c = line[at];
            if (c == '"')
            {
                at++;
                return Reading.Done;
            }
            if (c == '\\' && at + 1 < line.Length)
            {
                text.Append(line[++at] switch { '"' => '"', '\\' => '\\', '/' => '/', _ => ' ' });
            }
            else if (isFormat && c is '{' or '}' && at + 1 < line.Length && line[at + 1] == c)
            {
                text.Append(c);
                at++;
            }
            else if (isFormat && c == '{')
            {
                var end = EndOfHole(line, at + 1);
                if (end < 0)
                    return Reading.Cut;
                var part = line.AsSpan(at + 1, end - at - 1);
                text.Append(part.Length is > 0 and < 60 && IsName(part) ? $"{{{part}}}" : AddressText.Placeholder);
                at = end;
            }
            else
            {
                text.Append(c);
            }
        }
        return Reading.NoText;
    }

    /// <summary>Keeps no half of a value, because it could be a credential that is not recognized any more.</summary>
    private static void Shorten(StringBuilder text) => text.Length = text.ToString().LastIndexOfAny(['/', '?', '&', '#']) + 1;

    /// <summary>Goes to the operator, comma or bracket behind a value. False when it is not near.</summary>
    private static bool SkipOperand(string line, ref int at, int last, ref bool hasText)
    {
        var depth = 0;
        for (; at < last; at++)
        {
            switch (line[at])
            {
                case '"':
                    hasText = true;
                    for (at++; at < last && line[at] != '"'; at++)
                    {
                        if (line[at] == '\\')
                            at++;
                    }
                    break;
                case '\'':
                    at += at + 1 < line.Length && line[at + 1] == '\\' ? 3 : 2;
                    break;
                case '(' or '[' or '{':
                    depth++;
                    break;
                case ')' or ']' or '}' when depth-- == 0:
                case '+' or ',' or ';' or ':' when depth == 0:
                // Not "a?.b" and "a?[0]".
                case '?' when depth == 0 && !(at + 1 < line.Length && line[at + 1] is '.' or '['):
                    return true;
            }
        }
        return false;
    }

    private static bool IsName(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            if (!char.IsLetterOrDigit(c) && c != '_')
                return false;
        }
        return true;
    }

    /// <summary>Whether a <c>+</c> follows. If so, goes to what it adds.</summary>
    private static bool IsContinued(string line, ref int at)
    {
        var next = SkipSpace(line, at);
        if (next >= line.Length || line[next] != '+')
            return false;
        at = SkipSpace(line, next + 1);
        return true;
    }

    private static int SkipSpace(string line, int at)
    {
        while (at < line.Length && char.IsWhiteSpace(line[at]))
            at++;
        return at;
    }

    /// <summary>Not a path on a computer, and not the place of a window or picture inside a WPF program.</summary>
    private static bool IsServerPath(string url) => url.StartsWith('/') && !LocalFolders.Any(f => url.StartsWith(f, StringComparison.OrdinalIgnoreCase))
        && !url.Contains(";component/", StringComparison.OrdinalIgnoreCase) && !url.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase);

    /// <summary>The bracket that closes a part in a format text, which can hold texts itself; -1 when it is not near.</summary>
    private static int EndOfHole(string line, int at)
    {
        var depth = 0;
        var isInText = false;
        for (var last = Math.Min(line.Length, at + 500); at < last; at++)
        {
            var c = line[at];
            if (isInText && c == '\\')
                at++;
            else if (c == '"')
                isInText = !isInText;
            else if (!isInText && c == '{')
                depth++;
            else if (!isInText && c == '}' && depth-- == 0)
                return at;
        }
        return -1;
    }

    /// <summary>Paths on a computer, not on a server.</summary>
    private static readonly string[] LocalFolders = ["/tmp/", "/usr/", "/etc/", "/var/", "/home/", "/opt/", "/bin/", "/dev/", "/proc/", "/sys/", "/Library/", "/Applications/", "/Users/", "/mnt/"];

    /// <summary>
    /// A path that a file with HTTP code puts into a variable like <c>relUrl</c>, or gives to a <c>Uri</c> or a method like
    /// <c>CallApi</c>: the call itself may use the variable, or a class of the application around the client.
    /// </summary>
    [GeneratedRegex(@"(?:(?<![\w.])\w{0,60}(?:url|uri|path|endpoint|route)\w{0,60} = |\bnew Uri\((?:[^()"",]{1,100}, )?|(?<!\w)\w{0,60}(?:http|api|request|endpoint)\w{0,60}\((?:[\w.]{1,60}, ){0,2})(?=\$?""/[A-Za-z0-9{])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ServerPath();

    /// <summary>A type and a name, as in a field, a variable, a property or a parameter.</summary>
    [GeneratedRegex(@"\b(?<type>[A-Za-z_][\w.]{0,200}(?:<[^<>;()""\n]{0,200}>)?(?:\[\])?\??) (?<name>@?[A-Za-z_]\w{0,100})(?= ?[=;,){]| in )", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Declaration();

    /// <summary>The methods of <c>HttpClient</c> with an address, on a name of this class: <c>_client.GetStringAsync("...")</c>.</summary>
    [GeneratedRegex(@"(?<![\w.@)\]])(?:(?:this|base)\.)?(?<receiver>@?[A-Za-z_]\w{0,100})\.(?:(?<method>Get)(?:String|Stream|ByteArray|FromJson)?|(?<method>Post|Put|Patch)(?:AsJson)?|(?<method>Delete)(?:FromJson)?)Async(?:<[^()""]{1,200}>)?\((?=\$?"")", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex ClientCall();

    [GeneratedRegex(@"\bnew (?:System\.Net\.Http\.)?HttpRequestMessage\((?:System\.Net\.Http\.)?HttpMethod\.(?<method>Get|Post|Put|Delete|Patch|Head|Options), (?=\$?"")", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Message();

    /// <summary>Refit's <c>[Get("/items")]</c>, and <c>[HttpGet("items")]</c> of a server.</summary>
    [GeneratedRegex(@"^\s*\[(?<server>Http)?(?<method>Get|Post|Put|Delete|Patch|Head)\((?="")", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Route();

    [GeneratedRegex(@"\$?""(?=(?:https?|wss?)://[^""\s\\]{3})", RegexOptions.CultureInvariant)]
    private static partial Regex Address();
}
