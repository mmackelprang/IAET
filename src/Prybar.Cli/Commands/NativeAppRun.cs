using System.Security.Cryptography;
using Prybar.Core.Models;
using Prybar.Native;
using Prybar.Native.DotNet;
using Prybar.Native.Electron;

namespace Prybar.Cli.Commands;

/// <summary>One <c>prybar native analyze</c> run with <c>--app</c> or <c>--program</c>: lists the files, copies the selected ones and keeps their outcome.</summary>
internal sealed class NativeAppRun
{
    private readonly string _folder;
    private readonly int _maxFiles;
    private readonly List<AppFile> _files;

    /// <summary>Null when the run is about a whole folder.</summary>
    private readonly NativeProgram? _program;

    /// <summary>Copied file to its position in <see cref="_files"/>.</summary>
    private readonly Dictionary<string, int> _copies = new(StringComparer.OrdinalIgnoreCase);

    private NativeAppRun(string folder, int maxFiles, List<AppFile> files, NativeProgram? program) => (_folder, _maxFiles, _files, _program) = (folder, maxFiles, files, program);

    /// <summary>The scripts of an unpacked Electron application, by the position of its <c>package.json</c>.</summary>
    private readonly Dictionary<int, IReadOnlyList<AppFile>> _scripts = [];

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

    /// <summary>The inventory entry that a copy was made from.</summary>
    public AppFile FileOf(string copy) => _files[_copies[copy]];

    /// <summary>The folder in the application that a copy was made from.</summary>
    public string SourceDirectoryOf(string copy) => Path.GetDirectoryName(Path.Combine(_folder, FileOf(copy).Path))!;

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

    public static NativeAppRun Start(string folder, string projectDir, int maxFiles, AppInventory? earlier, IReadOnlyList<NativeBinaryInfo> stored, CancellationToken ct, bool acceptMissing = false, NativeProgram? program = null)
    {
        if (!acceptMissing && NativeProgram.WhyNotInProject(program, earlier, stored) is { } conflict)
            throw new CliException(conflict);
        // The projects folder can lie inside the application folder. It holds copies of these files.
        var scanned = program?.List(projectDir, earlier) ?? AppInventoryScanner.Scan(folder, RealPath(Path.GetDirectoryName(Path.GetFullPath(projectDir))!), ct);
        if (!acceptMissing && WhyNotReplace(folder, scanned, earlier, stored, program is not null) is { } reason)
        {
            throw new CliException($"{reason} Results of an earlier run are stored, and this run would remove them. If the folder is on another computer or drive, check that it is connected. "
                + "If the files are really gone, add --accept-missing. Nothing was analyzed or changed.");
        }
        var (files, selected) = AppInventoryScanner.Select(scanned, maxFiles, CopyNames(earlier));
        var run = new NativeAppRun(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), maxFiles, [.. files], program);

