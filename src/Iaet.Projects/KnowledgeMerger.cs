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

    /// <summary>Merges <paramref name="fresh"/> into the file at <paramref name="path"/>. A run without news leaves the file untouched.</summary>
    /// <param name="path">The knowledge file; created when missing.</param>
    /// <param name="fresh">The object an analyzer would write to a new file.</param>
    /// <param name="identity">For arrays of objects, by property name: the fields that make two entries the same one.</param>
    /// <param name="refreshFacts">
    /// True to replace single values, such as a version number, with fresh ones. False when the analyzer had no source
    /// for them, so they are only defaults.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidDataException">The existing file is not usable. It is left as it is.</exception>
    public static async Task MergeFileAsync(
        string path, JsonObject fresh, IReadOnlyDictionary<string, string[]> identity, bool refreshFacts = true, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        ArgumentNullException.ThrowIfNull(identity);

        var existing = File.Exists(path) ? await ReadAsync(path, ct).ConfigureAwait(false) : null;
        var merged = existing?.DeepClone().AsObject() ?? [];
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
            else if (refreshFacts || merged[name] is null)
            {
                merged[name] = value.DeepClone();
            }
        }

        if (existing is not null && JsonNode.DeepEquals(existing, merged))
            return;
        await File.WriteAllTextAsync(path, merged.ToJsonString(WriteOptions), ct).ConfigureAwait(false);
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
            ? Array.TrueForAll(keys, k => string.Equals(x[k]?.ToString(), y[k]?.ToString(), StringComparison.OrdinalIgnoreCase))
            : JsonNode.DeepEquals(a, b);
}
