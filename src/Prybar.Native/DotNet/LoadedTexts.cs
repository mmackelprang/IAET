using Prybar.Core.Models;
using Prybar.Core.Utilities;

namespace Prybar.Native.DotNet;

/// <summary>
/// Tells which constant paths a program uses. The compiler writes a constant into the code where it is used, and joins
/// neighbours: <c>host + BasePath + OrdersPath + "/"</c> loads the one text "/api/v1/orders/".
/// </summary>
internal static class LoadedTexts
{
    /// <summary>One for each character that is compared. Without this limit, texts made for it could take very long.</summary>
    internal const int MaxSteps = 50_000_000;

    /// <param name="constants">Constants with paths, which start with a slash.</param>
    /// <param name="loaded">The texts that the code loads.</param>
    /// <param name="maxSteps">When these are used up, the constants that are left count as used.</param>
    /// <returns>The constants that are used, with the longer paths that they are a part of.</returns>
    public static (List<ExtractedUrl> Used, List<ExtractedUrl> Joined) Find(IReadOnlyList<ExtractedUrl> constants, IEnumerable<string> loaded, int maxSteps = MaxSteps)
    {
        // A tree of the constants by their characters. Node 0 is the root.
        var next = new Dictionary<(int Node, char C), int>();
        var ends = new Dictionary<int, string>();
        var nodes = 0;
        foreach (var url in constants.Select(c => c.Url).Distinct(StringComparer.Ordinal))
        {
            var node = 0;
            foreach (var c in url)
            {
                if (!next.TryGetValue((node, c), out var child))
                    next[(node, c)] = child = ++nodes;
                node = child;
            }
            ends[node] = url;
        }

        var places = constants.DistinctBy(c => c.Url).ToDictionary(c => c.Url, StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var joined = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var text in loaded)
        {
            for (var start = text.IndexOf('/', StringComparison.Ordinal); start >= 0 && maxSteps > 0; start = start + 1 < text.Length ? text.IndexOf('/', start + 1) : -1)
            {
                var node = 0;
                for (var i = start; i < text.Length && maxSteps-- > 0 && next.TryGetValue((node, text[i]), out node); i++)
                {
                    if (!ends.TryGetValue(node, out var url))
                        continue;
                    used.Add(url);
                    // "/api" is a part of "/api/orders", but not of "/apiary".
                    if (text.Length > url.Length && text[0] == '/' && (url[^1] == '/' || i + 1 == text.Length || text[i + 1] is '/' or '?'))
                        joined.TryAdd(text, url);
                }
            }
        }
        var isComplete = maxSteps > 0;
        return (constants.Where(c => !isComplete || used.Contains(c.Url) || c.Url.EndsWith(AddressText.EndNotRead, StringComparison.Ordinal)).ToList(),
            joined.Where(j => CSharpHttpExtractor.IsServerPath(j.Key) && !j.Key.Contains(' ', StringComparison.Ordinal))
                .Select(j => places[j.Value] with { Url = j.Key }).ToList());
    }
}
