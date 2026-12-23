using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Prybar.Native.DotNet;

/// <summary>Output of one ilspycmd process. <see cref="Failure"/> is set when it could not start or broke a limit.</summary>
public sealed record IlspyRunResult(int ExitCode, string Stdout, string Stderr, string? Failure = null);

/// <summary>Runs one ilspycmd command. An interface so that nothing has to be installed for a test.</summary>
public interface IIlspyRunner
{
    string ExecutablePath { get; }

    /// <param name="arguments">The arguments, passed on one by one.</param>
    /// <param name="outputDirectory">The folder that the command fills, whose size is limited; null when it writes no files.</param>
    /// <param name="timeout">The process is killed after this time.</param>
    /// <param name="ct">Kills the process.</param>
    Task<IlspyRunResult> RunAsync(IReadOnlyList<string> arguments, string? outputDirectory, TimeSpan timeout, CancellationToken ct = default);
}

/// <summary>Starts ilspycmd and kills it with everything it started when it is cancelled or breaks a limit.</summary>
public sealed class IlspyRunner(string executablePath) : IIlspyRunner
{
    private const int MaxText = 1024 * 1024;
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(5);

    public string ExecutablePath { get; } = executablePath;

    public long MaxOutputBytes { get; init; } = 1024L * 1024 * 1024;
    public int MaxOutputFiles { get; init; } = 100_000;
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromSeconds(1);

    public async Task<IlspyRunResult> RunAsync(IReadOnlyList<string> arguments, string? outputDirectory, TimeSpan timeout, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var psi = new ProcessStartInfo(ExecutablePath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            return Failed($"ilspycmd could not be started: {ex.Message}");
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(timeout);
        try
        {
            process.StandardInput.Close();
            var stdout = ReadStartAsync(process.StandardOutput, stop.Token);
            var stderr = ReadStartAsync(process.StandardError, stop.Token);
            var exit = process.WaitForExitAsync(stop.Token);
            while (outputDirectory is not null && await Task.WhenAny(exit, Task.Delay(CheckInterval, stop.Token)).ConfigureAwait(false) != exit)
            {
                stop.Token.ThrowIfCancellationRequested();
                if (IsOverLimit(outputDirectory))
                {
                    await KillAsync(process).ConfigureAwait(false);
                    return OverLimit();
                }
            }
            await exit.ConfigureAwait(false);
            var result = new IlspyRunResult(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
            return outputDirectory is not null && IsOverLimit(outputDirectory) ? OverLimit() : result;
        }
        catch (OperationCanceledException)
        {
            await KillAsync(process).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return Failed(string.Create(CultureInfo.InvariantCulture, $"ilspycmd took longer than {timeout.TotalMinutes:0.##} minutes and was stopped (raise --ilspy-timeout)"));
        }
    }

    private static IlspyRunResult Failed(string reason) => new(-1, string.Empty, string.Empty, reason);

    private IlspyRunResult OverLimit() => Failed(string.Create(CultureInfo.InvariantCulture,
        $"ilspycmd wrote more than {MaxOutputBytes / (1024 * 1024)} MB or {MaxOutputFiles} files, so its output was not used"));

    private bool IsOverLimit(string directory)
    {
        if (!Directory.Exists(directory))
            return false;
        long bytes = 0;
        var files = 0;
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                bytes += file.Length;
                if (++files > MaxOutputFiles || bytes > MaxOutputBytes)
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder changes while it is read; the next look counts again.
        }
        return false;
    }

    /// <summary>Keeps the start of the text and reads the rest, or the process would block on a full pipe.</summary>
    private static async Task<string> ReadStartAsync(StreamReader reader, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
            text.Append(buffer, 0, Math.Min(read, MaxText - text.Length));
        return text.ToString();
    }

    private static async Task KillAsync(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { /* already exited */ }
        catch (Win32Exception) { /* exiting or access denied; nothing more to do */ }

        // Its files can only be deleted once it is really gone.
        try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(ExitGrace, CancellationToken.None).ConfigureAwait(false); }
        catch (TimeoutException) { /* a later run cleans up */ }
    }
}
