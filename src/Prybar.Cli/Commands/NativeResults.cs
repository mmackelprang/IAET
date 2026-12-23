using System.Text.Json;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Native;
using Prybar.Native.DotNet;

namespace Prybar.Cli.Commands;

/// <summary>
/// The results of one <c>prybar native analyze</c> run. They are saved while the run goes on, so that a run that is
/// stopped, even by force, keeps the files it finished. Each save merges with what other runs stored in the meantime.
/// </summary>
/// <param name="projectDirectory">The project.</param>
/// <param name="app">The run over an application, which has its own list of files.</param>
/// <param name="targets">For other runs, the paths in the project of the files to analyze.</param>
/// <param name="project">Name of the project, for the commands in the questions.</param>
/// <param name="time">The clock; the system clock by default.</param>
internal sealed class NativeResults(string projectDirectory, NativeAppRun? app, IReadOnlyList<string> targets, string project = "<name>", TimeProvider? time = null)
{
    /// <summary>A finished file is stored after this time at the latest, however long the next one takes.</summary>
    internal static readonly TimeSpan LongestDelay = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly string _knowledge = Path.Combine(projectDirectory, "knowledge");
    private readonly List<NativeBinaryInfo> _results = [];

    /// <summary>The results before this position are saved.</summary>
    private int _saved;
    private long _lastSave;
    private TimeSpan _saveTime;

    /// <summary>What was stored before a save that failed half-way.</summary>
    private List<NativeBinaryInfo>? _before;

    /// <summary>How long the last save of a run waits for a program that has a file open. Nothing is analyzed meanwhile.</summary>
    internal TimeSpan Patience { get; init; } = KnowledgeLock.Patience;

    /// <summary>The same for the saves between two files, which can be made up for later.</summary>
    internal TimeSpan ShortPatience { get; init; } = TimeSpan.FromSeconds(5);

    public IReadOnlyList<NativeBinaryInfo> All => _results;

    /// <summary>Number of binaries in the knowledge file.</summary>
    public int Stored { get; private set; }

    /// <summary>Number of results of an earlier <c>--app</c> run that were kept or removed.</summary>
    public int Kept { get; private set; }
    public int Dropped { get; private set; }

    public NativeCommand.UnknownsMerge Unknowns { get; private set; } = new(0, 0, 0);

    public int Unsaved => _results.Count - _saved;

    /// <summary>
    /// Adds a result and saves it, unless the last save was a moment ago and took long: with much stored code, saving
    /// after each of many small files would take most of the time. <see cref="WhileAsync"/> makes up for it.
    /// </summary>
    public async Task AddAsync(NativeBinaryInfo result, CancellationToken ct)
    {
        _results.Add(result);
        if (_lastSave == 0 || Delay() <= TimeSpan.Zero)
            await TrySaveAsync(ShortPatience, ct).ConfigureAwait(false);
    }

