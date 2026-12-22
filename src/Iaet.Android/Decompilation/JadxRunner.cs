using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Iaet.Core.Utilities;

namespace Iaet.Android.Decompilation;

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
        var executable = ToolLocator.Resolve(jadxPath);

        await RunProcessAsync(executable, "--version", ct).ConfigureAwait(false);

        Directory.CreateDirectory(outputDir);
        // Allow for file systems that store coarse timestamps.
        var startedAt = DateTime.UtcNow.AddSeconds(-2);

        var (exitCode, log) = await RunProcessAsync(executable, BuildArguments(apkPath, outputDir), ct).ConfigureAwait(false);
        sw.Stop();

        return BuildResult(exitCode, log, outputDir, CountJavaFilesWrittenSince(outputDir, startedAt), sw.ElapsedMilliseconds);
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
            Warning = success && exitCode != 0
                ? string.Create(CultureInfo.InvariantCulture, $"jadx exited with code {exitCode}: some methods could not be decompiled, so the source is incomplete. {LastLine(tail)}")
                : null,
            ErrorMessage = success
                ? null
                : string.Create(CultureInfo.InvariantCulture, $"jadx exited with code {exitCode} and wrote no Java source. {tail.Trim()}"),
        };
    }

    private static string LastLine(string log) =>
        log.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? string.Empty;

    private static int CountJavaFilesWrittenSince(string dir, DateTime sinceUtc) =>
        new DirectoryInfo(dir).EnumerateFiles("*.java", SearchOption.AllDirectories).Count(f => f.LastWriteTimeUtc >= sinceUtc);

    private async Task<(int ExitCode, string Log)> RunProcessAsync(string executable, string arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(executable, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"jadx not found at: {jadxPath}", ex);
        }

        if (proc is null)
            throw new InvalidOperationException($"jadx not found at: {jadxPath}");

        using (proc)
        {
            // jadx logs progress to stdout; both pipes must be drained or a large APK fills one and hangs.
            var stdout = proc.StandardOutput.ReadToEndAsync(ct);
            var stderr = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            return (proc.ExitCode, await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false));
        }
    }
}
