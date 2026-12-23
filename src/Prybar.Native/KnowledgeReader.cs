using System.Text.Json;
using System.Text.Json.Nodes;
using Prybar.Core.Models;
using Prybar.Core.Utilities;

namespace Prybar.Native;

/// <summary>The content of <see cref="NativeKnowledge.BinariesFile"/>.</summary>
/// <param name="Binaries">The analyzed binaries.</param>
/// <param name="NotReached">Files from <c>--binary</c> or an APK that a stopped run left, by their path in the project.</param>
public sealed record StoredBinaries(IReadOnlyList<NativeBinaryInfo> Binaries, IReadOnlyList<string> NotReached);

/// <summary>
/// Reads knowledge files that people and agents also edit. A null holds nothing, so it is dropped wherever it stands
/// and the default value is used. Anything else that does not fit is reported, never skipped in silence.
/// </summary>
public static class KnowledgeReader
{
    /// <summary>Reads a list and fails on any damaged entry. For code that writes the list back.</summary>
    /// <exception cref="InvalidDataException">The file or an entry is damaged; the message names the file.</exception>
    /// <exception cref="IOException">Another program has the file open.</exception>
    public static async Task<List<T>> ReadListAsync<T>(string path, string property, CancellationToken ct = default) where T : class
    {
        var problems = new List<string>();
        var items = await ReadListAsync<T>(path, property, problems, ct).ConfigureAwait(false);
        return problems.Count == 0 ? items : throw Failure(path, problems[0]);
    }

    /// <summary>Reads the file with the analyzed binaries and fails on any damaged entry. For code that writes it back.</summary>
    /// <exception cref="InvalidDataException">The file or an entry is damaged; the message names the file.</exception>
    /// <exception cref="IOException">Another program has the file open.</exception>
    public static async Task<StoredBinaries> ReadBinariesAsync(string path, CancellationToken ct = default)
    {
        var problems = new List<string>();
        var stored = await ReadBinariesAsync(path, problems, ct).ConfigureAwait(false);
        return problems.Count == 0 ? stored : throw Failure(path, problems[0]);
    }

    internal static async Task<StoredBinaries> ReadBinariesAsync(string path, List<string> problems, CancellationToken ct)
    {
        var notReached = new List<string>();
        var binaries = await ReadListAsync<NativeBinaryInfo>(path, "binaries", problems, ct, root =>
        {
            if (root.TryGetProperty("notReached", out var list) && list.ValueKind == JsonValueKind.Array)
                notReached.AddRange(list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
        }).ConfigureAwait(false);
        return new StoredBinaries(binaries, notReached);
    }

    /// <summary>Reads what can be read and adds a line to <paramref name="problems"/> for the rest.</summary>
    internal static async Task<List<T>> ReadListAsync<T>(string path, string property, List<string> problems, CancellationToken ct, Action<JsonElement>? readMore = null) where T : class
    {
        var items = new List<T>();
        await ReadAsync(path, problems, root =>
        {
            readMore?.Invoke(root);
            if (!root.TryGetProperty(property, out var list) || list.ValueKind == JsonValueKind.Null)
                return;
            if (list.ValueKind != JsonValueKind.Array)
                throw new JsonException($"\"{property}\" is not a list.");
            var damaged = 0;
            string? reason = null;
            foreach (var entry in list.EnumerateArray().Where(e => e.ValueKind != JsonValueKind.Null))
            {
                try
                {
                    items.Add(Deserialize<T>(entry));
                }
                catch (JsonException ex)
                {
                    damaged++;
                    reason ??= ex.Message;
                }
            }
            if (damaged > 0)
                problems.Add($"knowledge/{Path.GetFileName(path)}: {damaged} of {list.GetArrayLength()} entries are damaged and missing here: {reason}");
        }, ct).ConfigureAwait(false);
        return items;
    }

    /// <summary>Reads a file that holds one object; null when there is no file.</summary>
    /// <exception cref="InvalidDataException">The file is damaged; the message names it.</exception>
    /// <exception cref="IOException">Another program has the file open.</exception>
    public static async Task<T?> ReadObjectAsync<T>(string path, CancellationToken ct = default) where T : class
    {
        var problems = new List<string>();
        var result = await ReadObjectAsync<T>(path, problems, ct).ConfigureAwait(false);
        return problems.Count == 0 ? result : throw Failure(path, problems[0]);
    }

    /// <summary>A file that is open elsewhere is not damaged, and must not be repaired.</summary>
    private static Exception Failure(string path, string problem) => problem == InUse(path) ? FileInUse.Error(problem) : new InvalidDataException(problem);

    private static string InUse(string path) => $"knowledge/{Path.GetFileName(path)} could not be read, because another program has it open. What it holds is missing here.";

    internal static async Task<T?> ReadObjectAsync<T>(string path, List<string> problems, CancellationToken ct) where T : class
    {
        T? result = null;
        await ReadAsync(path, problems, root => result = Deserialize<T>(root), ct).ConfigureAwait(false);
        return result;
    }

    private static async Task ReadAsync(string path, List<string> problems, Action<JsonElement> read, CancellationToken ct)
    {
        if (!File.Exists(path))
            return;
        try
        {
            var stream = await FileInUse.OpenReadAsync(path, ct).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new JsonException("The file does not hold a JSON object.");
                read(doc.RootElement);
            }
        }
        catch (IOException ex) when (FileInUse.Is(ex))
        {
            problems.Add(InUse(path));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            problems.Add($"knowledge/{Path.GetFileName(path)} could not be read, so what it holds is missing here: {LocalPaths.Hide(ex.Message, path, Path.GetDirectoryName(path))}");
        }
    }

    private static T Deserialize<T>(JsonElement element) where T : class
    {
        // Prybar writes no nulls, so the slower copy is made only for files that something else changed.
        var value = HasNull(element)
            ? WithoutNulls(JsonNode.Parse(element.GetRawText())!).Deserialize<T>(NativeBinaryAnalyzer.JsonOptions)
            : element.Deserialize<T>(NativeBinaryAnalyzer.JsonOptions);
        return value ?? throw new JsonException("The entry is empty.");
    }

    private static bool HasNull(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null => true,
        JsonValueKind.Array => element.EnumerateArray().Any(HasNull),
        JsonValueKind.Object => element.EnumerateObject().Any(p => HasNull(p.Value)),
        _ => false,
    };

    private static JsonNode WithoutNulls(JsonNode node)
    {
        switch (node)
        {
            case JsonArray array:
                array.RemoveAll(item => item is null);
                foreach (var item in array)
                    WithoutNulls(item!);
                break;
            case JsonObject properties:
                foreach (var (name, value) in properties.ToList())
                {
                    if (value is null)
                        properties.Remove(name);
                    else
                        WithoutNulls(value);
                }
                break;
        }
        return node;
    }
}
