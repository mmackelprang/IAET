using System.Text.Json;

namespace Prybar.JsAnalysis;

/// <summary>What root-level JSON arrays sampled from one endpoint are.</summary>
public enum ArrayReading
{
    /// <summary>Repeated items of one type.</summary>
    List,

    /// <summary>Fields identified by position (protojson).</summary>
    Positional,

    /// <summary>The samples fit both readings.</summary>
    Ambiguous,
}

public static class ProtojsonAnalyzer
{
    /// <summary>
    /// Checks if a JSON string is likely protojson format: a root-level JSON array whose
    /// elements are fields identified by position, not a plain list of same-typed items.
    /// </summary>
    public static bool IsProtojson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;

        var trimmed = json.TrimStart();
        if (!trimmed.StartsWith('['))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            return Classify([doc.RootElement]) == ArrayReading.Positional;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Decides whether root arrays sampled from one endpoint are positional (protojson) or an
    /// ordinary list. Objects of any shape are a list. Mixed kinds, unset (null) fields and deeper
    /// array nesting are positional. Same-kind scalars and rows of scalars can be either, unless
    /// their lengths vary as only those of a list do (<see cref="LooksLikeList"/>).
    /// </summary>
    public static ArrayReading Classify(IReadOnlyList<JsonElement> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);

        var arrays = samples.Where(s => s.ValueKind == JsonValueKind.Array).ToList();
        var elements = arrays.SelectMany(a => a.EnumerateArray()).ToList();
        if (elements.Count == 0)
            return ArrayReading.List; // Only empty arrays: nothing suggests positions

        var kinds = Kinds(elements);
        if (kinds.Count != 1)
            return ArrayReading.Positional; // Mixed kinds, or nothing but nulls

        if (kinds.Contains("object"))
            return ArrayReading.List;

        if (elements.Any(e => e.ValueKind == JsonValueKind.Null))
            return ArrayReading.Positional; // A list has no gaps

        if (!kinds.Contains("array"))
            return LooksLikeList(arrays) ? ArrayReading.List : ArrayReading.Ambiguous;

        // Arrays of arrays are only a list when they look like a table: several rows with the same kinds of scalars
        var cells = elements.SelectMany(e => e.EnumerateArray()).ToList();
        if (arrays.TrueForAll(a => a.GetArrayLength() < 2)
            || cells.Any(c => c.ValueKind is JsonValueKind.Null or JsonValueKind.Array or JsonValueKind.Object))
        {
            return ArrayReading.Positional;
        }

        if (Kinds(cells).Count > 1)
            return !LengthsVary(elements) && ColumnsAgree(elements) ? ArrayReading.Ambiguous : ArrayReading.Positional;

