using System.Collections.Immutable;

namespace Prybar.Schema;

/// <summary>
/// Result of merging multiple <see cref="JsonTypeMap"/> instances.
/// </summary>
public sealed record MergeResult(JsonTypeMap MergedMap, IReadOnlyList<string> Warnings);

/// <summary>
/// Merges multiple <see cref="JsonTypeMap"/> instances, detecting nullable fields, optional fields, and type conflicts.
/// </summary>
public static class TypeMerger
{
    /// <summary>
    /// Merges a list of <see cref="JsonTypeMap"/> instances into a single map with conflict warnings.
    /// </summary>
    public static MergeResult Merge(IReadOnlyList<JsonTypeMap> maps)
    {
        ArgumentNullException.ThrowIfNull(maps);

        if (maps.Count == 0)
        {
            return new MergeResult(JsonTypeMap.FromObject(new FieldInfo
            {
                JsonType = JsonFieldType.Object,
                NestedFields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal),
            }), []);
        }

        var conflicts = new List<(string Key, string Warning)>();
        var allKeys = new HashSet<string>(StringComparer.Ordinal);

        // Collect all field names across all maps
        foreach (var map in maps)
        {
            foreach (var key in map.Fields.Keys)
            {
                allKeys.Add(key);
            }
        }

        var merged = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);

        foreach (var key in allKeys)
        {
            FieldInfo? current = null;
            bool isOptional = false;

            foreach (var map in maps)
            {
                if (!map.Fields.TryGetValue(key, out var field))
                {
                    // Field missing in this sample — it's optional
                    isOptional = true;
                    continue;
                }

                if (current is null)
                {
                    current = field;
                }
                else
                {
                    // Detect type conflicts before merging
                    if (current.JsonType != JsonFieldType.Null
                        && field.JsonType != JsonFieldType.Null
                        && current.JsonType != field.JsonType)
                    {
                        conflicts.Add((key, $"Type conflict on field '{key}': {current.JsonType} vs {field.JsonType}"));
                    }

                    current = JsonTypeMap.MergeFieldInfo(current, field);
                }
            }

            if (current is not null)
            {
                if (isOptional)
                {
                    current = current with { IsNullable = true };
                }

                merged[key] = current;
            }
        }

        var root = JsonTypeMap.FoldGeneratedIds(new FieldInfo
        {
            JsonType = JsonFieldType.Object,
            NestedFields = merged,
            MapValueType = maps.Select(m => m.Root.MapValueType).Aggregate(JsonTypeMap.MergeOptional),
            DataKeys = maps.Select(m => m.Root.DataKeys).Aggregate((a, b) => a.Union(b)),
        });

        // A key that turned out to be data must not be in a warning either
        var warnings = conflicts.Where(c => root.NestedFields!.ContainsKey(c.Key)).Select(c => c.Warning).ToList();
        var dataKeys = AddMixedTypes(root, string.Empty, conflicts.Select(c => c.Key).ToHashSet(StringComparer.Ordinal), warnings);
        if (dataKeys > 0)
        {
            warnings.Add($"{(dataKeys == 1 ? "1 object key looks" : $"{dataKeys} object keys look")} like captured data, "
                + "such as a phone number, email address or id. The schema leaves such keys out and describes only their values.");
        }

        return new MergeResult(JsonTypeMap.FromObject(root), warnings);
    }

    /// <summary>
    /// Adds a warning for each type conflict that is not in <paramref name="known"/>, by the path of its field.
    /// Returns the number of keys that are data.
    /// </summary>
    private static int AddMixedTypes(FieldInfo field, string path, HashSet<string> known, List<string> warnings)
    {
        if (field.HasMixedTypes && !known.Contains(path))
            warnings.Add($"Type conflict on field '{path}': its values have different types, so the schema names none.");

        var count = field.DataKeys.Count;
        foreach (var (name, child) in field.NestedFields ?? [])
            count += AddMixedTypes(child, path.Length == 0 ? name : $"{path}.{name}", known, warnings);
        if (field.MapValueType is not null)
            count += AddMixedTypes(field.MapValueType, path.Length == 0 ? "*" : $"{path}.*", known, warnings);
        if (field.ArrayItemType is not null)
            count += AddMixedTypes(field.ArrayItemType, $"{path}[]", known, warnings);
        return count;
    }
}
