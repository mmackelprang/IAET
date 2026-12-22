using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Iaet.Catalog;
using Iaet.Core.Models;

namespace Iaet.Export;

/// <summary>
/// What the captured requests of one endpoint show about how to call it. Holds names, media types
/// and status codes only, never captured values, so it is safe to write to an export.
/// </summary>
internal sealed partial record EndpointShape
{
    /// <summary>The path template, with a distinct name for each parameter.</summary>
    public required string Path { get; init; }

    public required IReadOnlyList<string> PathParameters { get; init; }

    public required IReadOnlyList<string> QueryParameters { get; init; }

    public BodyShape? RequestBody { get; init; }

    public required IReadOnlyList<ResponseShape> Responses { get; init; }

    /// <summary>Groups captured requests by <see cref="EndpointSignature.Normalized"/>.</summary>
    public static ILookup<string, CapturedRequest> GroupBySignature(IReadOnlyList<CapturedRequest> requests) =>
        requests.ToLookup(r => EndpointNormalizer.Normalize(r.HttpMethod, r.Url), StringComparer.Ordinal);

    /// <summary>
    /// The requests whose response bodies describe the endpoint: the successful ones, or all of them
    /// when no successful response had a body.
    /// </summary>
    public static IReadOnlyList<CapturedRequest> SchemaSources(IEnumerable<CapturedRequest> requests)
    {
        var withBody = requests.Where(r => !string.IsNullOrEmpty(r.ResponseBody)).ToList();
        var successful = withBody.Where(r => r.ResponseStatus is >= 200 and < 300).ToList();
        return successful.Count > 0 ? successful : withBody;
    }

    public static EndpointShape From(EndpointSignature signature, IEnumerable<CapturedRequest> requests)
    {
        var observed = requests.ToList();
        var names = new List<string>();
        var path = PathParameterPattern().Replace(signature.NormalizedPath, m =>
        {
            var name = names.Count == 0 ? "id" : $"id{names.Count + 1}";
            names.Add(name);
            return $"{{{name}}}";
        });

        var schemaStatuses = SchemaSources(observed).Select(r => r.ResponseStatus).ToHashSet();

        return new EndpointShape
        {
            Path = path,
            PathParameters = names,
            QueryParameters = observed
                .SelectMany(r => FormFieldNames(QueryOf(r.Url)))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList(),
            RequestBody = RequestBodyOf(observed),
            Responses = observed
                .Where(r => r.ResponseStatus is >= 100 and <= 599)
                .GroupBy(r => r.ResponseStatus)
                .OrderBy(g => g.Key)
                .Select(g => new ResponseShape(
                    g.Key,
                    g.Where(r => !string.IsNullOrEmpty(r.ResponseBody))
                        .GroupBy(r => MediaTypeOf(r.ResponseHeaders, r.ResponseBody!), StringComparer.OrdinalIgnoreCase)
                        .OrderBy(m => m.Key, StringComparer.Ordinal)
                        .Select(m => new MediaShape(m.Key, m.Any(r => LooksLikeJson(r.ResponseBody!))))
                        .ToList(),
                    schemaStatuses.Contains(g.Key)))
                .ToList(),
        };
    }

    private static BodyShape? RequestBodyOf(List<CapturedRequest> observed)
    {
        var withBody = observed.Where(r => !string.IsNullOrEmpty(r.RequestBody)).ToList();
        if (withBody.Count == 0)
            return null;

        // One endpoint nearly always has one media type; take the most common if it has more
        var mediaType = withBody
            .GroupBy(r => MediaTypeOf(r.RequestHeaders, r.RequestBody!), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .First()
            .Key;

        var fields = string.Equals(mediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
            ? withBody.SelectMany(r => FormFieldNames(r.RequestBody!)).Distinct(StringComparer.Ordinal).ToList()
            : [];

        return new BodyShape(mediaType, withBody.Count == observed.Count, fields);
    }

    private static string QueryOf(string url)
    {
        var start = url.IndexOf('?', StringComparison.Ordinal);
        if (start < 0)
            return string.Empty;
        var end = url.IndexOf('#', start);
        return end < 0 ? url[(start + 1)..] : url[(start + 1)..end];
    }

    /// <summary>
    /// Names from a query string or form body. A part without a value is skipped, because it can be a
    /// bare token rather than a name.
    /// </summary>
    private static IEnumerable<string> FormFieldNames(string encoded) =>
        encoded.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Where(pair => pair.Length == 2 && pair[0].Length is > 0 and <= 64 && pair[1].Trim('=').Length > 0)
            .Select(pair => Uri.UnescapeDataString(pair[0].Replace('+', ' ')));

    private static string MediaTypeOf(Dictionary<string, string> headers, string body)
    {
        var header = headers.FirstOrDefault(h => string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase)).Value;
        if (MediaTypeHeaderValue.TryParse(header, out var parsed) && parsed.MediaType is not null)
            return parsed.MediaType;
        return LooksLikeJson(body) ? "application/json" : "text/plain";
    }

    private static bool LooksLikeJson(string body)
    {
        var text = body.AsSpan().TrimStart("\uFEFF \t\r\n");
        return text.StartsWith("{") || text.StartsWith("[") || text.StartsWith(")]}'");
    }

    [GeneratedRegex(@"\{[^{}/]*\}")]
    private static partial Regex PathParameterPattern();
}

/// <param name="MediaType">The media type sent.</param>
/// <param name="AlwaysSent">Whether every captured request had a body.</param>
/// <param name="FormFields">Field names of a URL-encoded form.</param>
internal sealed record BodyShape(string MediaType, bool AlwaysSent, IReadOnlyList<string> FormFields);

internal sealed record MediaShape(string MediaType, bool IsJson);

/// <param name="Status">The observed status code.</param>
/// <param name="Media">The media types of the bodies seen with that status.</param>
/// <param name="HasInferredSchema">Whether the endpoint's inferred schema was built from this status.</param>
internal sealed record ResponseShape(int Status, IReadOnlyList<MediaShape> Media, bool HasInferredSchema);
