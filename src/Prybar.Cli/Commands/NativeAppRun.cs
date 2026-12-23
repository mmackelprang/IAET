using System.Security.Cryptography;
using Prybar.Core.Models;
using Prybar.Native;

namespace Prybar.Cli.Commands;

/// <summary>One <c>prybar native analyze --app</c> run: scans the folder, copies the selected files and keeps their outcome.</summary>
internal sealed class NativeAppRun
{
    private readonly string _folder;
    private readonly int _maxFiles;
    private readonly List<AppFile> _files;

    /// <summary>Copied file to its position in <see cref="_files"/>.</summary>
    private readonly Dictionary<string, int> _copies = new(StringComparer.OrdinalIgnoreCase);

    private NativeAppRun(string folder, int maxFiles, List<AppFile> files) => (_folder, _maxFiles, _files) = (folder, maxFiles, files);

    /// <summary>Why a selected file was not analyzed, by its position in <see cref="_files"/>.</summary>
    private readonly Dictionary<int, string> _failures = [];

    /// <summary>What an earlier run found in a file that did not change since, by its position in <see cref="_files"/>.</summary>
    private readonly Dictionary<int, EarlierFile> _earlier = [];

    /// <param name="Entry">The inventory entry of the earlier run.</param>
    /// <param name="Result">What it found.</param>
    /// <param name="IsUnchanged">False when the file could not be opened now, so that nothing is known about it.</param>
    private sealed record EarlierFile(AppFile Entry, NativeBinaryInfo Result, bool IsUnchanged);

    /// <summary>A file from this size on takes long, so it is analyzed after all others.</summary>
    private const long LargeFile = 32 * 1024 * 1024;

    /// <summary>The files to analyze, in order.</summary>
    public IReadOnlyList<string> Copies { get; private set; } = [];

    /// <summary>What went wrong with each file that could not be copied, with full paths. For the console only.</summary>
    public IReadOnlyList<string> CopyFailures => _copyFailures;

    private readonly List<string> _copyFailures = [];

    /// <summary>Files that could not be copied or analyzed, by their path in the application.</summary>
    public IReadOnlyList<string> Failed => _failures.Keys.Order().Select(at => _files[at].Path).ToList();