        var destination = Path.GetFullPath(Path.Combine(projectDir, NativeKnowledge.AppBinariesFolder));
        Directory.CreateDirectory(destination);
        var copies = new List<string>();
        foreach (var (file, copyName) in selected)
        {
            ct.ThrowIfCancellationRequested();
            var copy = Path.Combine(destination, copyName);
            run._copies[copy] = run._files.FindIndex(f => f.Path == file.Path);
            try
            {
                if (file.Kind == AppFileKind.ElectronFolder)
                    run.PackScripts(file, copy, ct);
                else
                    File.Copy(Path.Combine(folder, file.Path), copy, overwrite: true);
                // A read-only copy could not be replaced by the next run.
                File.SetAttributes(copy, FileAttributes.Normal);
                copies.Add(copy);
            }
#pragma warning disable CA1031 // One file must not stop the run; the reason is recorded.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                run.RecordFailure(copy, ex);
                run._copyFailures.Add($"{file.Path} could not be copied: {ex.Message}");
            }
        }
        run.Copies = copies.OrderBy(c => new FileInfo(c).Length is var size && size >= LargeFile ? size : 0).ToList();
        if (earlier is not null)
            run.FindUnchanged(earlier, stored, ct);
        run.FindDecompiledPackage(Path.Combine(projectDir, "apk"));
        return run;
    }

    /// <summary>
    /// Says why a folder does not look like the application that was analyzed before, or null. A share that is not
    /// connected is an empty folder, and one whose connection breaks can show only some of its files.
    /// </summary>
    private static string? WhyNotReplace(string folder, IReadOnlyList<AppFile> scanned, AppInventory? earlier, IReadOnlyList<NativeBinaryInfo> stored, bool isProgram)
    {
        if (!stored.Any(b => NativeKnowledge.IsAppCopy(b.Path)))
            return null;
        if (scanned.Count == 0)
            return $"{folder} holds no files.";
        if (scanned.All(f => f.Kind == AppFileKind.Unreadable))
            return $"No file in {folder} could be read.";
        // Another folder is another application, but a program can move.
        if (earlier is null || (!isProgram && !IsFolderOf(folder, earlier)))
            return null;
        // A new version can move its files to another folder.
        var names = scanned.Select(f => Path.GetFileName(f.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var before = earlier.Files.Where(f => f.AnalyzedAs is not null && NativeKnowledge.IsAppCopy(f.AnalyzedAs)).DistinctBy(f => f.AnalyzedAs, StringComparer.OrdinalIgnoreCase).ToList();
        var gone = before.Count(f => !names.Contains(Path.GetFileName(f.Path)) && !IsBelowUnreadableFolder(f.Path, scanned));
        return gone * 2 <= before.Count ? null
            : isProgram ? $"{gone} of the {before.Count} files that were analyzed before are not among those that the program refers to in {folder}."
            : $"{gone} of the {before.Count} files that were analyzed in {folder} are not there any more.";
    }

    private static bool IsFolderOf(string folder, AppInventory inventory) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).Equals(inventory.Folder, AppInventoryScanner.PathComparison);

    private static bool IsBelowUnreadableFolder(string path, IEnumerable<AppFile> files) =>
        files.Any(f => f.NotAnalyzedReason == AppInventoryScanner.FolderNotReadable && path.StartsWith(f.Path + "/", AppInventoryScanner.PathComparison));

    private void PackScripts(AppFile package, string copy, CancellationToken ct)
    {
        var scripts = ElectronFolder.ScriptsOf(_files, package.Path);
        IReadOnlyList<string> left;
        using (var archive = File.Create(copy))
            left = ElectronFolder.Pack(_folder, package.Path, scripts, archive, ct);
        _scripts[_files.FindIndex(f => f.Path == package.Path)] = scripts.Where(s => !left.Contains(s.Path, StringComparer.Ordinal)).ToList();
        foreach (var path in left)
        {
            var at = _files.FindIndex(f => f.Path == path);
            _files[at] = _files[at] with { NotAnalyzedReason = "script of the Electron application that could not be read, or was over the size limit" };
            _unreadScripts.Add(path);
        }
        for (var at = 0; at < _files.Count; at++)
        {
            if (ElectronFolder.IsInPackage(_files[at], package.Path))
                _files[at] = _files[at] with { NotAnalyzedReason = "script of a third-party package (node_modules), not read" };
        }
    }

    private readonly List<string> _unreadScripts = [];

    /// <summary>A project holds one APK. When it is one of these files and is decompiled, <c>prybar apk</c> has read it.</summary>
    private void FindDecompiledPackage(string apkDirectory)
    {
        var copy = new FileInfo(Path.Combine(apkDirectory, "app.apk"));
        var source = Path.Combine(apkDirectory, "decompiled");
        if (!copy.Exists || !Directory.Exists(source) || !Directory.EnumerateFiles(source, "*.java", SearchOption.AllDirectories).Any())
            return;
        for (var at = 0; at < _files.Count; at++)
        {
            if (_files[at].Kind == AppFileKind.Android && _files[at].SizeBytes == copy.Length && HashOf(copy.FullName) is { } sha && HashOf(Path.Combine(_folder, _files[at].Path)) == sha)
                _files[at] = _files[at] with { AnalyzedAs = "apk/app.apk", AnalyzedBy = "prybar apk (jadx)", NotAnalyzedReason = null };
        }
    }

    /// <summary>
    /// Finds the stored results of files whose path and content are the same as in an earlier run. They are used for
    /// every file that this run does not analyze. Everything else from earlier runs is out of date or belongs to
    /// another application.
    /// </summary>
    private void FindUnchanged(AppInventory earlier, IReadOnlyList<NativeBinaryInfo> stored, CancellationToken ct)
    {
        var isSameFolder = IsFolderOf(_folder, earlier);
        foreach (var old in earlier.Files.Where(f => f.AnalyzedAs is not null && NativeKnowledge.IsAppCopy(f.AnalyzedAs)))
        {
            ct.ThrowIfCancellationRequested();
            var at = _files.FindIndex(f => f.Path == old.Path && (AppInventoryScanner.CanBeAnalyzed(f.Kind) || AppInventoryScanner.IsUnreadableNow(f)));
            var result = stored.FirstOrDefault(b => b.Path.Equals(old.AnalyzedAs, StringComparison.OrdinalIgnoreCase));
            if (result is null)
                continue;
            if (at < 0 && isSameFolder && IsBelowUnreadableFolder(old.Path, _files))
            {
                at = _files.Count;
                _files.Add(new AppFile { Path = old.Path, Kind = AppFileKind.Unreadable, NotAnalyzedReason = "its folder could not be read" });
            }
            if (at < 0)
                continue;
            bool? unchanged = ContentHash(_files[at], ct) is { } sha ? sha.Equals(result.Sha256, StringComparison.OrdinalIgnoreCase) : null;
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
        : !isFinished && _copies.ContainsValue(at) ? EarlierRun + " on the same bytes; the last run did not reach this file: it was stopped, or is still going on."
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

    private string? ContentHash(AppFile file, CancellationToken ct) => file.Kind switch
    {
        AppFileKind.Unreadable => null,
        AppFileKind.ElectronFolder => ElectronFolder.Hash(_folder, file.Path, ElectronFolder.ScriptsOf(_files, file.Path), ct),
        _ => HashOf(Path.Combine(_folder, file.Path)),
    };

    /// <summary>Null when the file cannot be read.</summary>
    internal static string? HashOf(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public bool IsEmpty => _files.Count == 0;

    public string Describe()
    {
        if (_program is not null)
            return _program.Describe() + Environment.NewLine + Limit();
        if (IsEmpty)
            return $"Nothing was found: {_folder} holds no files.";
        var kinds = _files.GroupBy(f => f.Kind).OrderBy(g => g.Key).Select(g => Label(g.Key, g.Count()));
        var main = _files.Where(f => f.IsMain).Select(f => f.Path).ToList();
        return $"Found {Files(_files.Count, "file")} in {_folder}: {string.Join(", ", kinds)}." + Environment.NewLine
            + (main.Count == 0 ? "No main program found." : $"Main programs: {string.Join(", ", main.Take(5))}{(main.Count > 5 ? $" and {main.Count - 5} more" : string.Empty)}. {AppInventoryScanner.MainSelection}")
            + Environment.NewLine + Limit();
    }

    private string Limit() => $"Analyzing {DescribeSelected()} (limit {_maxFiles}{(Copies.Any(c => FileOf(c).Kind != AppFileKind.Native) ? " of each kind" : string.Empty)}, set with --max-files).";

    private string DescribeSelected()
    {
        var groups = Copies.GroupBy(c => FileOf(c).Kind).OrderBy(g => g.Key).Select(g => g.Key switch
        {
            AppFileKind.DotNet => Files(g.Count(), ".NET file"),
            AppFileKind.ElectronArchive => Files(g.Count(), "Electron archive"),
            AppFileKind.ElectronFolder => Files(g.Count(), "unpacked Electron application"),
            _ => Files(g.Count(), "native file"),
        }).ToList();
        return groups.Count == 0 ? Files(0, "native file") : string.Join(", ", groups);
    }

    public void RecordResult(string copy, string analyzedAs, string analyzedBy) =>
        _files[_copies[copy]] = _files[_copies[copy]] with { AnalyzedAs = analyzedAs, AnalyzedBy = analyzedBy, NotAnalyzedReason = null };

    /// <summary>
    /// Questions about the files that nothing read, for the kinds of code that have an analyzer. Native files are left
    /// out: their analysis raises its own.
    /// </summary>
    public IReadOnlyList<ResidualUnknown> Unknowns(string project)
    {
        var unknowns = new List<ResidualUnknown>();
        for (var at = 0; at < _files.Count; at++)
        {
            var file = _files[at];
            if (file.Kind == AppFileKind.Android && file.AnalyzedAs is null)
            {
                Add($"android-{file.Path}", file.Path, $"What does the Android application {file.Path} do? It was not read here.",
                    $"Run `prybar apk decompile --project {project} --apk <file>`, then `prybar apk analyze --project {project}`. A project holds one APK, so use a project of its own for each. This needs jadx; `prybar doctor` says whether it is installed.");
            }
            else if (file.Kind is AppFileKind.DotNet or AppFileKind.ElectronArchive && file.NotAnalyzedReason?.StartsWith(AppInventoryScanner.TooLarge, StringComparison.Ordinal) == true)
            {
                Add($"not-analyzed-{file.Path}", file.Path, $"What does {file.Path} do? It was not read: {file.NotAnalyzedReason}.", "Open the file with another tool, and say in the report that Prybar did not read it.");
            }
            else if (file.NotAnalyzedReason == AppFileClassifier.DamagedArchiveReason)
            {
                Add($"not-analyzed-{file.Path}", file.Path, $"What does the JavaScript in {file.Path} do? It was not read: the file {file.NotAnalyzedReason}.", "Get an undamaged copy of the application and run the same `prybar native analyze` command again.");
            }
            else if (file.Kind != AppFileKind.Native && _failures.TryGetValue(at, out var reason))
            {
                Add($"not-analyzed-{file.Path}", file.Path, $"What does {file.Path} do? It was not read: {reason}.", "Close programs that use the file and run the same `prybar native analyze` command again.");
            }
        }
        foreach (var (id, context, question, action) in _program?.Questions() ?? [])
            Add(id, context, question, action);
        var over = _files.Count(f => f.Kind is AppFileKind.DotNet or AppFileKind.ElectronArchive && f.NotAnalyzedReason?.StartsWith(AppInventoryScanner.OverLimit, StringComparison.Ordinal) == true);
        if (over > 0)
            Add("over-max-files", "--max-files", $"What do {over} more .NET files or Electron archives do? They were over the limit of {_maxFiles} files of each kind.", "Run the same `prybar native analyze` command again with a higher --max-files, if they belong to the application itself.");
        if (_unreadScripts.Count > 0)
            Add("electron-scripts", "scripts", $"What do {_unreadScripts.Count} scripts of the unpacked Electron application do? They could not be read, or were over the size limit.", "The files are in `knowledge/app-inventory.json`. Read them in the installed application.");
        return unknowns;

        void Add(string id, string context, string question, string action) => unknowns.Add(new ResidualUnknown
        {
            Id = id,
            Question = question,
            Source = NativeKnowledge.InventorySource,
            Context = NativeKnowledge.InventoryContext + context,
            SuggestedAction = action,
        });
    }

    /// <summary>One line per file with code: what read it, or why nothing did.</summary>
    public static IEnumerable<string> DescribeAnalyzers(AppInventory inventory)
    {
        const int MaxShown = 40;
        var code = inventory.Files.Where(f => f.Kind is not (AppFileKind.Other or AppFileKind.Unreadable)).ToList();
        foreach (var file in code.Take(MaxShown))
        {
            var how = file.AnalyzedAs is null ? $"not read: {file.NotAnalyzedReason}" : $"{file.AnalyzedBy ?? "unknown analyzer"}{(file.FromEarlierRun ? " (earlier run)" : string.Empty)}";
            yield return $"{file.Path} [{KindName(file)}] -> {how}";
        }
        if (code.Count > MaxShown)
            yield return $"... and {code.Count - MaxShown} more in knowledge/{NativeKnowledge.InventoryFile}";
    }

    private static string KindName(AppFile file) => file.Kind switch
    {
        AppFileKind.Native => file.IsDotNetBundle ? "native with .NET inside" : "native",
        AppFileKind.DotNet => ".NET",
        AppFileKind.ElectronArchive or AppFileKind.ElectronFolder => "Electron",
        AppFileKind.Android => "Android",
        AppFileKind.Java => "Java",
        _ => "script",
    };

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
                ? file with { AnalyzedAs = earlier.Result.Path, AnalyzedBy = earlier.Entry.AnalyzedBy ?? AppFileAnalyzer.AnalyzerOf(earlier.Result), FromEarlierRun = true, NotAnalyzedReason = null }
                : earlier.Entry with { FromEarlierRun = true }
            : pending.Contains(at) ? file with { NotAnalyzedReason = AppInventory.NotReachedReason }
            : file).ToList();
        // The scripts were read together with the package.json that stands for the folder.
        foreach (var (package, scripts) in _scripts)
        {
            var paths = scripts.Select(s => s.Path).ToHashSet(StringComparer.Ordinal);
            for (var at = 0; at < files.Count; at++)
            {
                if (at != package && paths.Contains(files[at].Path))
                    files[at] = files[at] with { AnalyzedAs = files[package].AnalyzedAs, AnalyzedBy = files[package].AnalyzedBy, FromEarlierRun = files[package].FromEarlierRun, NotAnalyzedReason = files[package].NotAnalyzedReason };
            }
        }
        var inventory = AppInventoryScanner.Build(_folder, _maxFiles, files) with { IsUnfinished = !isFinished, NotReached = pending.Count };
        return _program?.Complete(inventory) ?? inventory;
    }

    private static string Files(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private static string Label(AppFileKind kind, int count) => kind switch
    {
        AppFileKind.Native => $"{count} native",
        AppFileKind.DotNet => $"{count} .NET",
        AppFileKind.ElectronArchive => Files(count, "Electron archive"),
        AppFileKind.ElectronFolder => Files(count, "unpacked Electron application"),
        AppFileKind.Android => Files(count, "Android package"),
        AppFileKind.Java => Files(count, "Java archive"),
        AppFileKind.Script => Files(count, "script"),
        AppFileKind.Unreadable => $"{count} not opened",
        _ => $"{count} other",
    };
}
