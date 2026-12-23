using System.Diagnostics;
using System.Globalization;
using Prybar.Core.Utilities;

namespace Prybar.Android.Decompilation;

public sealed class JadxRunner(string jadxPath = "jadx")
{
    private const int LogTailLength = 2000;

    public static string BuildArguments(string apkPath, string outputDir)
    {
        return $"-d \"{outputDir}\" --no-imports --no-debug-info \"{apkPath}\"";
    }

    public async Task<DecompileResult> RunAsync(string apkPath, string outputDir, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        await ToolProcess.RunAsync(jadxPath, "--version", ct).ConfigureAwait(false);

        // Source left by an earlier run must not make a failed run look successful.
        Directory.CreateDirectory(outputDir);
        var before = JavaFiles(outputDir);
        var run = await ToolProcess.RunAsync(jadxPath, BuildArguments(apkPath, outputDir), ct).ConfigureAwait(false);
        var written = JavaFiles(outputDir).Count(f => !before.TryGetValue(f.Key, out var previous) || previous != f.Value);
        sw.Stop();

        return BuildResult(run.ExitCode, run.Log, outputDir, written, sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// jadx exits non-zero when any method fails to decompile, although every other class was written.
    /// That is normal for real apps, so it counts as success with a warning as long as this run wrote source.
    /// It also exits zero for a file that is not an APK, so a run that wrote nothing is always a failure.
    /// </summary>
    internal static DecompileResult BuildResult(int exitCode, string log, string outputDir, int filesWritten, long durationMs)
    {
        var tail = log.Length > LogTailLength ? log[^LogTailLength..] : log;
        var success = filesWritten > 0;
        return new DecompileResult
        {
            Success = success,
            OutputDirectory = outputDir,
            Tool = "jadx",
            FileCount = filesWritten,
            DurationMs = durationMs,
            Warning = success && exitCode != 0 ? DescribeIncomplete(exitCode, tail) : null,
            ErrorMessage = success
                ? null
                : string.Create(CultureInfo.InvariantCulture, $"jadx exited with code {exitCode} and wrote no Java source. {tail.Trim()}"),
        };
    }

    private static string DescribeIncomplete(int exitCode, string log)
    {
        var last = log.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? string.Empty;
        // Only this summary proves jadx reached the end; without it whole packages may be missing.
        var finished = log.Contains("finished with errors, count:", StringComparison.Ordinal);
        return finished
            ? string.Create(CultureInfo.InvariantCulture, $"jadx exited with code {exitCode}: some methods could not be decompiled, so the source is incomplete. {last}")
            : string.Create(CultureInfo.InvariantCulture, $"jadx exited with code {exitCode} before finishing, so whole packages may be missing. {last}");
    }

    private static Dictionary<string, DateTime> JavaFiles(string dir) =>
        new DirectoryInfo(dir).EnumerateFiles("*.java", SearchOption.AllDirectories).ToDictionary(f => f.FullName, f => f.LastWriteTimeUtc);
}
