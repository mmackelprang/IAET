using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Prybar.Schema;

/// <summary>
/// Generates an OpenAPI 3.1 schema fragment in YAML format from a <see cref="JsonTypeMap"/>.
/// </summary>
public static partial class OpenApiSchemaGenerator
{
    /// <summary>
    /// Produces a YAML string representing an OpenAPI schema fragment.
    /// </summary>
    public static string Generate(JsonTypeMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        return Generate(map.Root);
    }

    /// <summary>
    /// Produces a YAML schema fragment for any root type, such as a list.
    /// </summary>
    internal static string Generate(FieldInfo root)
    {
        var sb = new StringBuilder();
        WriteSchema(sb, root, 0);
        return sb.ToString();
    }

    private static void WriteSchema(StringBuilder sb, FieldInfo field, int indent)
    {
        var prefix = new string(' ', indent * 2);
        if (field.HasMixedTypes)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{prefix}{{}}"); // Allows any value
            return;
        }

        var typeName = MapTypeName(field.JsonType);

        // OpenAPI 3.1 has no "nullable" keyword: null is one of the types
        var type = field.IsNullable && field.JsonType != JsonFieldType.Null ? $"[{typeName}, 'null']" : typeName;
        sb.AppendLine(CultureInfo.InvariantCulture, $"{prefix}type: {type}");

        if (field.JsonType == JsonFieldType.Object && field.NestedFields is { Count: > 0 })
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{prefix}properties:");
            foreach (var (name, child) in field.NestedFields)
            {
                // YAML limits a plain "key:" to 1024 characters, but not a key marked with "?"
                var key = YamlKey(name);
                sb.AppendLine(key.Length <= 1000
                    ? $"{prefix}  {key}:"
                    : $"{prefix}  ? {key}{Environment.NewLine}{prefix}  :");
                WriteSchema(sb, child, indent + 2);
            }
        }

        if (field.MapValueType is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{prefix}additionalProperties:");
            WriteSchema(sb, field.MapValueType, indent + 1);
        }

        if (field.JsonType == JsonFieldType.Array && field.ArrayItemType is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{prefix}items:");
            WriteSchema(sb, field.ArrayItemType, indent + 1);
        }
    }

    private static string YamlKey(string name) =>
        PlainKeyPattern().IsMatch(name) ? name : System.Text.Json.JsonSerializer.Serialize(name);

    // Names YAML reads back as the same string without quotes (excludes null, true, yes and similar)
    [GeneratedRegex("^(?!(?:null|true|false|yes|no|on|off|y|n)\\z)[A-Za-z_][A-Za-z0-9_-]*\\z", RegexOptions.IgnoreCase)]
    private static partial Regex PlainKeyPattern();

    private static string MapTypeName(JsonFieldType fieldType)
    {
        return fieldType switch
        {
            JsonFieldType.String => "string",
            JsonFieldType.Number => "number",
            JsonFieldType.Boolean => "boolean",
            JsonFieldType.Null => "'null'",
            JsonFieldType.Object => "object",
            JsonFieldType.Array => "array",
            _ => "string",
        };
    }
}
