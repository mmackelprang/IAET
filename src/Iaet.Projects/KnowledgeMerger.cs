using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Iaet.Core.Utilities;

namespace Iaet.Projects;

/// <summary>
/// Adds analyzer results to a knowledge file that people and agents also edit. Nothing in the file is removed:
/// entries are matched by the fields that identify them, a matched entry keeps its values and only gains missing ones.
/// </summary>
public static class KnowledgeMerger
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        // Keeps quotes and non-ASCII text of hand-written entries as they are.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonDocumentOptions ReadOptions = new() { AllowDuplicateProperties = false };

    /// <summary>Holds the single values of the last analysis, to tell them from values that a person corrected.</summary>
    private const string AnalyzedValues = "analyzedValues";

    /// <summary>Identity fields whose case has no meaning. Paths and code names that differ in case are different things.</summary>
    private static readonly string[] CaseInsensitiveKeys = ["uuid", "domain"];

    /// <summary>Merges <paramref name="fresh"/> into the file at <paramref name="path"/>. A run without news leaves the file untouched.</summary>
    /// <param name="path">The knowledge file; created when missing.</param>
    /// <param name="fresh">The object an analyzer would write to a new file.</param>
    /// <param name="identity">For arrays of objects, by property name: the fields that make two entries the same one.</param>
    /// <param name="refreshFacts">
    /// True to update single values, such as a version number, that still are what the last analysis wrote. False when
    /// the analyzer had no source for them, so they are only defaults.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>One line for each single value that was kept although the analysis found another one.</returns>
    /// <exception cref="InvalidDataException">The existing file is not usable. It is left as it is.</exception>
    public static async Task<IReadOnlyList<string>> MergeFileAsync(
        string path, JsonObject fresh, IReadOnlyDictionary<string, string[]> identity, bool refreshFacts = true, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        ArgumentNullException.ThrowIfNull(identity);

        var existing = File.Exists(path) ? await ReadAsync(path, ct).ConfigureAwait(false) : null;
        var merged = existing?.DeepClone().AsObject() ?? [];
        var kept = new List<string>();
        var analyzed = merged[AnalyzedValues] as JsonObject ?? [];
        foreach (var (name, value) in fresh)
        {
            if (value is null)
            {
                if (!merged.ContainsKey(name))
                    merged[name] = null;
            }
            else if (value is JsonArray items)
            {
                merged[name] ??= new JsonArray();
                if (merged[name] is not JsonArray known)
                    throw new InvalidDataException($"{path} was left unchanged: '{name}' should be a list.");
                Union(known, items, name, identity);
            }
            else if (value is JsonObject measured && merged[name] is JsonObject before)
            {
                foreach (var (field, fieldValue) in measured)
                    before[field] = fieldValue?.DeepClone();
            }
            else if (merged[name] is null
                || (refreshFacts && (JsonNode.DeepEquals(merged[name], value) || JsonNode.DeepEquals(merged[name], analyzed[name]))))
            {
                merged[name] = value.DeepClone();
                if (value is JsonValue)
                    analyzed[name] = value.DeepClone();
            }
            else if (refreshFacts)
            {
                kept.Add($"{Path.GetFileName(path)}: kept {name} {merged[name]!.ToJsonString(WriteOptions)}, the analysis found {value.ToJsonString(WriteOptions)}");
            }
        }

        // Last, so that it stays below the values themselves.
        merged.Remove(AnalyzedValues);
        if (analyzed.Count > 0)
            merged[AnalyzedValues] = analyzed;

        if (existing is not null && JsonNode.DeepEquals(existing, merged))
            return kept;
        await AtomicFile.WriteAllTextAsync(path, merged.ToJsonString(WriteOptions), ct).ConfigureAwait(false);
        return kept;
    }

    private static async Task<JsonObject> ReadAsync(string path, CancellationToken ct)
    {
        try
        {
            var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            return JsonNode.Parse(text, documentOptions: ReadOptions) as JsonObject
                ?? throw new InvalidDataException($"{path} was left unchanged: it should contain a JSON object.");
        }
        catch (JsonException ex)
        {
            throw JsonFile.Invalid(path, ex);
        }
    }

    private static void Union(JsonArray known, JsonArray fresh, string name, IReadOnlyDictionary<string, string[]> identity)
    {
        var keys = identity.GetValueOrDefault(name);
        foreach (var item in fresh)
        {
            var match = known.FirstOrDefault(k => IsSame(k, item, keys));
            if (match is null)
                known.Add(item?.DeepClone());
            else if (match is JsonObject entry && item is JsonObject update)
                Complete(entry, update, identity);
        }
    }

    private static void Complete(JsonObject entry, JsonObject fresh, IReadOnlyDictionary<string, string[]> identity)
    {
        foreach (var (field, value) in fresh)
        {
            if (entry[field] is JsonArray known && value is JsonArray items)
                Union(known, items, field, identity);
            else if (entry[field] is null && (value is not null || !entry.ContainsKey(field)))
                entry[field] = value?.DeepClone();
        }
    }

    private static bool IsSame(JsonNode? a, JsonNode? b, string[]? keys) =>
        keys is not null && a is JsonObject x && b is JsonObject y
            ? Array.TrueForAll(keys, k => string.Equals(x[k]?.ToString(), y[k]?.ToString(),
                CaseInsensitiveKeys.Contains(k) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            : JsonNode.DeepEquals(a, b);
}
