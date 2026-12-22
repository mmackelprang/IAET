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

    public static NativeAppRun Start(string folder, string projectDir, int maxFiles, CancellationToken ct)
    {
        // The projects folder can lie inside the application folder. It holds copies of these files.
        var scanned = AppInventoryScanner.Scan(folder, Path.GetDirectoryName(Path.GetFullPath(projectDir)), ct);
        var (files, selected) = AppInventoryScanner.Select(scanned, maxFiles);
        var run = new NativeAppRun(folder, maxFiles, [.. files]);

        // Apart from the --binary copies, which can have the same names.
        var destination = Path.Combine(projectDir, "native", "binaries", "app");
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

    public string Describe()
    {
        var kinds = _files.GroupBy(f => f.Kind).OrderBy(g => g.Key).Select(g => $"{g.Count()} {Label(g.Key)}");
        var main = _files.Where(f => f.IsMain).Select(f => f.Path).ToList();
        return $"Found {_files.Count} files in {_folder}: {string.Join(", ", kinds)}." + Environment.NewLine
            + (main.Count == 0 ? "No main program found." : $"Main programs: {string.Join(", ", main.Take(5))}{(main.Count > 5 ? $" and {main.Count - 5} more" : string.Empty)}. {AppInventoryScanner.MainSelection}")
            + Environment.NewLine + $"Analyzing {Copies.Count} native files (limit {_maxFiles}, set with --max-files).";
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

    private static string Label(AppFileKind kind) => kind switch
    {
        AppFileKind.Native => "native",
        AppFileKind.DotNet => ".NET",
        AppFileKind.ElectronArchive => "Electron archive",
        AppFileKind.Unreadable => "not opened",
        _ => "other",
    };
}
