using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Prybar.Native.Zword;

/// <summary>Output of one zword process. <see cref="Failure"/> is set when it could not start or ran out of time.</summary>
public sealed record ZwordRunResult(int ExitCode, string Stdout, string Stderr, string? Failure = null);

/// <summary>Runs one zword command. An interface so the adapter can be tested without zword installed.</summary>
public interface IZwordRunner
{
    string ExecutablePath { get; }

    Task<ZwordRunResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default);
}

/// <summary>Starts the zword CLI, drains both pipes, and kills the process tree on timeout or cancellation.</summary>
public sealed class ZwordRunner(string executablePath) : IZwordRunner
{
    /// <summary>Part of <see cref="ZwordRunResult.Failure"/> when the time limit was the reason.</summary>
    public const string TimedOut = "and was terminated";

    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(5);

    public string ExecutablePath { get; } = executablePath;

    public async Task<ZwordRunResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default)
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
        foreach (var a in arguments)
            psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Win32Exception ex)
        {
            return new ZwordRunResult(-1, string.Empty, string.Empty, $"zword could not be started: {ex.Message}");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            proc.StandardInput.Close();
            var stdout = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderr = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return new ZwordRunResult(proc.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* already exited */ }
            catch (Win32Exception) { /* exiting or access denied; nothing more to do */ }

            // Its files can only be deleted once it is really gone.
            try { await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(ExitGrace, CancellationToken.None).ConfigureAwait(false); }
            catch (TimeoutException) { /* a later run cleans up */ }

            ct.ThrowIfCancellationRequested();
            return new ZwordRunResult(-1, string.Empty, string.Empty,
                string.Create(CultureInfo.InvariantCulture, $"zword {arguments[0]} exceeded {timeout.TotalMinutes:0.##} minutes {TimedOut}"));
        }
    }
}
