using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Prybar.Core.Utilities;
using Prybar.Native;

namespace Prybar.Specification;

/// <summary>
/// Reads and writes the specification of a project and what its owner said about it. Agents edit these files too, so a
/// file that does not fit is reported and never replaced.
/// </summary>
public sealed partial class SpecStore(string projectDirectory)
{
    private static readonly JsonSerializerOptions JsonOptions = new(NativeBinaryAnalyzer.JsonOptions)
    {
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, // What is skipped here would be lost with the next save.
        AllowDuplicateProperties = false, // Only one of the two would be kept.
    };

    public string Folder { get; } = Path.Combine(projectDirectory, "spec");

    private string SpecPath => Path.Combine(Folder, "spec.json");
    private string AnswersPath => Path.Combine(Folder, "answers.json");

    /// <summary>Returns null when the project has no specification.</summary>
    /// <exception cref="InvalidDataException">The file is damaged or of a newer Prybar; the message names it.</exception>
    public Task<AppSpec?> LoadAsync(CancellationToken ct = default) => ReadAsync<AppSpec>(SpecPath, ct);

    /// <exception cref="InvalidDataException">The file that would be replaced is damaged or of a newer Prybar; it was kept.</exception>
    public Task SaveAsync(AppSpec spec, CancellationToken ct = default) => WriteAsync(SpecPath, spec, ct);

    /// <summary>Returns empty lists when the owner has not said anything yet.</summary>
    /// <exception cref="InvalidDataException">The file is damaged or of a newer Prybar; the message names it.</exception>
    public async Task<OwnerAnswers> LoadAnswersAsync(CancellationToken ct = default)
    {
        try
        {
            return await ReadAsync<OwnerAnswers>(AnswersPath, ct).ConfigureAwait(false) ?? new OwnerAnswers();
        }
        catch (InvalidDataException ex) when (ex.InnerException is JsonException)
        {
            var left = UnfinishedAnswers().Select(f => f.Name).ToList();
            throw new InvalidDataException("The file with your answers is damaged. It was kept and nothing was changed. Restore an earlier copy."
                + (left.Count == 0 ? "" : $" What was said last can be in {string.Join(", ", left)} next to it.") + $"\n{ex.Message}", ex);
        }
    }