    /// <summary>Saves what is finished. A failure is only reported: the results stay here for the next save.</summary>
    /// <returns>Whether it was saved.</returns>
    public async Task<bool> TrySaveAsync(TimeSpan patience, CancellationToken ct)
    {
        try
        {
            await SaveAsync(isFinished: false, patience, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is CliException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // As after a slow save, the next one is not tried at once.
            (_lastSave, _saveTime) = (_time.GetTimestamp(), LongestDelay);
            await Console.Error.WriteLineAsync($"Warning: {Unsaved} finished {(Unsaved == 1 ? "result is" : "results are")} not saved yet: {TerminalText.Escape(ex.Message)}").ConfigureAwait(false);
            return false;
        }
    }

    private TimeSpan Delay() => (_saveTime * 4 < LongestDelay ? _saveTime * 4 : LongestDelay) - _time.GetElapsedTime(_lastSave);

    /// <summary>Waits for the analysis of the next file and saves in the meantime what is not saved yet.</summary>
    public async Task<NativeBinaryInfo> WhileAsync(Task<NativeBinaryInfo> analysis, CancellationToken ct)
    {
        if (Unsaved > 0)
        {
            var delay = Delay();
            if (delay > TimeSpan.Zero)
                await Task.WhenAny(analysis, Task.Delay(delay, _time, ct)).ConfigureAwait(false);
            if (!analysis.IsCompleted && !ct.IsCancellationRequested)
                await TrySaveAsync(ShortPatience, ct).ConfigureAwait(false);
        }
        return await analysis.ConfigureAwait(false);
    }

    /// <exception cref="CliException">It could not be saved; the message says why.</exception>
    public async Task SaveAsync(bool isFinished, CancellationToken ct)
    {
        try
        {
            await SaveAsync(isFinished, Patience, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new CliException(ex.Message + (Unsaved == 0 ? string.Empty
                : $" {Unsaved} finished {(Unsaved == 1 ? "result is" : "results are")} not saved. Run the same command again when the file can be used; what the decompilers made is kept and used again."), ex);
        }
    }

    /// <summary>Tries again until the time is over, as long as another program has a file open.</summary>
    private async Task SaveAsync(bool isFinished, TimeSpan patience, CancellationToken ct)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            try
            {
                await SaveOnceAsync(isFinished, patience, ct).ConfigureAwait(false);
                return;
            }
            catch (IOException ex) when (FileInUse.Is(ex) && TimeProvider.System.GetElapsedTime(started) < patience)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task SaveOnceAsync(bool isFinished, TimeSpan patience, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        Directory.CreateDirectory(_knowledge);
        var path = Path.Combine(_knowledge, NativeKnowledge.BinariesFile);
        // Another run waits here, so what it stored in the meantime is read again and merged, not overwritten.
        using var held = await KnowledgeLock.AcquireAsync(path, Path.Combine(projectDirectory, "native", "knowledge.lock"), patience, ct).ConfigureAwait(false);
        var (before, left) = await KnowledgeReader.ReadBinariesAsync(path, ct).ConfigureAwait(false);
        var stored = before.ToList();
        _before ??= stored;
        for (var i = _saved; i < _results.Count; i++)
            _results[i] = EarlierResults.Keep(stored.Find(s => s.Path.Equals(_results[i].Path, StringComparison.OrdinalIgnoreCase)), _results[i]);

        // The inventory describes one application, so results of an earlier --app run do not stay next to it.
        var unchanged = app?.Kept(isFinished) ?? [];
        var kept = app is null ? stored : [.. stored.Where(b => !NativeKnowledge.IsAppCopy(b.Path)), .. unchanged];
        var known = kept.Concat(_results).Select(b => b.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dropped = _before.Count(b => !known.Contains(b.Path));
        Kept = unchanged.Count;
        var merged = NativeCommand.MergeBinaries(kept, _results);
        // A file stays in this list until a run analyzes it or it is deleted.
        var notReached = left.Concat(targets).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(p => !_results.Any(r => r.Path.Equals(p, StringComparison.OrdinalIgnoreCase)) && File.Exists(Path.Combine(projectDirectory, p))).ToList();
        if (merged.Count > 0 || stored.Count > 0 || notReached.Count > 0 || left.Count > 0)
            await WriteAsync(path, new { analyzedAt = DateTimeOffset.UtcNow, notReached, binaries = merged }, ct).ConfigureAwait(false);
        Stored = merged.Count;
        if (app is not null && isFinished)
            DotNetAnalyzer.RemoveUnusedSource(projectDirectory, merged);
        if (app is not null)
            await WriteAsync(Path.Combine(_knowledge, NativeKnowledge.InventoryFile), app.ToInventory(isFinished), ct).ConfigureAwait(false);

        var fresh = _results.Skip(_saved).ToList();
        var unknowns = await NativeCommand.MergeUnknownsAsync(
            Path.Combine(_knowledge, NativeKnowledge.UnknownsFile),
            fresh.SelectMany(r => r.Unknowns).Concat(app?.Unknowns(project) ?? []),
            fresh.Select(r => r.Path),
            fresh.Where(r => NativeBinaryAnalyzer.FunctionEngine(r) is not null || r.Engine?.Outcome == EngineOutcome.NoCode).Select(r => r.Path),
            ct,
            app is null ? null : question => IsFromEarlierAppRun(question, _before, [.. _results, .. unchanged])).ConfigureAwait(false);
        Unknowns = new(Unknowns.Added + unknowns.Added, Unknowns.Reopened + unknowns.Reopened, Unknowns.KeptClosed + unknowns.KeptClosed);

        Dropped += dropped;
        _before = null;
        _saved = _results.Count;
        _lastSave = _time.GetTimestamp();
        _saveTime = _time.GetElapsedTime(started);
    }

    private static Task WriteAsync(string path, object value, CancellationToken ct) =>
        AtomicFile.WriteAllTextAsync(path, JsonSerializer.Serialize(value, NativeBinaryAnalyzer.JsonOptions), ct);

    /// <summary>True for an <c>--app</c> copy that this run neither analyzed nor kept, or that was another file before.</summary>
    private static bool IsFromEarlierAppRun(string path, List<NativeBinaryInfo> before, List<NativeBinaryInfo> now)
    {
        // Each save asks these questions again as long as they are open.
        if (path.StartsWith(NativeKnowledge.InventoryContext, StringComparison.Ordinal))
            return true;
        if (!NativeKnowledge.IsAppCopy(path))
            return false;
        var current = now.Find(b => b.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        var earlier = before.Find(b => b.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        return current is null || (earlier is not null && earlier.Sha256 != current.Sha256);
    }
}
