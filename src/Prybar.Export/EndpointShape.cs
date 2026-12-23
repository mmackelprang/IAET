using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Prybar.Catalog;
using Prybar.Core.Models;

namespace Prybar.Export;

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

    /// <summary>What the shape leaves out.</summary>
    public required IReadOnlyList<string> Warnings { get; init; }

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

        var query = observed.SelectMany(r => ParametersOf(QueryOf(r.Url))).ToList();
        var form = observed.Where(r => !string.IsNullOrEmpty(r.RequestBody) && IsForm(MediaTypeOf(r.RequestHeaders, r.RequestBody!)))
            .SelectMany(r => FormFieldsOf(r.RequestBody!)).ToList();
        var schemaStatuses = SchemaSources(observed).Select(r => r.ResponseStatus).ToHashSet();

        return new EndpointShape
        {
            Path = path,
            PathParameters = names,
            QueryParameters = Listed(query).Order(StringComparer.Ordinal).ToList(),
            Warnings = [.. LeftOut(query, "query parameter"), .. LeftOut(form, "form field")],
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
                        .Select(m => new MediaShape(m.Key, m.Any(r => IsJson(m.Key, r.ResponseBody!)), []))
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

        var media = withBody
            .GroupBy(r => MediaTypeOf(r.RequestHeaders, r.RequestBody!), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Select(g => new MediaShape(
                g.Key,
                g.Any(r => IsJson(g.Key, r.RequestBody!)),
                IsForm(g.Key) ? Listed(g.SelectMany(r => FormFieldsOf(r.RequestBody!))).ToList() : []))
            .ToList();

        return new BodyShape(media, withBody.Count == observed.Count);
    }

    private static bool IsForm(string mediaType) =>
        string.Equals(mediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Fields of a form body. A body that has anything else than <c>name=value</c> pairs, or names with characters
    /// that a form encodes, is not a form, whatever its header says. Its parts can be captured values, so it has none.
    /// </summary>
    private static IEnumerable<Parameter> FormFieldsOf(string body)
    {
        var parts = body.Split('&', StringSplitOptions.RemoveEmptyEntries);
        return !LooksLikeJson(body) && Array.TrueForAll(parts, p => EncodedPairPattern().IsMatch(p)) ? ParametersOf(body) : [];
    }

    private static IEnumerable<string> Listed(IEnumerable<Parameter> parameters) =>
        parameters.Where(p => p.IsListed).Select(p => p.Name).Distinct(StringComparer.Ordinal);

    /// <summary>Says how many names are not listed. The names themselves can be captured values.</summary>
    private static List<string> LeftOut(List<Parameter> parameters, string kind)
    {
        var count = parameters.Select(p => p.Name).Except(Listed(parameters), StringComparer.Ordinal).Count();
        return count == 0
            ? []
            : [$"{count} {kind} {(count == 1 ? "name" : "names")} left out: without a value, or not like a name, so possibly captured data."];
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
    /// Parameters of a query string or form body. One without a value is not listed, because it can be a
    /// bare token rather than a name. Neither is one whose name has characters that names do not have.
    /// </summary>
    private static IEnumerable<Parameter> ParametersOf(string encoded) =>
        encoded.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Select(pair => (Name: Uri.UnescapeDataString(pair[0].Replace('+', ' ')), HasValue: pair.Length == 2 && pair[1].Trim('=').Length > 0))
            .Where(p => p.Name.Length > 0)
            .Select(p => new Parameter(p.Name, p.HasValue && FieldNamePattern().IsMatch(p.Name)));

    private readonly record struct Parameter(string Name, bool IsListed);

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

    private static bool IsJson(string mediaType, string body)
    {
        if (LooksLikeJson(body))
            return true;

        // Bare values such as true or 42 are only JSON when the header says so
        if (!mediaType.EndsWith("/json", StringComparison.OrdinalIgnoreCase) && !mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(body);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // A letter first, then no spaces, quotes, colons, braces or "@", and no long number: those are values
    [GeneratedRegex(@"^(?!.*[0-9]{6})[\p{L}_$][\p{L}\p{N}_$.\-\[\]]{0,63}\z")]
    private static partial Regex FieldNamePattern();

    [GeneratedRegex(@"^[^\s""'<>{}=]*=")]
    private static partial Regex EncodedPairPattern();

    /// <summary>A secret in a path is a parameter too.</summary>
    [GeneratedRegex(@"\{[^{}/]*\}|(?<=/)" + TrafficRedactor.UrlMark + "(?=/|$)")]
    private static partial Regex PathParameterPattern();
}

/// <param name="Media">The media types sent, the most common one first.</param>
/// <param name="AlwaysSent">Whether every captured request had a body.</param>
internal sealed record BodyShape(IReadOnlyList<MediaShape> Media, bool AlwaysSent);

/// <param name="MediaType">The media type.</param>
/// <param name="IsJson">Whether some bodies of this type were JSON.</param>
/// <param name="FormFields">Field names of a URL-encoded form.</param>
internal sealed record MediaShape(string MediaType, bool IsJson, IReadOnlyList<string> FormFields);

/// <param name="Status">The observed status code.</param>
/// <param name="Media">The media types of the bodies seen with that status.</param>
/// <param name="HasInferredSchema">Whether the endpoint's inferred schema was built from this status.</param>
internal sealed record ResponseShape(int Status, IReadOnlyList<MediaShape> Media, bool HasInferredSchema);
