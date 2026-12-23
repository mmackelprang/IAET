using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Prybar.Schema;

/// <summary>
/// Identifies the JSON type of a field value.
/// </summary>
#pragma warning disable CA1720 // Enum members mirror JSON type names by design
public enum JsonFieldType
{
    String,
    Number,
    Boolean,
    Null,
    Object,
    Array,
}
#pragma warning restore CA1720

/// <summary>
/// Describes the structural type of a single JSON field, including nested objects and array items.
/// </summary>
public sealed record FieldInfo
{
    public required JsonFieldType JsonType { get; init; }
    public Dictionary<string, FieldInfo>? NestedFields { get; init; }

    /// <summary>
    /// The type of the values an object stores under captured data, such as ids or phone numbers.
    /// <see langword="null"/> when all its keys are names.
    /// </summary>
    public FieldInfo? MapValueType { get; init; }

    public FieldInfo? ArrayItemType { get; init; }
    public bool IsNullable { get; init; }

    /// <summary>
    /// Whether the samples had values of different types. <see cref="JsonType"/> is then only the first one seen,
    /// so a schema must not state it.
    /// </summary>
    public bool HasMixedTypes { get; init; }

    /// <summary>Whether a sample had the value null. A field is also nullable when a sample lacked it.</summary>
    internal bool HasNull { get; init; }

    /// <summary>The keys behind <see cref="MapValueType"/>, to count them. They are captured data and must not be written.</summary>
    internal ImmutableHashSet<string> DataKeys { get; init; } = ImmutableHashSet.Create<string>(StringComparer.Ordinal);
}

/// <summary>
/// Analyzes a JSON string and produces a structural map of field names to their types.
/// </summary>
public sealed partial class JsonTypeMap
{
    /// <summary>
    /// Gets the top-level fields discovered in the JSON body.
    /// </summary>
    public IReadOnlyDictionary<string, FieldInfo> Fields { get; }

    /// <summary>The body as one object type.</summary>
    internal FieldInfo Root { get; }

    private JsonTypeMap(FieldInfo root)
    {
        Root = root;
        Fields = root.NestedFields!;
    }

    /// <summary>
    /// Parses a JSON string and builds a <see cref="JsonTypeMap"/> describing the structure.
    /// </summary>
    /// <param name="json">A JSON object string.</param>
    /// <returns>A <see cref="JsonTypeMap"/> representing the field structure.</returns>
    public static JsonTypeMap Analyze(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new JsonTypeMap(AnalyzeObject(doc.RootElement));
    }

    /// <summary>
    /// Attempts to parse a JSON string. Returns <see langword="null"/> if the body is not valid JSON
    /// (e.g. HTML, protobuf, JSONP, or BOM-prefixed content).
    /// </summary>
    public static JsonTypeMap? TryAnalyze(string json)
    {
        using var doc = TryParse(json);
        return doc?.RootElement.ValueKind == JsonValueKind.Object
            ? new JsonTypeMap(AnalyzeObject(doc.RootElement))
            : null;
    }

    /// <summary>
    /// Parses a body, tolerating a BOM and an XSS protection prefix. Returns <see langword="null"/>
    /// when the body is not valid JSON.
    /// </summary>
    internal static JsonDocument? TryParse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        // Strip BOM
        if (json[0] == '\uFEFF')
            json = json[1..];

        // Strip XSS protection prefixes like )]}'  (followed by literal \n or actual newline)
        if (json.StartsWith(")]}'", StringComparison.Ordinal))
        {
            // Try literal \n first (Google APIs send this)
            var literalIdx = json.IndexOf("\\n", StringComparison.Ordinal);
            if (literalIdx >= 0)
            {
                json = json[(literalIdx + 2)..];
            }
            else
            {
                // Try actual newline
                var newlineIdx = json.IndexOf('\n', StringComparison.Ordinal);
                if (newlineIdx >= 0)
                    json = json[(newlineIdx + 1)..];
            }
        }

        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Wraps an object type.</summary>
    internal static JsonTypeMap FromObject(FieldInfo root) => new(root);

