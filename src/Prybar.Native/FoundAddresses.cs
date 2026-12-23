using Prybar.Core.Models;
using Prybar.Native.Extractors;

namespace Prybar.Native;

/// <summary>
/// Collects the addresses found in the texts of one file, each once. A finding that says more replaces one that says
/// less: a call with its HTTP method first, then one with a line number.
/// </summary>
internal sealed class FoundAddresses
{
    internal const int MaxStored = 2_000;

    /// <summary>Far above what is stored, so that the best ones are kept, but a limit on the memory for a hostile file.</summary>
    private const int MaxCollected = 200_000;

    private readonly Dictionary<(string? Method, string Url), ExtractedUrl> _found = [];

    public int Total => _found.Count;
    public int Calls => _found.Keys.Count(k => k.Method is not null);

    /// <summary>Some were not even counted.</summary>
    public bool IsFull => _found.Count >= MaxCollected;

    public void Add(IEnumerable<ExtractedUrl> urls)
    {
        foreach (var url in urls)
        {
            var known = url with { Confidence = Rate(url) };
            if (url.HttpMethod is not null)
                _found.Remove((null, url.Url));
            else if (_found.TryGetValue((null, url.Url), out var before) && before.LineNumber is null && url.LineNumber is not null)
                _found[(null, url.Url)] = known;
            if (!IsFull)
                _found.TryAdd((url.HttpMethod, url.Url), known);
        }
    }

    public IReadOnlyList<ExtractedUrl> Best()
    {
        var called = _found.Keys.Where(k => k.Method is not null).Select(k => k.Url).ToHashSet(StringComparer.Ordinal);
        return _found.Values
            .Where(u => u.HttpMethod is not null || !called.Contains(u.Url))
            .OrderBy(u => u.HttpMethod is null ? 1 : 0)
            .ThenBy(u => (int)Order(u.Confidence))
            .Take(MaxStored)
            .ToList();
    }

    private static int Order(ConfidenceLevel confidence) => confidence switch { ConfidenceLevel.High => 0, ConfidenceLevel.Medium => 1, _ => 2 };

    /// <summary>A text such as "/usr/lib" is no address, so a path alone counts only when it looks like one of an API.</summary>
    private static ConfidenceLevel Rate(ExtractedUrl url) =>
        url.Url.Contains("://", StringComparison.Ordinal) ? NativeArtifactExtractor.ConfidenceOf(url.Url)
        : url.HttpMethod is not null || ApiParts.Any(p => url.Url.Contains(p, StringComparison.OrdinalIgnoreCase)) ? ConfidenceLevel.Medium
        : ConfidenceLevel.Low;

    private static readonly string[] ApiParts = ["/api/", "/rest/", "/graphql", "/oauth", "/v1/", "/v2/", "/v3/", "/v4/"];
}
