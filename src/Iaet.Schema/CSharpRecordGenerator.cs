using System.Globalization;
using System.Text;

namespace Iaet.Schema;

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

        var output = new RecordOutput();
        WriteRecord(output, map.Fields, output.ReserveTypeName(typeName));
        return output.ToString();
    }

    /// <summary>
    /// Produces C# source for a list body: a comment naming the list type, then the item record if there is one.
    /// </summary>
    internal static string GenerateList(FieldInfo list, string typeName)
    {
        var output = new RecordOutput();
        var listType = MapCSharpType(list, typeName, output);
        return $"// The body is a JSON array. Deserialize it as {listType}.{Environment.NewLine}{output}";
    }

    private static void WriteRecord(RecordOutput output, IReadOnlyDictionary<string, FieldInfo> fields, string typeName)
    {
        // Reserve the slot first so that a record is listed before the records it refers to
        var slot = output.Records.Count;
        output.Records.Add(string.Empty);

        var usedNames = new HashSet<string>(StringComparer.Ordinal) { typeName };
        var parameters = new List<string>();
        foreach (var (name, field) in fields)
        {
            var type = MapCSharpType(field, name, output);
            parameters.Add($"{type} {Reserve(usedNames, ToPropertyName(name))}");
        }

        output.Records[slot] =
            $"public sealed record {typeName}({string.Join(", ", parameters)});{Environment.NewLine}";
    }

    private static string MapCSharpType(FieldInfo field, string fieldName, RecordOutput output)
    {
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
            case JsonFieldType.Object when field.NestedFields is not null:
                var typeName = output.ReserveTypeName(ToPascalCase(fieldName) + "Type");
                WriteRecord(output, field.NestedFields, typeName);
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

        if (item.JsonType != JsonFieldType.Object || item.NestedFields is null)
            return MapCSharpType(item, fieldName, output);

        var typeName = output.ReserveTypeName(ToPascalCase(fieldName) + "Item");
        WriteRecord(output, item.NestedFields, typeName);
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