    /// <exception cref="InvalidDataException">The file that would be replaced is damaged or of a newer Prybar; it was kept.</exception>
    /// <exception cref="IOException">The file cannot be written; the message names it and says that nothing was stored.</exception>
    public async Task SaveAnswersAsync(OwnerAnswers answers, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(answers);
        await LoadAnswersAsync(ct).ConfigureAwait(false);
        if (File.Exists(AnswersPath) && new FileInfo(AnswersPath).IsReadOnly)
            throw new IOException($"Nothing was stored. {AnswersPath} is read-only. Allow writing to it, and run this again.");
        try
        {
            await WriteAsync(AnswersPath, answers with { Version = OwnerAnswers.CurrentVersion }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Nothing was stored. {AnswersPath} could not be written: {ex.Message}", ex);
        }
    }

    /// <summary>Lets one run at a time read, change and write the files. Dispose the result to let the next one in.</summary>
    /// <exception cref="IOException">Another run kept the lock for longer than <paramref name="patience"/>, or it cannot be set.</exception>
    public async Task<IDisposable> LockAsync(TimeSpan patience, CancellationToken ct = default)
    {
        var path = Path.Combine(Folder, ".lock");
        try
        {
            Directory.CreateDirectory(Folder);
            return await FileInUse.LockAsync(path, patience, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!FileInUse.Is(ex))
                throw new IOException($"The specification was not changed, because its lock {path} cannot be set: {ex.Message}", ex);
            throw FileInUse.Error($"The specification was not changed, because another run of prybar kept it locked for {patience.TotalSeconds:0} seconds ({path}). Run this again when the other run has finished.", ex);
        }
    }

    /// <summary>Deletes what a run left that was ended while it wrote. Call it under the lock.</summary>
    internal void DeleteUnfinishedFiles()
    {
        foreach (var file in new DirectoryInfo(Folder).EnumerateFiles("spec.json.*.tmp").Where(f => UnfinishedFile().IsMatch(f.Name)))
        {
            try
            {
                file.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use; the next run deletes it.
            }
        }
    }

    /// <summary>
    /// Files that a run left which was ended while it saved words of the owner, and that can hold words which are stored
    /// nowhere else. Only the owner deletes them. Those that are empty or hold nothing more than the answers are deleted here.
    /// Call it under the lock.
    /// </summary>
    /// <exception cref="InvalidDataException">The answers are damaged. Nothing was deleted.</exception>
    internal async Task<IReadOnlyList<string>> DeleteUnfinishedAnswersAsync(CancellationToken ct = default)
    {
        var kept = new List<string>();
        foreach (var (file, hasWords) in await ReadUnfinishedAnswersAsync(ct).ConfigureAwait(false))
        {
            try
            {
                if (hasWords)
                    kept.Add(file.Name);
                else
                    file.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use; the next run deletes it.
            }
        }
        return kept;
    }

    /// <summary>The same files, for a command that changes nothing.</summary>
    /// <exception cref="InvalidDataException">The answers are damaged.</exception>
    internal async Task<IReadOnlyList<string>> FindUnfinishedAnswersAsync(CancellationToken ct = default)
    {
        if (UnfinishedAnswers().Count == 0)
            return [];
        IDisposable? writing = null;
        try
        {
            // A run that saves at this moment has such a file too. It has the lock, so it is waited for.
            writing = await LockAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // A long run. A file named for nothing is better than words that nobody finds.
        }
        using (writing)
            return [.. (await ReadUnfinishedAnswersAsync(ct).ConfigureAwait(false)).Where(f => f.HasWords).Select(f => f.File.Name)];
    }

    private async Task<IReadOnlyList<(FileInfo File, bool HasWords)>> ReadUnfinishedAnswersAsync(CancellationToken ct)
    {
        var stored = WordsOf(await LoadAnswersAsync(ct).ConfigureAwait(false)).ToHashSet();
        var files = new List<(FileInfo, bool)>();
        foreach (var file in UnfinishedAnswers())
        {
            try
            {
                files.Add((file, file.Length > 0 && await ReadAsync<OwnerAnswers>(file.FullName, ct).ConfigureAwait(false) is { } left && !WordsOf(left).All(stored.Contains)));
            }
            catch (FileNotFoundException)
            {
                // The run that wrote it has finished.
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                files.Add((file, true)); // Half a file can hold the beginning of words.
            }
        }
        return files;
    }

    private static IEnumerable<(string, string, string?)> WordsOf(OwnerAnswers answers) =>
        answers.Answers.Concat(answers.Corrections).Select(a => (a.Id, a.Text, (string?)null)).Concat(answers.Decisions.Select(d => (d.Id, d.Decision.ToString(), d.Why)));

    private IReadOnlyList<FileInfo> UnfinishedAnswers() => Directory.Exists(Folder)
        ? [.. new DirectoryInfo(Folder).EnumerateFiles("answers.json.*.tmp").Where(f => UnfinishedFile().IsMatch(f.Name)).OrderBy(f => f.Name, StringComparer.Ordinal)] : [];

    /// <summary>The name that <see cref="AtomicFile"/> gives to a file until it is complete.</summary>
    [GeneratedRegex("^(?:spec|answers)\\.json\\.[0-9a-f]{32}\\.tmp$", RegexOptions.CultureInvariant)]
    private static partial Regex UnfinishedFile();

    private static async Task<T?> ReadAsync<T>(string path, CancellationToken ct) where T : class
    {
        if (!File.Exists(path))
            return null;
        var stream = await FileInUse.OpenReadAsync(path, ct).ConfigureAwait(false);
        await using var closing = stream.ConfigureAwait(false);
        try
        {
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = document.RootElement;
            // First, because a newer format can have properties that would be reported as damage.
            if (IsNewer(root, typeof(T) == typeof(AppSpec) ? AppSpec.CurrentVersion : OwnerAnswers.CurrentVersion))
                throw new InvalidDataException($"{path} was written by a newer Prybar and was kept. Update Prybar to use it. Nothing was changed.");
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Number && version.GetDouble() < 1)
                throw new InvalidDataException($"{path} has the version {version.GetRawText()}, which no Prybar writes, and was kept. Correct it by hand. Nothing was changed.");
            // The serializer accepts a null inside a list, also where the type does not allow one.
            if (HasNullInList(root))
                throw new JsonException("A list holds a null.");
            return root.Deserialize<T>(JsonOptions) ?? throw new JsonException("The file does not hold a JSON object.");
        }
        catch (JsonException ex)
        {
            throw JsonFile.Invalid(path, ex);
        }
    }

    private static bool IsNewer(JsonElement root, int current) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("version", out var version)
        && version.ValueKind == JsonValueKind.Number && version.GetDouble() > current;

    private static bool HasNullInList(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Array => element.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Null || HasNullInList(item)),
        JsonValueKind.Object => element.EnumerateObject().Any(property => HasNullInList(property.Value)),
        _ => false,
    };

    private async Task WriteAsync<T>(string path, T value, CancellationToken ct) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        await ReadAsync<T>(path, ct).ConfigureAwait(false); // Throws for a damaged file, which someone may still repair.
        Directory.CreateDirectory(Folder);
        await AtomicFile.WriteAllTextAsync(path, JsonSerializer.Serialize(value, JsonOptions), ct).ConfigureAwait(false);
    }
}
