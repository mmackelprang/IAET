using System.Text.RegularExpressions;
using Prybar.Core.Models;

namespace Prybar.Native.DotNet;

/// <summary>
/// Finds addresses and HTTP calls in decompiled C#. ILSpy writes one statement per line. Every pattern starts at a fixed
/// text and ends at the next quote, so time grows with the length of the source only.
/// </summary>
internal static partial class CSharpHttpExtractor
{
    private const int MaxContext = 160;

    public static IEnumerable<ExtractedUrl> Extract(string source, string sourceFile)
    {
        var number = 0;
        foreach (var line in source.Split('\n'))
        {
            number++;
            if (!line.Contains('"', StringComparison.Ordinal))
                continue;
            var trimmed = line.AsSpan().Trim();
            var context = trimmed[..Math.Min(trimmed.Length, MaxContext)].ToString();

            foreach (var match in new[] { ClientCall(), Message(), Route() }.SelectMany(p => p.Matches(line)))
            {
                var url = Unescape(match.Groups["url"].Value);
                // Other clients have methods with these names too, such as a cache with keys.
                if (url.Length < 2 || !url.Contains('/', StringComparison.Ordinal) || url.Contains(' ', StringComparison.Ordinal))
                    continue;
                yield return new ExtractedUrl
                {
                    Url = url,
                    HttpMethod = match.Groups["method"].Value.ToUpperInvariant(),
                    SourceFile = sourceFile,
                    LineNumber = number,
                    Confidence = ConfidenceLevel.Medium,
                    Context = context,
                };
            }
            foreach (Match match in Address().Matches(line))
            {
                yield return new ExtractedUrl
                {
                    Url = Unescape(match.Groups["url"].Value),
                    SourceFile = sourceFile,
                    LineNumber = number,
                    Confidence = ConfidenceLevel.High,
                    Context = context,
                };
            }
        }
    }

    private static string Unescape(string literal) =>
        literal.Contains('\\', StringComparison.Ordinal) ? literal.Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal) : literal;

    private const string Literal = """(?<url>(?:[^"\\]|\\.){1,2000})""" + "\"";

    /// <summary><c>client.GetFromJsonAsync&lt;Item&gt;($"/api/items/{id}")</c>.</summary>
    [GeneratedRegex(@"\.(?<method>Get|Post|Put|Delete|Patch)(?:String|Stream|ByteArray|FromJson|AsJson)?(?:Async)?(?:<[^()""]{1,200}>)?\(\$?""" + Literal, RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex ClientCall();

    /// <summary><c>new HttpRequestMessage(HttpMethod.Post, "...")</c>.</summary>
    [GeneratedRegex(@"HttpMethod\.(?<method>Get|Post|Put|Delete|Patch|Head|Options), \$?""" + Literal, RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Message();

    /// <summary>Refit's <c>[Get("/items")]</c>, and <c>[HttpGet("items")]</c> of a server.</summary>
    [GeneratedRegex(@"\[(?:Http)?(?<method>Get|Post|Put|Delete|Patch|Head)\(""" + Literal, RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Route();

    [GeneratedRegex("\"(?<url>(?:https?|wss?)://[^\"\\s\\\\]{3,2000})", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Address();
}
