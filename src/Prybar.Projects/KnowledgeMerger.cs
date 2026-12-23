using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Prybar.Core.Utilities;

namespace Prybar.Projects;

/// <summary>
/// Adds analyzer results to a knowledge file that people and agents also edit. Nothing in the file is removed:
/// entries are matched by the fields that identify them, a matched entry keeps its values and only gains missing ones.
/// The exception are fields that follow the analysis, such as a line number, until someone changes them.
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

    /// <summary>
    /// Holds the single values and the followed fields as the last analysis wrote them, to tell them from values that a
    /// person corrected.
    /// </summary>
    private const string AnalyzedValues = "analyzedValues";

    /// <summary>A followed field that is only replaced by a better value.</summary>
    private const string Confidence = "confidence";

    /// <summary>
    /// A followed field that tells entries with the same identity apart. An entry that an analysis wrote and no longer
    /// finds gets the mark <see cref="NotFound"/>.
    /// </summary>
    private const string Line = "line";

    private const string NotFound = "notFound";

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
    /// <param name="followed">For arrays of objects, by property name: the fields that follow the analysis.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// One line for each single value that was kept although the analysis found another one, and one with the number of
    /// entries that the analysis no longer finds.
    /// </returns>
    /// <exception cref="InvalidDataException">The existing file is not usable. It is left as it is.</exception>
    public static async Task<IReadOnlyList<string>> MergeFileAsync(
        string path,
        JsonObject fresh,
        IReadOnlyDictionary<string, string[]> identity,
        bool refreshFacts = true,
        IReadOnlyDictionary<string, string[]>? followed = null,
        CancellationToken ct = default)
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
                if (followed?.GetValueOrDefault(name) is null)
                {
                    Union(known, items, name, identity);
                    continue;
                }

                var lost = Follow(known, items, name, identity, followed, analyzed);
                if (lost > 0)
                    kept.Add($"{Path.GetFileName(path)}: {lost} of the {name} are no longer in the source and now have \"{NotFound}\": true");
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

    /// <summary>
    /// Like <see cref="Union"/>, but fields that still have the value of the last analysis follow this one.
    /// <paramref name="record"/> has those values by list, entry and field. Returns how many entries were newly marked.
    /// </summary>
    private static int Follow(
        JsonArray known,
        JsonArray fresh,
        string name,
        IReadOnlyDictionary<string, string[]> identity,
        IReadOnlyDictionary<string, string[]> followed,
        JsonObject record)
    {
        var keys = identity[name];
        var fields = followed[name];
        var hasLines = fields.Contains(Line);
        var before = record[name] as JsonObject ?? [];
        var after = new JsonObject();

        // Which fields of each entry are the analyzer's own
        var own = known.OfType<JsonObject>().ToDictionary(
            entry => entry,
            entry => fields.Where(f => (before[KeyOf(entry, keys)]?[f] as JsonArray)?.Any(v => JsonNode.DeepEquals(v, entry[f])) == true)
                .ToHashSet(StringComparer.Ordinal));
        var found = new HashSet<JsonObject>();

        var items = fresh.OfType<JsonObject>().ToList();
        if (hasLines)
            items = items.DistinctBy(i => (KeyOf(i, keys), i[Line]?.ToString())).ToList();

        var byKey = known.OfType<JsonObject>().GroupBy(e => KeyOf(e, keys), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        // Entries on an unchanged line first, so that the others are left for the ones that moved
        var matches = new Dictionary<JsonObject, JsonObject>();
        if (hasLines)
        {
            foreach (var item in items)
            {
                if (byKey.GetValueOrDefault(KeyOf(item, keys))?.Find(e => !found.Contains(e) && JsonNode.DeepEquals(e[Line], item[Line])) is { } entry)
                {
                    matches[item] = entry;
                    found.Add(entry);
                }
            }
        }

        foreach (var item in items)
        {
            var itemKey = KeyOf(item, keys);
            var entry = matches.GetValueOrDefault(item)
                ?? byKey.GetValueOrDefault(itemKey)?.Find(e => !hasLines || !found.Contains(e));
            if (entry is null)
            {
                entry = [];
                foreach (var key in item.Select(f => f.Key))
                    entry[key] = item[key] is JsonArray && followed.ContainsKey(key) ? new JsonArray() : null;
                own[entry] = [];
                known.Add(entry);
                if (!byKey.TryAdd(itemKey, [entry]))
                    byKey[itemKey].Add(entry);
            }

            found.Add(entry);
            foreach (var field in fields)
            {
                var isBetter = field != Confidence || Rank(item[field]) < Rank(entry[field]);
                if (item[field] is { } value && (entry[field] is null || (own[entry].Contains(field) && isBetter)))
                {
                    entry[field] = value.DeepClone();
                    own[entry].Add(field);
                }
            }

            // Lists in the entry can have followed fields too, and Complete must not merge those
            var rest = item.DeepClone().AsObject();
            foreach (var list in item.Where(f => f.Value is JsonArray && followed.ContainsKey(f.Key)).Select(f => f.Key).ToList())
            {
                entry[list] ??= new JsonArray();
                if (entry[list] is JsonArray nested)
                {
                    var nestedRecord = Child(after, itemKey);
                    if (before[itemKey]?[list] is { } last && !nestedRecord.ContainsKey(list))
                        nestedRecord[list] = last.DeepClone();
                    Follow(nested, item[list]!.AsArray(), list, identity, followed, nestedRecord);
                }

                rest.Remove(list);
            }

            Complete(entry, rest, identity);
        }

        var marked = 0;
        foreach (var entry in known.OfType<JsonObject>())
        {
            var key = KeyOf(entry, keys);
            var isAnalyzed = before.ContainsKey(key);
            if (hasLines && found.Contains(entry))
            {
                entry.Remove(NotFound);
            }
            else if (hasLines && isAnalyzed && entry[NotFound] is null
                && (own[entry].Contains(Line) || !byKey[key].Exists(found.Contains)))
            {
                entry[NotFound] = true;
                marked++;
            }

            if (!isAnalyzed && own[entry].Count == 0)
                continue;
            foreach (var field in fields)
            {
                var values = Child(after, key)[field] as JsonArray;
                if (values is null)
                    after[key]![field] = values = [];
                if (own[entry].Contains(field) && !values.Any(v => JsonNode.DeepEquals(v, entry[field])))
                    values.Add(entry[field]?.DeepClone());
            }

            // Nested lists of entries that this run did not find
            foreach (var (list, last) in before[key] as JsonObject ?? [])
            {
                if (followed.ContainsKey(list) && !after[key]!.AsObject().ContainsKey(list))
                    after[key]![list] = last?.DeepClone();
            }
        }

        record.Remove(name);
        if (after.Count > 0)
            record[name] = after;
        return marked;
    }

    private static JsonObject Child(JsonObject parent, string key)
    {
        if (parent[key] is not JsonObject child)
            parent[key] = child = [];
        return child;
    }

    private static string KeyOf(JsonObject entry, string[] keys) =>
#pragma warning disable CA1308 // Only a key; lowercase is how the UUIDs and domains are mostly written
        string.Join(" | ", keys.Select(k => CaseInsensitiveKeys.Contains(k) ? entry[k]?.ToString().ToLowerInvariant() : entry[k]?.ToString()));
#pragma warning restore CA1308

    /// <summary>Lower is better. A value that no analyzer writes is never replaced.</summary>
    private static int Rank(JsonNode? confidence) => confidence?.ToString() switch
    {
        "high" => 0,
        "medium" => 1,
        "low" => 2,
        _ => -1,
    };

    private static bool IsSame(JsonNode? a, JsonNode? b, string[]? keys) =>
        keys is not null && a is JsonObject x && b is JsonObject y
            ? Array.TrueForAll(keys, k => string.Equals(x[k]?.ToString(), y[k]?.ToString(),
                CaseInsensitiveKeys.Contains(k) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            : JsonNode.DeepEquals(a, b);
}