    private static FieldInfo AnalyzeObject(JsonElement element)
    {
        var fields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
        FieldInfo? mapValue = null;
        var dataKeys = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);

        foreach (var property in element.EnumerateObject())
        {
            var value = AnalyzeElement(property.Value);
            if (DataKeyPattern().IsMatch(property.Name))
            {
                mapValue = MergeOptional(mapValue, value);
                dataKeys.Add(property.Name);
            }
            else
            {
                fields[property.Name] = value;
            }
        }

        return new FieldInfo
        {
            JsonType = JsonFieldType.Object,
            NestedFields = fields,
            MapValueType = mapValue,
            DataKeys = dataKeys.ToImmutable(),
        };
    }

    /// <summary>
    /// Turns keys that look like generated ids into data. One such key can be a name, so this needs a second one in
    /// the same object. It runs on merged samples, because each sample can have a single id.
    /// </summary>
    internal static FieldInfo FoldGeneratedIds(FieldInfo field)
    {
        if (field.NestedFields is not null)
        {
            var ids = field.NestedFields.Keys.Where(k => GeneratedIdPattern().IsMatch(k)).ToList();
            if (ids.Count(k => AlternatingPartPattern().IsMatch(k)) > 1)
            {
                field = field with
                {
                    NestedFields = field.NestedFields.Where(f => !ids.Contains(f.Key, StringComparer.Ordinal))
                        .ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal),
                    // An id that a sample lacks says nothing about null
                    MapValueType = ids.Select(k => field.NestedFields[k]).Select(v => v with { IsNullable = v.HasNull })
                        .Aggregate(field.MapValueType, MergeOptional),
                    DataKeys = field.DataKeys.Union(ids),
                };
            }

            field = field with
            {
                NestedFields = field.NestedFields!.ToDictionary(f => f.Key, f => FoldGeneratedIds(f.Value), StringComparer.Ordinal),
            };
        }

        return field with
        {
            MapValueType = field.MapValueType is null ? null : FoldGeneratedIds(field.MapValueType),
            ArrayItemType = field.ArrayItemType is null ? null : FoldGeneratedIds(field.ArrayItemType),
        };
    }

    // Keys that are captured data and not a field name, so they must not reach a schema. In this order: digits with
    // punctuation only; an email address with a complete domain, also with text around it (OData annotations such as
    // "manager@odata.bind" are names); hex or a GUID; a long number; a phone number written in groups, but not a date;
    // a URL with a query or an id in its path (others, such as claim types, are names).
    [GeneratedRegex("""
        ^[+(]?[0-9][0-9\s().:/+-]*\z
        | [^@\s](?:@|%40)(?!(?:org\.)?odata\.|microsoft\.(?:graph|dynamics)\.)
          (?:[\p{L}\p{N}_-]+\.)+(?:\p{L}{2,}|xn--[\p{L}\p{N}-]+)(?![\p{L}\p{N}_-]|\.[\p{L}\p{N}])
        | ^(?=[a-f-]*[0-9])[0-9a-f-]{8,}\z
        | [0-9]{6}
        | (?!(?:19|20)[0-9]{2}-[01][0-9]-[0-3][0-9](?![0-9-]))[0-9](?:[\s()-]{0,2}[0-9]){7,}
        | [0-9]{3}\.[0-9]{3}\.[0-9]{4}
        | ://.*[?&=]
        | ://.*/(?=[0-9-]*[a-f])(?=[a-f-]*[0-9])[0-9a-f-]{8,}(?:/|\z)
        | ://.*/(?=[^/]{16})(?:[a-z_-]+[0-9]+){3}[a-z0-9_-]*(?:/|\z)
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex DataKeyPattern();

    // 16 or more characters with three separate numbers. Names such as "h264_1080p_60fps" have that too.
    [GeneratedRegex("""^(?=.{16})(?:[A-Za-z_-]+[0-9]+){3}[A-Za-z0-9_-]*\z""")]
    private static partial Regex GeneratedIdPattern();

    // Letters and digits that alternate within one part, as they do in random ids but not in "h264" or "1080p"
    [GeneratedRegex("""[A-Za-z][0-9]+[A-Za-z]+[0-9]""")]
    private static partial Regex AlternatingPartPattern();

    internal static FieldInfo AnalyzeElement(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => new FieldInfo { JsonType = JsonFieldType.String },
            JsonValueKind.Number => new FieldInfo { JsonType = JsonFieldType.Number },
            JsonValueKind.True or JsonValueKind.False => new FieldInfo { JsonType = JsonFieldType.Boolean },
            JsonValueKind.Null => new FieldInfo { JsonType = JsonFieldType.Null, IsNullable = true, HasNull = true },
            JsonValueKind.Object => AnalyzeObject(element),
            JsonValueKind.Array => AnalyzeArrayElement(element),
            _ => new FieldInfo { JsonType = JsonFieldType.String },
        };
    }

    private static FieldInfo AnalyzeArrayElement(JsonElement element)
    {
        FieldInfo? itemType = null;

        foreach (var item in element.EnumerateArray())
        {
            var current = AnalyzeElement(item);
            itemType = itemType is null ? current : MergeFieldInfo(itemType, current);
        }

        return new FieldInfo
        {
            JsonType = JsonFieldType.Array,
            ArrayItemType = itemType,
        };
    }

    /// <summary>
    /// Merges two <see cref="FieldInfo"/> instances, combining nested fields and handling type conflicts.
    /// Fields that only one side has are optional, so they become nullable.
    /// </summary>
    internal static FieldInfo MergeFieldInfo(FieldInfo a, FieldInfo b)
    {
        // If either is null-type, adopt the other's type but mark nullable
        if (a.JsonType == JsonFieldType.Null)
        {
            return b with { IsNullable = true, HasNull = true };
        }

        if (b.JsonType == JsonFieldType.Null)
        {
            return a with { IsNullable = true, HasNull = true };
        }

        a = a with { IsNullable = a.IsNullable || b.IsNullable, HasNull = a.HasNull || b.HasNull };

        // No single type describes both, so what is known about either one is left out
        if (a.HasMixedTypes || b.HasMixedTypes || a.JsonType != b.JsonType)
        {
            return new FieldInfo { JsonType = a.JsonType, IsNullable = a.IsNullable, HasNull = a.HasNull, HasMixedTypes = true };
        }

        // Same type — merge nested structures
        if (a.JsonType == JsonFieldType.Object && a.NestedFields is not null && b.NestedFields is not null)
        {
            var merged = a.NestedFields.ToDictionary(
                f => f.Key,
                f => b.NestedFields.ContainsKey(f.Key) ? f.Value : f.Value with { IsNullable = true },
                StringComparer.Ordinal);
            foreach (var (key, value) in b.NestedFields)
            {
                if (merged.TryGetValue(key, out var existing))
                {
                    merged[key] = MergeFieldInfo(existing, value);
                }
                else
                {
                    merged[key] = value with { IsNullable = true };
                }
            }

            return a with
            {
                NestedFields = merged,
                MapValueType = MergeOptional(a.MapValueType, b.MapValueType),
                DataKeys = a.DataKeys.Union(b.DataKeys),
            };
        }

        if (a.JsonType == JsonFieldType.Array)
            return a with { ArrayItemType = MergeOptional(a.ArrayItemType, b.ArrayItemType) };

        return a;
    }

    /// <summary>Merges types that a sample can lack, such as the item type of an empty array.</summary>
    internal static FieldInfo? MergeOptional(FieldInfo? a, FieldInfo? b)
    {
        if (a is null)
            return b;
        return b is null ? a : MergeFieldInfo(a, b);
    }
}
