using System.Security.Cryptography;
using Iaet.Core.Models;
using Iaet.Native;

namespace Iaet.Cli.Commands;

/// <summary>One <c>iaet native analyze --app</c> run: scans the folder, copies the selected files and keeps their outcome.</summary>
internal sealed class NativeAppRun
{
    private readonly string _folder;
    private readonly int _maxFiles;
    private readonly List<AppFile> _files;

    /// <summary>Copied file to its position in <see cref="_files"/>.</summary>
    private readonly Dictionary<string, int> _copies = new(StringComparer.OrdinalIgnoreCase);

    private NativeAppRun(string folder, int maxFiles, List<AppFile> files) => (_folder, _maxFiles, _files) = (folder, maxFiles, files);

    /// <summary>The files to analyze, in order.</summary>
    public IReadOnlyList<string> Copies { get; private set; } = [];

    /// <summary>Follows a link to the folder, so that IAET's own data inside it is recognized.</summary>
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

    public static NativeAppRun Start(string folder, string projectDir, int maxFiles, CancellationToken ct)
    {
        // The projects folder can lie inside the application folder. It holds copies of these files.
        var scanned = AppInventoryScanner.Scan(folder, RealPath(Path.GetDirectoryName(Path.GetFullPath(projectDir))!), ct);
        var (files, selected) = AppInventoryScanner.Select(scanned, maxFiles);
        var run = new NativeAppRun(folder, maxFiles, [.. files]);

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
            }
        }
        run.Copies = copies;
        return run;
    }

    /// <summary>
    /// For a run that only lists: takes over the stored results of files whose path and content are the same as in the
    /// run before, and returns them.
    /// </summary>
    public List<NativeBinaryInfo> KeepUnchanged(AppInventory before, IReadOnlyList<NativeBinaryInfo> stored, CancellationToken ct)
    {
        var kept = new List<NativeBinaryInfo>();
        foreach (var old in before.Files.Where(f => f.AnalyzedAs is not null))
        {
            ct.ThrowIfCancellationRequested();
            var at = _files.FindIndex(f => f.Path == old.Path && f.Kind == AppFileKind.Native);
            var result = stored.FirstOrDefault(b => b.Path.Equals(old.AnalyzedAs, StringComparison.OrdinalIgnoreCase));
            if (at < 0 || result is null || !HasContent(Path.Combine(_folder, old.Path), result.Sha256))
                continue;
            _files[at] = _files[at] with { AnalyzedAs = result.Path, NotAnalyzedReason = null };
            kept.Add(result);
        }
        return kept;
    }

    private static bool HasContent(string path, string sha256)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public string Describe()
    {
        var kinds = _files.GroupBy(f => f.Kind).OrderBy(g => g.Key).Select(g => $"{g.Count()} {Label(g.Key)}");
        var main = _files.Where(f => f.IsMain).Select(f => f.Path).ToList();
        return $"Found {Files(_files.Count, "file")} in {_folder}: {string.Join(", ", kinds)}." + Environment.NewLine
            + (main.Count == 0 ? "No main program found." : $"Main programs: {string.Join(", ", main.Take(5))}{(main.Count > 5 ? $" and {main.Count - 5} more" : string.Empty)}. {AppInventoryScanner.MainSelection}")
            + Environment.NewLine + $"Analyzing {Files(Copies.Count, "native file")} (limit {_maxFiles}, set with --max-files).";
    }

    public void RecordResult(string copy, string analyzedAs) =>
        _files[_copies[copy]] = _files[_copies[copy]] with { AnalyzedAs = analyzedAs, NotAnalyzedReason = null };

    public void RecordFailure(string copy, Exception ex) =>
        _files[_copies[copy]] = _files[_copies[copy]] with
        {
            NotAnalyzedReason = ex switch
            {
                UnauthorizedAccessException => "access denied",
                IOException => "could not be copied or read",
                _ => $"analysis failed ({ex.GetType().Name})",
            },
        };

    public AppInventory ToInventory() => AppInventoryScanner.Build(_folder, _maxFiles, _files);

    private static string Files(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private static string Label(AppFileKind kind) => kind switch
    {
        AppFileKind.Native => "native",
        AppFileKind.DotNet => ".NET",
        AppFileKind.ElectronArchive => "Electron archive",
        AppFileKind.Unreadable => "not opened",
        _ => "other",
    };
}
