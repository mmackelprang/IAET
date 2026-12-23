using System.Text.RegularExpressions;
using Prybar.Core.Models;

namespace Prybar.JsAnalysis;

public static partial class UrlExtractor
{
    private static readonly HashSet<string> IgnoredExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".css", ".png", ".jpg", ".jpeg", ".gif", ".svg", ".ico", ".woff", ".woff2",
        ".ttf", ".eot", ".mp3", ".mp4", ".webm", ".webp", ".map",
    };

    public static IReadOnlyList<ExtractedUrl> Extract(string jsContent, string sourceFile)
    {
        if (string.IsNullOrEmpty(jsContent))
            return [];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<ExtractedUrl>();
        var lines = jsContent.Split('\n');

        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var line = lines[lineIdx];
            // Made once per line: a minified file is one long line with many matches.
            string? context = null;
            foreach (Match match in UrlPattern().Matches(line))
            {
                var url = match.Groups[1].Value;
                if (string.IsNullOrWhiteSpace(url))
                    continue;

                if (IsIgnoredUrl(url))
                    continue;

                if (!seen.Add(url))
                    continue;

                results.Add(new ExtractedUrl
                {
                    Url = url,
                    SourceFile = sourceFile,
                    LineNumber = lineIdx + 1,
                    Context = context ??= StartOf(line),
                    Confidence = url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        ? ConfidenceLevel.High
                        : ConfidenceLevel.Medium,
                });
            }
        }

        return results;
    }

    private static string StartOf(string line)
    {
        var trimmed = line.AsSpan().Trim();
        return trimmed[..Math.Min(trimmed.Length, 120)].ToString();
    }

    private static bool IsIgnoredUrl(string url)
    {
        if (!url.StartsWith('/') && !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (var ext in IgnoredExtensions)
        {
            if (url.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    [GeneratedRegex("""["'`]((?:https?://[^\s"'`]+)|(?:/[a-zA-Z][a-zA-Z0-9_/\-.{}*]+))["'`]""")]
    private static partial Regex UrlPattern();
}