        return LooksLikeList(arrays) && LooksLikeList(elements) ? ArrayReading.List : ArrayReading.Ambiguous;
    }

    /// <summary>
    /// Whether arrays of one kind of value can only be lists. Different lengths alone do not show that: protojson leaves
    /// out unset fields at the end. So one array has to be longer than a message with every field set and of one
    /// kind plausibly is, and the values must not differ by position.
    /// </summary>
    private static bool LooksLikeList(List<JsonElement> arrays) =>
        LengthsVary(arrays) && arrays.Max(a => a.GetArrayLength()) > LongestLikelyMessage && !PositionsDiffer(arrays);

    private const int LongestLikelyMessage = 8;

    /// <summary>
    /// Whether each position keeps its own form of value, such as a phone number first and a word second. Only
    /// positions that several samples have can show it.
    /// </summary>
    private static bool PositionsDiffer(List<JsonElement> arrays)
    {
        var forms = Enumerable.Range(0, arrays.Max(a => a.GetArrayLength()))
            .Select(i => arrays.Where(a => i < a.GetArrayLength()).Select(a => FormOf(a[i])).ToList())
            .Where(f => f.Count > 1)
            .Select(f => f.Distinct().ToList())
            .ToList();
        return forms.TrueForAll(f => f.Count == 1) && forms.Select(f => f[0]).Distinct().Skip(1).Any();
    }

    private static string FormOf(JsonElement value)
    {
        var text = value.ToString();
        return value.ValueKind switch
        {
            JsonValueKind.Number => text.Length >= 9 ? "long number" : "number",
            not JsonValueKind.String => "other",
            _ when text.Contains("://", StringComparison.Ordinal) => "url",
            _ when text.Contains('@', StringComparison.Ordinal) => "address",
            _ when !text.Any(char.IsLetter) => "digits",
            _ => text.Any(char.IsDigit) ? "id" : "text",
        };
    }

    private static bool LengthsVary(List<JsonElement> arrays) =>
        arrays.Select(a => a.GetArrayLength()).Distinct().Skip(1).Any();

    private static bool ColumnsAgree(List<JsonElement> rows) =>
        Enumerable.Range(0, rows[0].GetArrayLength()).All(i => Kinds(rows.Select(r => r[i])).Count == 1);

    private static HashSet<string> Kinds(IEnumerable<JsonElement> elements) =>
        elements
            .Where(e => e.ValueKind != JsonValueKind.Null)
            .Select(e => e.ValueKind switch
            {
                JsonValueKind.Object => "object",
                JsonValueKind.Array => "array",
                JsonValueKind.String => "string",
                JsonValueKind.Number => "number",
                _ => "boolean",
            })
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Analyzes a single protojson response body and returns positional field info.
    /// </summary>
    public static ProtojsonSchema Analyze(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.ValueKind != JsonValueKind.Array)
            return new ProtojsonSchema { Fields = [] };

        var fields = new List<ProtojsonField>();
        var index = 0;

        foreach (var element in root.EnumerateArray())
        {
            fields.Add(AnalyzeElement(index, element));
            index++;
        }

        return new ProtojsonSchema { Fields = fields };
    }

    /// <summary>
    /// Merges multiple protojson schemas from different samples of the same endpoint.
    /// Positions present in any sample are included; types are unioned.
    /// </summary>
    public static ProtojsonSchema Merge(IReadOnlyList<ProtojsonSchema> schemas)
    {
        ArgumentNullException.ThrowIfNull(schemas);

        if (schemas.Count == 0)
            return new ProtojsonSchema { Fields = [] };

        var maxFields = schemas.Max(s => s.Fields.Count);
        var merged = new List<ProtojsonField>();

        for (var i = 0; i < maxFields; i++)
        {
            var types = new HashSet<string>(StringComparer.Ordinal);
            var nullable = false;
            var hasNestedArray = false;
            var hasNestedObject = false;
            var nestedSchemas = new List<ProtojsonSchema>();

            foreach (var schema in schemas)
            {
                if (i >= schema.Fields.Count)
                {
                    nullable = true;
                    continue;
                }

                var field = schema.Fields[i];
                types.Add(field.InferredType);
                nullable = nullable || field.IsNullable;
                hasNestedArray = hasNestedArray || field.NestedArray is not null;
                hasNestedObject = hasNestedObject || field.NestedObject;

                if (field.NestedArray is not null)
                    nestedSchemas.Add(field.NestedArray);
            }

            // Remove "null" from types if we have other types
            if (types.Count > 1)
            {
                types.Remove("null");
                nullable = true;
            }

            merged.Add(new ProtojsonField
            {
                Position = i,
                InferredType = types.Count == 1 ? types.First() : string.Join("|", types.OrderBy(t => t, StringComparer.Ordinal)),
                IsNullable = nullable,
                NestedArray = hasNestedArray && nestedSchemas.Count > 0 ? Merge(nestedSchemas) : null,
                SampleValues = [], // Could collect sample values for better inference
            });
        }

        return new ProtojsonSchema { Fields = merged };
    }

    /// <summary>
    /// Generates a human-readable description of a protojson schema.
    /// </summary>
    public static string Describe(ProtojsonSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Protojson Positional Schema:");
        sb.AppendLine();

        foreach (var field in schema.Fields)
        {
            var nullableTag = field.IsNullable ? " (nullable)" : "";
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture,
                $"  [{field.Position}] {field.InferredType}{nullableTag}");

            if (field.NestedArray is not null)
            {
                sb.AppendLine("       \u2514\u2500 nested array:");
                foreach (var nested in field.NestedArray.Fields)
                {
                    var nTag = nested.IsNullable ? " (nullable)" : "";
                    sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture,
                        $"          [{nested.Position}] {nested.InferredType}{nTag}");
                }
            }
        }

        return sb.ToString();
    }

    private static ProtojsonField AnalyzeElement(int position, JsonElement element)
    {
        var type = element.ValueKind switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => element.TryGetInt64(out _) ? "integer" : "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Null or JsonValueKind.Undefined => "null",
            JsonValueKind.Array => "array",
            JsonValueKind.Object => "object",
            _ => "unknown",
        };

        ProtojsonSchema? nestedArray = null;
        if (element.ValueKind == JsonValueKind.Array)
        {
            var nestedFields = new List<ProtojsonField>();
            var i = 0;
            foreach (var child in element.EnumerateArray())
            {
                nestedFields.Add(AnalyzeElement(i, child));
                i++;
            }
            nestedArray = new ProtojsonSchema { Fields = nestedFields };
        }

        return new ProtojsonField
        {
            Position = position,
            InferredType = type,
            IsNullable = type == "null",
            NestedArray = nestedArray,
            NestedObject = element.ValueKind == JsonValueKind.Object,
        };
    }
}

public sealed record ProtojsonSchema
{
    public required IReadOnlyList<ProtojsonField> Fields { get; init; }
}

public sealed record ProtojsonField
{
    public required int Position { get; init; }
    public required string InferredType { get; init; }
    public bool IsNullable { get; init; }
    public ProtojsonSchema? NestedArray { get; init; }
    public bool NestedObject { get; init; }
    public IReadOnlyList<string> SampleValues { get; init; } = [];
}
