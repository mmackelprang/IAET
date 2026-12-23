using System.Globalization;
using System.Text;

namespace Prybar.Schema;

/// <summary>
/// Generates a C# record definition from a <see cref="JsonTypeMap"/>.
/// </summary>
public static class CSharpRecordGenerator
{
    /// <summary>
    /// Produces a C# record source string from the given type map.
    /// </summary>
    public static string Generate(JsonTypeMap map, string typeName)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(typeName);

        if (IsMap(map.Root))
            return GenerateBody(map.Root, typeName);

        var output = new RecordOutput();
        WriteRecord(output, map.Root, output.ReserveTypeName(typeName));
        return output.ToString();
    }

    /// <summary>
    /// Produces C# source for a body without a record of its own, such as a list, a map or a single value:
    /// a comment naming its type, then the records that type uses.
    /// </summary>
    /// <param name="body">The type of the body.</param>
    /// <param name="typeName">The name for a record that the type needs.</param>
    /// <param name="fitsPositions">Whether the samples can also be fields identified by position.</param>
    internal static string GenerateBody(FieldInfo body, string typeName, bool fitsPositions = false)
    {
        var output = new RecordOutput();
        var type = MapCSharpType(body, typeName, output);
        var note = fitsPositions
            ? $"// The samples fit {type}, but also fields identified by position."
            : $"// Deserialize the body as {type}.";
        return $"{note}{Environment.NewLine}{output}";
    }

    /// <summary>Whether all keys of an object are data, so that it is a dictionary and not a record.</summary>
    private static bool IsMap(FieldInfo field) => field.MapValueType is not null && field.NestedFields is not { Count: > 0 };

    private static void WriteRecord(RecordOutput output, FieldInfo record, string typeName)
    {
        // Reserve the slot first so that a record is listed before the records it refers to
        var slot = output.Records.Count;
        output.Records.Add(string.Empty);

        var usedNames = new HashSet<string>(StringComparer.Ordinal) { typeName };
        var parameters = new List<string>();
        foreach (var (name, field) in record.NestedFields!)
        {
            var type = MapCSharpType(field, name, output);
            parameters.Add($"{type} {Reserve(usedNames, ToPropertyName(name))}");
        }

        var note = record.MapValueType is null
            ? string.Empty
            : $"// Also has keys that look like captured data. Their values are {MapCSharpType(record.MapValueType, typeName + "Value", output)}.{Environment.NewLine}";
        output.Records[slot] =
            $"{note}public sealed record {typeName}({string.Join(", ", parameters)});{Environment.NewLine}";
    }

    private static string MapCSharpType(FieldInfo field, string fieldName, RecordOutput output)
    {
        if (field.HasMixedTypes)
            return "object?";

        var nullable = field.IsNullable ? "?" : "";

        switch (field.JsonType)
        {
            case JsonFieldType.String:
                return $"string{nullable}";
            case JsonFieldType.Number:
                return $"double{nullable}";
            case JsonFieldType.Boolean:
                return $"bool{nullable}";
            case JsonFieldType.Null:
                return "object?";
            case JsonFieldType.Object when IsMap(field):
                return $"IReadOnlyDictionary<string, {MapItemType(field.MapValueType, fieldName, output)}>{nullable}";
            case JsonFieldType.Object when field.NestedFields is not null:
                var typeName = output.ReserveTypeName(ToPascalCase(fieldName) + "Type");
                WriteRecord(output, field, typeName);
                return $"{typeName}{nullable}";
            case JsonFieldType.Array:
                return $"IReadOnlyList<{MapItemType(field.ArrayItemType, fieldName, output)}>{nullable}";
            default:
                return $"object{nullable}";
        }
    }

    private static string MapItemType(FieldInfo? item, string fieldName, RecordOutput output)
    {
        if (item is null)
            return "object";

        if (item.JsonType != JsonFieldType.Object || item.NestedFields is null || IsMap(item))
            return MapCSharpType(item, fieldName, output);

        var typeName = output.ReserveTypeName(ToPascalCase(fieldName) + "Item");
        WriteRecord(output, item, typeName);
        return item.IsNullable ? $"{typeName}?" : typeName;
    }

    /// <summary>JSON keys can be longer than the names the C# compiler allows.</summary>
    private const int MaxNameLength = 120;

    private static string Reserve(HashSet<string> used, string name)
    {
        if (name.Length > MaxNameLength)
            name = name[..MaxNameLength];

        var candidate = name;
        for (var suffix = 2; !used.Add(candidate); suffix++)
            candidate = string.Create(CultureInfo.InvariantCulture, $"{name}{suffix}");
        return candidate;
    }

    /// <summary>Names every record already has, which a property must not redefine.</summary>
    private static readonly HashSet<string> RecordMembers = new(StringComparer.Ordinal)
    {
        "Clone", "Deconstruct", "EqualityContract", "Equals", "Finalize", "GetHashCode",
        "GetType", "MemberwiseClone", "PrintMembers", "ReferenceEquals", "ToString",
    };

    private static string ToPropertyName(string name)
    {
        var pascal = ToPascalCase(name);
        return RecordMembers.Contains(pascal) ? pascal + "Value" : pascal;
    }

    /// <summary>
    /// Converts a JSON field name to a PascalCase C# identifier.
    /// Handles snake_case, camelCase and characters C# does not allow.
    /// </summary>
    internal static string ToPascalCase(string name)
    {
        var sb = new StringBuilder();
        var capitalizeNext = true;

        foreach (var ch in name)
        {
            if (!char.IsLetterOrDigit(ch))
            {
                capitalizeNext = true;
                continue;
            }

            sb.Append(capitalizeNext ? char.ToUpperInvariant(ch) : ch);
            capitalizeNext = false;
        }

        if (sb.Length == 0)
            return "Field";

        return char.IsDigit(sb[0]) ? $"_{sb}" : sb.ToString();
    }

    private sealed class RecordOutput
    {
        private readonly HashSet<string> _typeNames = new(StringComparer.Ordinal);

        public List<string> Records { get; } = [];

        public string ReserveTypeName(string name) => Reserve(_typeNames, name);

        public override string ToString() => string.Join(Environment.NewLine, Records);
    }
}
