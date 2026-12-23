using System.Text.Json;
using System.Text.RegularExpressions;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.JsAnalysis;

namespace Prybar.Schema;

/// <summary>
/// Orchestrates schema inference by analyzing JSON bodies, merging types, and generating output formats.
/// Lists infer as arrays of their item type; positional arrays fall back to protojson analysis; bodies
/// that are a single value infer as its type.
/// </summary>
public sealed partial class JsonSchemaInferrer : ISchemaInferrer
{
    /// <inheritdoc />
    public Task<SchemaResult> InferAsync(IReadOnlyList<string> jsonBodies, CancellationToken ct = default)
        => InferAsync(jsonBodies, endpointPath: null, protoMappings: null, ct);

    /// <inheritdoc />
    public Task<SchemaResult> InferAsync(IReadOnlyList<string> jsonBodies, string? endpointPath, CancellationToken ct = default)
        => InferAsync(jsonBodies, endpointPath, protoMappings: null, ct);

    /// <inheritdoc />
    public Task<SchemaResult> InferAsync(
        IReadOnlyList<string> jsonBodies,
        string? endpointPath,
        IReadOnlyList<ProtoFieldMappingInfo>? protoMappings,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(jsonBodies);

        if (jsonBodies.Count == 0)
        {
            return Task.FromResult(new SchemaResult("{}", "", "", []));
        }

        // Try standard JSON object inference first
        var maps = jsonBodies
            .Select(JsonTypeMap.TryAnalyze)
            .Where(m => m is not null)
            .Cast<JsonTypeMap>()
            .ToList();

        if (maps.Count > 0)
        {
            var merged = TypeMerger.Merge(maps);
            var jsonSchema = JsonSchemaGenerator.Generate(merged.MergedMap);
            var csharp = CSharpRecordGenerator.Generate(merged.MergedMap, "InferredResponse");
            var openApi = OpenApiSchemaGenerator.Generate(merged.MergedMap);
            IReadOnlyList<string> objectWarnings = KindsOf(jsonBodies).Any(k => k != JsonFieldType.Object)
                ? [.. merged.Warnings, "Some bodies are JSON arrays or single values. This schema covers only the object bodies."]
                : merged.Warnings;
            return Task.FromResult(new SchemaResult(jsonSchema, csharp, openApi, objectWarnings));
        }

        if (TryInferList(jsonBodies) is { } list)
            return Task.FromResult(list);

        // Fallback: try protojson (positional JSON arrays)
        var protojsonBodies = jsonBodies.Select(ArrayTextOf).OfType<string>().ToList();
        var protojsonSchemas = protojsonBodies
            .Select(ProtojsonAnalyzer.Analyze)
            .ToList();

        if (protojsonSchemas.Count > 0)
        {
            var mergedProto = ProtojsonAnalyzer.Merge(protojsonSchemas);

            // Run value-type inference for semantic field names
            var inferredFields = ValueTypeInferrer.InferFromSamples(protojsonBodies);

            // Run recursive analyzer for deeper field resolution with endpoint context
            var resolvedFields = RecursiveProtojsonAnalyzer.AnalyzeMultiple(protojsonBodies, endpointPath);

            var warnings = new List<string>
            {
                "Response uses protojson format (positional JSON arrays). Field names are unknown — positions inferred from structure.",
            };
            if (KindsOf(jsonBodies).Any(k => k != JsonFieldType.Array))
                warnings.Add("Some bodies are single JSON values. This schema covers only the array bodies.");

            // Comments quote captured values. Bodies behind an XSS protection prefix never had theirs quoted.
            var quoteSamples = protojsonBodies.TrueForAll(jsonBodies.Contains);
            var observedTypes = ObservedTypes(protojsonSchemas);
            var limits = PositionLimits(protojsonSchemas);

            // Generate a positional JSON Schema
            var jsonSchema = GenerateProtojsonSchema(observedTypes, limits);
            // Generate a C# record with positional comments, inferred names, and nested types
            // Proto mappings (source-code evidence) take highest priority when available
            var csharp = GenerateProtojsonCSharp(mergedProto, quoteSamples, inferredFields, resolvedFields, protoMappings);
            // Generate valid OpenAPI YAML for protojson
            var openApi = GenerateProtojsonOpenApi(observedTypes, limits);

            return Task.FromResult(new SchemaResult(jsonSchema, csharp, openApi, warnings));
        }

        if (InferSingleValue(jsonBodies) is { } value)
            return Task.FromResult(value);

        return Task.FromResult(new SchemaResult("{}", "", "",
            ["No valid JSON response bodies found — bodies may be HTML, binary protobuf, or otherwise non-parseable."]));
    }

