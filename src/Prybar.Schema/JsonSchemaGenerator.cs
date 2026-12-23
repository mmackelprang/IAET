using System.Text.Json;

namespace Prybar.Schema;

/// <summary>
/// Generates a JSON Schema (draft-07) string from a <see cref="JsonTypeMap"/>.
/// </summary>
public static class JsonSchemaGenerator
{
    /// <summary>
    /// Produces a JSON Schema draft-07 string from the given type map.
    /// </summary>
    public static string Generate(JsonTypeMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        return Generate(map.Root);
    }

    /// <summary>
    /// Produces a JSON Schema draft-07 string for any root type, such as a list.
    /// </summary>
    internal static string Generate(FieldInfo root)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("$schema", "http://json-schema.org/draft-07/schema#");
            WriteFieldSchema(writer, root);
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteProperties(Utf8JsonWriter writer, IReadOnlyDictionary<string, FieldInfo> fields)
    {
        writer.WriteStartObject("properties");

        foreach (var (name, field) in fields)
        {
            writer.WriteStartObject(name);
            WriteFieldSchema(writer, field);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteFieldSchema(Utf8JsonWriter writer, FieldInfo field)
    {
        if (field.HasMixedTypes)
            return; // A schema without keywords allows any value

        var typeName = MapTypeName(field.JsonType);

        if (field.IsNullable && field.JsonType != JsonFieldType.Null)
        {
            writer.WriteStartArray("type");
            writer.WriteStringValue(typeName);
            writer.WriteStringValue("null");
            writer.WriteEndArray();
        }
        else
        {
            writer.WriteString("type", typeName);
        }

        if (field.JsonType == JsonFieldType.Object && field.NestedFields is not null)
        {
            WriteProperties(writer, field.NestedFields);
        }

        if (field.MapValueType is not null)
        {
            writer.WriteStartObject("additionalProperties");
            WriteFieldSchema(writer, field.MapValueType);
            writer.WriteEndObject();
        }

        if (field.JsonType == JsonFieldType.Array && field.ArrayItemType is not null)
        {
            writer.WriteStartObject("items");
            WriteFieldSchema(writer, field.ArrayItemType);
            writer.WriteEndObject();
        }
    }

    private static string MapTypeName(JsonFieldType fieldType)
    {
        return fieldType switch
        {
            JsonFieldType.String => "string",
            JsonFieldType.Number => "number",
            JsonFieldType.Boolean => "boolean",
            JsonFieldType.Null => "null",
            JsonFieldType.Object => "object",
            JsonFieldType.Array => "array",
            _ => "string",
        };
    }
}
