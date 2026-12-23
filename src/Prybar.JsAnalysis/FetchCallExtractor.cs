using System.Text.RegularExpressions;
using Prybar.Core.Models;

namespace Prybar.JsAnalysis;

public static partial class FetchCallExtractor
{
    private const int MaxOptionsLength = 400;

    public static IReadOnlyList<ExtractedUrl> Extract(string jsContent, string sourceFile)
    {
        if (string.IsNullOrEmpty(jsContent))
            return [];

        var results = new List<ExtractedUrl>();
        var lines = jsContent.Split('\n');

        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var line = lines[lineIdx];

            for (var match = FetchPattern().Match(line); match.Success; match = match.NextMatch())
            {
                var url = match.Groups[1].Value;
                var method = "GET";
                // A minified file has many calls in one line, so the options must follow this call closely.
                var end = match.Index + match.Length;
                var options = line.AsSpan(end, Math.Min(MaxOptionsLength, line.Length - end));
                if (options.IndexOf("fetch(", StringComparison.Ordinal) is var next and >= 0)
                    options = options[..next];
                var methodMatch = FetchMethodPattern().Match(options.ToString());
                if (methodMatch.Success)
                    method = methodMatch.Groups[1].Value.ToUpperInvariant();

                results.Add(new ExtractedUrl
                {
                    Url = url,
                    HttpMethod = method,
                    SourceFile = sourceFile,
                    LineNumber = lineIdx + 1,
                    Confidence = ConfidenceLevel.High,
                });
            }

            foreach (Match match in XhrOpenPattern().Matches(line))
            {
                results.Add(new ExtractedUrl
                {
                    Url = match.Groups[2].Value,
                    HttpMethod = match.Groups[1].Value.ToUpperInvariant(),
                    SourceFile = sourceFile,
                    LineNumber = lineIdx + 1,
                    Confidence = ConfidenceLevel.High,
                });
            }
        }

        return results;
    }

    [GeneratedRegex("""fetch\(["'`]((?:/|https?://)[^"'`]+)["'`]""")]
    private static partial Regex FetchPattern();

    [GeneratedRegex("""method\s*:\s*["'`](\w+)["'`]""")]
    private static partial Regex FetchMethodPattern();

    [GeneratedRegex("""\.open\(["'`](\w+)["'`]\s*,\s*["'`]((?:/|https?://)[^"'`]+)["'`]""")]
    private static partial Regex XhrOpenPattern();
}