    /// <summary>
    /// Infers an ordinary JSON list (array of T). Returns <see langword="null"/> when no body is an
    /// array or when the arrays are positional.
    /// </summary>
    private static SchemaResult? TryInferList(IReadOnlyList<string> jsonBodies)
    {
        var docs = jsonBodies.Select(JsonTypeMap.TryParse).OfType<JsonDocument>().ToList();
        try
        {
            var arrays = docs.Select(d => d.RootElement).Where(r => r.ValueKind == JsonValueKind.Array).ToList();
            var reading = ProtojsonAnalyzer.Classify(arrays);
            if (arrays.Count == 0 || reading == ArrayReading.Positional)
                return null;

            var items = arrays.SelectMany(a => a.EnumerateArray()).Select(JsonTypeMap.AnalyzeElement).ToList();
            var objects = items.Where(i => i.NestedFields is not null).ToList();
            var warnings = new List<string>();
            FieldInfo? item = null;

            if (objects.Count > 0)
            {
                // Same merge as object bodies, so optional fields and conflicts are reported alike
                var merged = TypeMerger.Merge(objects.ConvertAll(JsonTypeMap.FromObject));
                warnings.AddRange(merged.Warnings);
                item = merged.MergedMap.Root with { IsNullable = objects.Count < items.Count };
            }
            else if (items.Count > 0)
            {
                item = items.Aggregate(JsonTypeMap.MergeFieldInfo);

                var columns = arrays.SelectMany(a => a.EnumerateArray())
                    .Where(row => row.ValueKind == JsonValueKind.Array && row.GetArrayLength() > 0)
                    .Take(1)
                    .SelectMany(row => row.EnumerateArray().Select(cell => TypeName(JsonTypeMap.AnalyzeElement(cell).JsonType)))
                    .ToList();
                if (columns.Distinct().Skip(1).Any())
                {
                    // One item type cannot describe a row whose columns differ, so name none
                    item = item with { ArrayItemType = null };
                    warnings.Add($"The rows have columns of different types: {string.Join(", ", columns)}.");
                }
            }

            if (reading == ArrayReading.Ambiguous)
            {
                // More samples of a table show the same columns, so there is nothing to advise
                var isTable = arrays.SelectMany(a => a.EnumerateArray()).Any(e => e.ValueKind == JsonValueKind.Array);
                warnings.Add("The body can be a list, or fields identified by position (protojson): the captured samples fit both. "
                    + "The types hold for either."
                    + (isTable ? string.Empty : " Compare the samples to tell: fields keep their meaning at each position, list items do not."));
            }

            if (KindsOf(jsonBodies).Any(k => k != JsonFieldType.Array))
                warnings.Add("Some bodies are single JSON values. This schema covers only the array bodies.");

            var root = new FieldInfo { JsonType = JsonFieldType.Array, ArrayItemType = item };
            return new SchemaResult(
                JsonSchemaGenerator.Generate(root),
                CSharpRecordGenerator.GenerateBody(root, "InferredResponse", reading == ArrayReading.Ambiguous),
                OpenApiSchemaGenerator.Generate(root),
                warnings);
        }
        finally
        {
            docs.ForEach(d => d.Dispose());
        }
    }

    /// <summary>Infers bodies that are only a string, number, boolean or null.</summary>
    private static SchemaResult? InferSingleValue(IReadOnlyList<string> jsonBodies)
    {
        var kinds = KindsOf(jsonBodies);
        if (kinds.Count == 0)
            return null;

        var types = kinds.Where(k => k != JsonFieldType.Null).ToList();
        if (types.Count > 1)
        {
            var names = kinds.Select(TypeName).Order(StringComparer.Ordinal).ToList();
            return new SchemaResult(
                JsonSerializer.Serialize(new { type = names }),
                $"// The type of the body varies. Deserialize it as JsonElement.{Environment.NewLine}",
                $"type: [{string.Join(", ", names.Select(n => $"'{n}'"))}]{Environment.NewLine}",
                [$"The bodies are single JSON values of different types: {string.Join(", ", names)}."]);
        }

        var root = new FieldInfo
        {
            JsonType = types.Count == 1 ? types[0] : JsonFieldType.Null,
            IsNullable = kinds.Contains(JsonFieldType.Null),
        };
        return new SchemaResult(
            JsonSchemaGenerator.Generate(root),
            CSharpRecordGenerator.GenerateBody(root, "InferredResponse"),
            OpenApiSchemaGenerator.Generate(root),
            []);
    }

