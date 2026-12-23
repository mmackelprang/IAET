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
    /// <summary>Stands for a part of an address that the program fills in or that was cut.</summary>
    internal const string Placeholder = "{\u2026}";

    private const int MaxContext = 160;
    private const int MaxAddress = 2_000;

    public static IEnumerable<ExtractedUrl> Extract(string source, string sourceFile)
    {
        // Other libraries have classes with these names too.
        var clients = source.Contains("System.Net.Http", StringComparison.Ordinal) ? FindClients(source) : [];
        var hasRefit = source.Contains("using Refit;", StringComparison.Ordinal);
        var hasMvc = source.Contains("using Microsoft.AspNetCore.Mvc;", StringComparison.Ordinal) || source.Contains("using System.Web.Http;", StringComparison.Ordinal) || source.Contains("using System.Web.Mvc;", StringComparison.Ordinal);
        var hasRequests = source.Contains("System.Net.Http", StringComparison.Ordinal);

        var number = 0;
        foreach (var line in source.Split('\n'))
        {
            number++;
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
                if (ReadText(line, match.Index + match.Length) is not { Length: > 1 } url || url.Contains(' ', StringComparison.Ordinal))
                    continue;
                if (clients.Contains(match.Groups["receiver"].Value))
                    yield return Found(url, match.Groups["method"].Value, ConfidenceLevel.Medium);
                else if (url.StartsWith('/'))
                    yield return Found(url, null, ConfidenceLevel.Low);
            }
            if (hasRequests)
            {
                foreach (Match match in Message().Matches(line))
                {
                    if (ReadText(line, match.Index + match.Length) is { Length: > 1 } url && !url.Contains(' ', StringComparison.Ordinal))
                        yield return Found(url, match.Groups["method"].Value, ConfidenceLevel.Medium);
                }
            }
            if ((hasRefit || hasMvc) && Route().Match(line) is { Success: true } route && (route.Groups["server"].Success ? hasMvc : hasRefit)
                && ReadText(line, route.Index + route.Length) is { Length: > 1 } path && !path.Contains(' ', StringComparison.Ordinal))
            {
                yield return Found(path, route.Groups["method"].Value, ConfidenceLevel.Medium);
            }
            if (hasRequests)
            {
                foreach (Match match in ServerPath().Matches(line))
                {
                    if (ReadText(line, match.Index + match.Length) is { Length: > 2 } url && !url.Contains(' ', StringComparison.Ordinal) && !LocalFolders.Any(f => url.StartsWith(f, StringComparison.OrdinalIgnoreCase)))
                        yield return Found(url, null, ConfidenceLevel.Low);
                }
            }
            foreach (Match match in Address().Matches(line))
            {
                if (ReadText(line, match.Index) is { } text)
                    yield return Found(text.Split(' ', 2)[0], null, ConfidenceLevel.High);
            }
        }
    }

    /// <summary>
    /// The names that this file declares as HTTP clients only. A name that it also declares with another type is left
    /// out, because the scopes are not followed.
    /// </summary>
    private static HashSet<string> FindClients(string source)
    {
        var clients = new HashSet<string>(StringComparer.Ordinal);
        var others = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Declaration().Matches(source))
        {
            var type = match.Groups["type"].Value;
            if (type is "HttpClient" or "HttpClient?" or "System.Net.Http.HttpClient")
                clients.Add(match.Groups["name"].Value);
            else if (!Keywords.Contains(type))
                others.Add(match.Groups["name"].Value);
        }
        clients.ExceptWith(others);
        return clients;
    }

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "return", "await", "new", "in", "is", "as", "out", "ref", "throw", "else", "case", "goto", "using", "yield", "not", "and", "or", "when", "where", "this", "base",
    };

    /// <summary>
    /// Reads the text that starts here with <c>"</c> or <c>$"</c>. A variable part becomes its name or a placeholder, also
    /// when the program adds it behind the text. Null when the text does not end.
    /// </summary>
    private static string? ReadText(string line, int at)
    {
        var isFormat = line[at] == '$';
        at += isFormat ? 2 : 1;
        var text = new StringBuilder();
        for (; at < line.Length; at++)
        {
            if (text.Length > MaxAddress)
                return Cut(text.ToString());
            var c = line[at];
            if (c == '"')
                return text.Append(IsContinued(line, at + 1) ? Placeholder : string.Empty).ToString();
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
                    return text.Append(Placeholder).ToString();
                var part = line.AsSpan(at + 1, end - at - 1);
                text.Append(part.Length is > 0 and < 60 && IsName(part) ? $"{{{part}}}" : Placeholder);
                at = end;
            }
            else
            {
                text.Append(c);
            }
        }
        return null;
    }

    /// <summary>Keeps no half of a value, because it could be a credential that is not recognized any more.</summary>
    private static string Cut(string url) => url[..(url.LastIndexOfAny(['/', '?', '&', '#']) + 1)] + Placeholder;

    private static bool IsName(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            if (!char.IsLetterOrDigit(c) && c != '_')
                return false;
        }
        return true;
    }

    private static bool IsContinued(string line, int at)
    {
        while (at < line.Length && line[at] == ' ')
            at++;
        return at < line.Length && line[at] == '+';
    }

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