    /// <summary>Follows a link to the folder, so that Prybar's own data inside it is recognized.</summary>
    public static string RealPath(string folder) => Directory.ResolveLinkTarget(folder, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(folder);

    /// <summary>True for the folder with all projects, and for a project or anything in it.</summary>
    public static bool IsProjectData(string folder, string projectDir)
    {
        var projects = RealPath(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDir)))!);
        if (!AppInventoryScanner.IsInside(projects, folder))
            return false;
        var first = Path.GetRelativePath(projects, folder).Split(Path.DirectorySeparatorChar)[0];
        return first == "." || File.Exists(Path.Combine(projects, first, "project.json"));
    }

    public static NativeAppRun Start(string folder, string projectDir, int maxFiles, AppInventory? earlier, IReadOnlyList<NativeBinaryInfo> stored, CancellationToken ct)
    {
        // The projects folder can lie inside the application folder. It holds copies of these files.
        var scanned = AppInventoryScanner.Scan(folder, RealPath(Path.GetDirectoryName(Path.GetFullPath(projectDir))!), ct);
        var (files, selected) = AppInventoryScanner.Select(scanned, maxFiles, CopyNames(earlier));
        var run = new NativeAppRun(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), maxFiles, [.. files]);

        var destination = Path.GetFullPath(Path.Combine(projectDir, NativeKnowledge.AppBinariesFolder));
        Directory.CreateDirectory(destination);
        var copies = new List<string>();
        foreach (var (file, copyName) in selected)
        {
            ct.ThrowIfCancellationRequested();
            var copy = Path.Combine(destination, copyName);
            run._copies[copy] = run._files.IndexOf(file);
            try
            {
                File.Copy(Path.Combine(folder, file.Path), copy, overwrite: true);
                // A read-only copy could not be replaced by the next run.
                File.SetAttributes(copy, FileAttributes.Normal);
                copies.Add(copy);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                run.RecordFailure(copy, ex);
                run._copyFailures.Add($"{file.Path} could not be copied: {ex.Message}");
            }
        }
        run.Copies = copies.OrderBy(c => new FileInfo(c).Length is var size && size >= LargeFile ? size : 0).ToList();
        if (earlier is not null)
            run.FindUnchanged(earlier, stored, ct);
        return run;
    }

    /// <summary>
    /// Finds the stored results of files whose path and content are the same as in an earlier run. They are used for
    /// every file that this run does not analyze. Everything else from earlier runs is out of date or belongs to
    /// another application.
    /// </summary>
    private void FindUnchanged(AppInventory earlier, IReadOnlyList<NativeBinaryInfo> stored, CancellationToken ct)
    {
        var isSameFolder = _folder.Equals(earlier.Folder, AppInventoryScanner.PathComparison);
        foreach (var old in earlier.Files.Where(f => f.AnalyzedAs is not null && NativeKnowledge.IsAppCopy(f.AnalyzedAs)))
        {
            ct.ThrowIfCancellationRequested();
            var at = _files.FindIndex(f => f.Path == old.Path && (f.Kind == AppFileKind.Native || AppInventoryScanner.IsUnreadableNow(f)));
            var result = stored.FirstOrDefault(b => b.Path.Equals(old.AnalyzedAs, StringComparison.OrdinalIgnoreCase));
            if (at < 0 || result is null)
                continue;
            var unchanged = _files[at].Kind == AppFileKind.Native ? HasContent(Path.Combine(_folder, old.Path), result.Sha256) : null;
            // Without a look at the content, the same name in another folder says nothing.
            if (unchanged == true || (unchanged is null && isSameFolder))
                _earlier[at] = new EarlierFile(old, result, unchanged == true);
        }
    }

    /// <summary>Earlier results of the files that this run has not analyzed, each with a statement why.</summary>
    public IReadOnlyList<NativeBinaryInfo> Kept(bool isFinished) => _earlier
        .Where(e => _files[e.Key].AnalyzedAs is null)
        .OrderBy(e => e.Key)
        .Select(e => e.Value.Result with { Limitations = [.. e.Value.Result.Limitations.Where(l => !l.StartsWith(EarlierRun, StringComparison.Ordinal)), WhyKept(e.Key, e.Value, isFinished)] })
        .ToList();

    private string WhyKept(int at, EarlierFile earlier, bool isFinished) =>
        !earlier.IsUnchanged ? EarlierRun + "; the last run could not open the file, so it is not known whether they still fit."
        : _failures.TryGetValue(at, out var reason) ? $"{EarlierRun} on the same bytes; the last run could not analyze it again: {reason}."
        : !isFinished && _copies.ContainsValue(at) ? EarlierRun + " on the same bytes; the last run was stopped before it reached this file."
        : NotRepeated;

    private const string EarlierRun = "All results for this file are from an earlier run";
    internal const string NotRepeated = EarlierRun + " on the same bytes; the last run did not analyze it again, because it was over --max-files.";

    /// <summary>The names of the copies made before, by path in the application. Only plain file names are used.</summary>
    private static Dictionary<string, string> CopyNames(AppInventory? earlier)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in earlier?.Files ?? [])
        {
            if (file.AnalyzedAs is { } path && NativeKnowledge.IsAppCopy(path) && path[NativeKnowledge.AppBinariesFolder.Length..] is { Length: > 0 } name
                && ProjectFileName(name) && !names.ContainsValue(name))
                names.TryAdd(file.Path, name);
        }
        return names;
    }

    private static bool ProjectFileName(string name) => name.IndexOfAny(['/', '\\', ':']) < 0 && name is not ("." or "..");

    /// <summary>Null when the file cannot be read.</summary>
    private static bool? HasContent(string path, string sha256)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public string Describe()
    {
        var kinds = _files.GroupBy(f => f.Kind).OrderBy(g => g.Key).Select(g => Label(g.Key, g.Count()));
        var main = _files.Where(f => f.IsMain).Select(f => f.Path).ToList();
        return $"Found {Files(_files.Count, "file")} in {_folder}: {string.Join(", ", kinds)}." + Environment.NewLine
            + (main.Count == 0 ? "No main program found." : $"Main programs: {string.Join(", ", main.Take(5))}{(main.Count > 5 ? $" and {main.Count - 5} more" : string.Empty)}. {AppInventoryScanner.MainSelection}")
            + Environment.NewLine + $"Analyzing {Files(Copies.Count, "native file")} (limit {_maxFiles}, set with --max-files).";
    }

    public void RecordResult(string copy, string analyzedAs) =>
        _files[_copies[copy]] = _files[_copies[copy]] with { AnalyzedAs = analyzedAs, NotAnalyzedReason = null };

    public void RecordFailure(string copy, Exception ex)
    {
        var at = _copies[copy];
        _failures[at] = ex switch
        {
            UnauthorizedAccessException => "access denied",
            IOException => "could not be copied or read",
            _ => $"analysis failed ({ex.GetType().Name})",
        };
        _files[at] = _files[at] with { NotAnalyzedReason = _failures[at] };
    }

    /// <param name="isFinished">False while files are still to be analyzed: a run that is stopped leaves this state behind.</param>
    public AppInventory ToInventory(bool isFinished)
    {
        var pending = isFinished ? [] : _copies.Values.Where(at => _files[at].AnalyzedAs is null && !_failures.ContainsKey(at)).ToHashSet();
        var files = _files.Select((file, at) =>
            file.AnalyzedAs is not null ? file
            : _earlier.TryGetValue(at, out var earlier) ? earlier.IsUnchanged
                ? file with { AnalyzedAs = earlier.Result.Path, FromEarlierRun = true, NotAnalyzedReason = null }
                : earlier.Entry with { FromEarlierRun = true }
            : pending.Contains(at) ? file with { NotAnalyzedReason = AppInventory.NotReachedReason }
            : file).ToList();
        return AppInventoryScanner.Build(_folder, _maxFiles, files) with { IsUnfinished = !isFinished, NotReached = pending.Count };
    }

    private static string Files(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private static string Label(AppFileKind kind, int count) => kind switch
    {
        AppFileKind.Native => $"{count} native",
        AppFileKind.DotNet => $"{count} .NET",
        AppFileKind.ElectronArchive => Files(count, "Electron archive"),
        AppFileKind.Java => Files(count, "Java archive"),
        AppFileKind.Script => Files(count, "script"),
        AppFileKind.Unreadable => $"{count} not opened",
        _ => $"{count} other",
    };
}