    /// <summary>The root types of the bodies that are JSON.</summary>
    private static HashSet<JsonFieldType> KindsOf(IReadOnlyList<string> jsonBodies)
    {
        var kinds = new HashSet<JsonFieldType>();
        foreach (var body in jsonBodies)
        {
            using var doc = JsonTypeMap.TryParse(body);
            if (doc is null)
                continue;
            kinds.Add(doc.RootElement.ValueKind switch
            {
                JsonValueKind.Object => JsonFieldType.Object,
                JsonValueKind.Array => JsonFieldType.Array,
                JsonValueKind.Number => JsonFieldType.Number,
                JsonValueKind.True or JsonValueKind.False => JsonFieldType.Boolean,
                JsonValueKind.Null => JsonFieldType.Null,
                _ => JsonFieldType.String,
            });
        }

        return kinds;
    }

    private static string TypeName(JsonFieldType type) => type switch
    {
        JsonFieldType.Number => "number",
        JsonFieldType.Boolean => "boolean",
        JsonFieldType.Null => "null",
        JsonFieldType.Object => "object",
        JsonFieldType.Array => "array",
        _ => "string",
    };

    /// <summary>The body without its prefix when it is a JSON array, otherwise <see langword="null"/>.</summary>
    private static string? ArrayTextOf(string body)
    {
        using var doc = JsonTypeMap.TryParse(body);
        if (doc?.RootElement.ValueKind != JsonValueKind.Array)
            return null;
        return body.AsSpan().TrimStart().StartsWith("[") ? body : doc.RootElement.GetRawText();
    }

    /// <summary>The JSON types that occur at some position. A position that a sample lacks does not count as null.</summary>
    private static List<string> ObservedTypes(IEnumerable<ProtojsonSchema> samples) =>
        samples.SelectMany(s => s.Fields)
            .Select(f => f.InferredType)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The fewest and most positions seen. <see langword="null"/> for arrays of arrays, which can be rows: their
    /// number says nothing about the format.
    /// </summary>
    private static (int Min, int Max)? PositionLimits(List<ProtojsonSchema> samples) =>
        samples.TrueForAll(s => s.Fields.All(f => f.NestedArray is not null))
            ? null
            : (samples.Min(s => s.Fields.Count), samples.Max(s => s.Fields.Count));

    private static string GenerateProtojsonSchema(List<string> observedTypes, (int Min, int Max)? limits)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine("  \"type\": \"array\",");
        sb.AppendLine("  \"description\": \"Protojson positional array\",");
        sb.AppendLine("  \"items\": {");
        sb.AppendLine("    \"anyOf\": [");
        sb.AppendLine(string.Join(",\n", observedTypes.Select(t => $"      {{ \"type\": \"{t}\" }}")));
        sb.AppendLine("    ]");
        sb.AppendLine(limits is null ? "  }" : "  },");
        if (limits is (var min, var max))
        {
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  \"minItems\": {min},");
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  \"maxItems\": {max}");
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string GenerateProtojsonCSharp(
        ProtojsonSchema schema,
        bool quoteSamples,
        IReadOnlyList<InferredField>? inferredFields = null,
        IReadOnlyList<ResolvedField>? resolvedFields = null,
        IReadOnlyList<ProtoFieldMappingInfo>? protoMappings = null)
    {
        // Build a fast lookup: position -> highest-confidence proto mapping
        // Priority order: field_constant > getter > position_access > descriptor
        var protoByPosition = BuildProtoMappingLookup(protoMappings);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("// Protojson positional schema — field names are inferred from position");
        sb.AppendLine("// Parse as JsonElement[] and access by index");
        sb.AppendLine("public sealed record InferredResponse(");

        // Build a set of used names to avoid duplicates
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        var usedTypeNames = new HashSet<string>(StringComparer.Ordinal) { "InferredResponse" };

        // Collect nested type definitions to append after the main record
        var nestedTypes = new List<string>();

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            var resolved = resolvedFields is not null && i < resolvedFields.Count
                ? resolvedFields[i]
                : null;

            var csType = field.InferredType switch
            {
                "string" => "string?",
                "integer" => "long?",
                "number" => "double?",
                "boolean" => "bool?",
                "array" => "JsonElement[]?",
                "object" => "JsonElement?",
                _ => "JsonElement?",
            };

            // If the resolved field has nested fields, generate a nested type
            if (resolved?.NestedFields is { Count: > 0 })
            {
                var nestedTypeName = resolved.IsRepeatedEntity && resolved.EntityTypeName is not null
                    ? resolved.EntityTypeName
                    : $"Field{i}Item";
                nestedTypeName = EnsureUnique(nestedTypeName, usedTypeNames);
                usedTypeNames.Add(nestedTypeName);
                csType = resolved.IsRepeatedEntity
                    ? $"{nestedTypeName}[]?"
                    : $"{nestedTypeName}?";
                nestedTypes.Add(GenerateNestedRecord(nestedTypeName, resolved.NestedFields));
            }

            // Determine the property name using priority order:
            // 1. ProtoFieldMapper (source code — highest confidence)
            // 2. RecursiveProtojsonAnalyzer resolved name (endpoint context + value patterns)
            // 3. ValueTypeInferrer suggested name (value pattern matching)
            // 4. Fallback: Field{i}
            string propertyName;
            string? protoSource = null;

            if (protoByPosition.TryGetValue(i, out var protoMapping))
            {
                // Highest priority: source-code evidence from decompiled Java
                var name = char.ToUpperInvariant(protoMapping.SuggestedName[0]) + protoMapping.SuggestedName[1..];
                propertyName = EnsureUnique(name, usedNames);
                protoSource = protoMapping.Source;
            }
            else if (resolved?.ResolvedName is not null)
            {
                var name = char.ToUpperInvariant(resolved.ResolvedName[0]) + resolved.ResolvedName[1..];
                propertyName = EnsureUnique(name, usedNames);
            }
            else
            {
                var inferred = inferredFields is not null && i < inferredFields.Count
                    ? inferredFields[i]
                    : null;
                propertyName = GetUniquePropertyName(inferred, i, usedNames);
            }
            usedNames.Add(propertyName);

            var comma = i < schema.Fields.Count - 1 ? "," : "";

            // Build comment: proto-sourced fields get a comment indicating origin
            var inferred2 = inferredFields is not null && i < inferredFields.Count
                ? inferredFields[i]
                : null;
            var comment = protoSource is not null
                ? $" // proto:{protoSource} (high confidence)"
                : BuildFieldComment(field, inferred2, quoteSamples);

            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture,
                $"    {csType} {propertyName}{comma}{comment}");
        }

        sb.AppendLine(");");

        // Append nested type definitions
        foreach (var nested in nestedTypes)
        {
            sb.AppendLine();
            sb.Append(nested);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Builds a dictionary from position to the single best proto mapping for that position.
    /// When multiple mappings exist for the same position, prefers higher-confidence evidence
    /// and breaks ties by source category priority (field_constant > getter > position_access).
    /// </summary>
    private static Dictionary<int, ProtoFieldMappingInfo> BuildProtoMappingLookup(
        IReadOnlyList<ProtoFieldMappingInfo>? protoMappings)
    {
        var result = new Dictionary<int, ProtoFieldMappingInfo>();
        if (protoMappings is null || protoMappings.Count == 0)
            return result;

        foreach (var mapping in protoMappings)
        {
            // Descriptor entries (position == -1) apply to the message as a whole — skip
            if (mapping.Position < 0)
                continue;

            if (!result.TryGetValue(mapping.Position, out var existing))
            {
                result[mapping.Position] = mapping;
                continue;
            }

            // Replace if new mapping has higher confidence, or same confidence but higher source priority
            if (IsHigherPriority(mapping, existing))
                result[mapping.Position] = mapping;
        }

        return result;
    }

    private static bool IsHigherPriority(ProtoFieldMappingInfo candidate, ProtoFieldMappingInfo current)
    {
        if (candidate.Confidence < current.Confidence) // High=0 < Medium=1 < Low=2
            return true;
        if (candidate.Confidence > current.Confidence)
            return false;
        // Same confidence: prefer by source category
        return SourcePriority(candidate.Source) < SourcePriority(current.Source);
    }

    private static int SourcePriority(string source) => source switch
    {
        "field_constant" => 0,
        "getter"         => 1,
        "position_access"=> 2,
        _                => 3,
    };

    private static string GenerateNestedRecord(
        string typeName,
        IReadOnlyList<ResolvedField> fields)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture,
            $"public sealed record {typeName}(");

        var usedNames = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < fields.Count; i++)
        {
            var f = fields[i];
            var csType = f.DataType switch
            {
                "string" => "string?",
                "integer" => "long?",
                "number" => "double?",
                "boolean" => "bool?",
                "array" => "JsonElement[]?",
                "object" => "JsonElement?",
                "null" => "JsonElement?",
                _ => "JsonElement?",
            };

            var name = f.ResolvedName is not null
                ? char.ToUpperInvariant(f.ResolvedName[0]) + f.ResolvedName[1..]
                : $"Field{i}";
            name = EnsureUnique(name, usedNames);
            usedNames.Add(name);

            var comma = i < fields.Count - 1 ? "," : "";
            var comment = f.SemanticType is not null ? $" // {f.SemanticType}" : "";

            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture,
                $"    {csType} {name}{comma}{comment}");
        }

        sb.AppendLine(");");
        return sb.ToString();
    }

    private static string EnsureUnique(string name, HashSet<string> usedNames)
    {
        if (!usedNames.Contains(name))
            return name;

        var suffix = 2;
        while (usedNames.Contains($"{name}{suffix}"))
            suffix++;
        return $"{name}{suffix}";
    }

    private static string GetUniquePropertyName(
        InferredField? inferred,
        int position,
        HashSet<string> usedNames)
    {
        if (inferred?.SuggestedName is null)
            return $"Field{position}";

        // Convert camelCase to PascalCase
        var name = char.ToUpperInvariant(inferred.SuggestedName[0]) + inferred.SuggestedName[1..];

        // Deduplicate
        if (usedNames.Contains(name))
        {
            var suffix = 2;
            while (usedNames.Contains($"{name}{suffix}"))
                suffix++;
            name = $"{name}{suffix}";
        }

        return name;
    }

    private static string BuildFieldComment(
        ProtojsonField field,
        InferredField? inferred,
        bool quoteSamples)
    {
        if (field.NestedArray is not null)
            return $" // nested array with {field.NestedArray.Fields.Count} fields";

        if (inferred is null || inferred.SemanticType is "unknown" or "null")
            return "";

        var parts = new List<string>
        {
            $"{inferred.SemanticType} ({ConfidenceToString(inferred.Confidence)} confidence)",
        };

        if (quoteSamples && inferred.SampleValues.Count > 0)
        {
            var sampleText = string.Join(", ", inferred.SampleValues);
            // Truncate if very long
            if (sampleText.Length > 80)
                sampleText = sampleText[..77] + "...";
            parts.Add(inferred.SampleValues.Count == 1
                ? $"sample: \"{sampleText}\""
                : $"values: {sampleText}");
        }

        // A line break in a sample would end the comment and leave the rest as code
        return LineBreakPattern().Replace($" // {string.Join(" \u2014 ", parts)}", " ");
    }

    [GeneratedRegex(@"[\r\n\u0085\u2028\u2029]+")]
    private static partial Regex LineBreakPattern();

    private static string ConfidenceToString(ConfidenceLevel level) => level switch
    {
        ConfidenceLevel.High => "high",
        ConfidenceLevel.Medium => "medium",
        ConfidenceLevel.Low => "low",
        _ => "unknown",
    };

    private static string GenerateProtojsonOpenApi(List<string> observedTypes, (int Min, int Max)? limits)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("type: array");
        sb.AppendLine("description: Protojson positional array — field names unknown, types inferred by position");
        if (limits is (var min, var max))
        {
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"minItems: {min}");
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"maxItems: {max}");
        }

        sb.AppendLine("items:");
        sb.AppendLine("  anyOf:");

        foreach (var type in observedTypes)
        {
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture,
                $"    - type: {(type == "null" ? "'null'" : type)}");
        }

        return sb.ToString();
    }
}
