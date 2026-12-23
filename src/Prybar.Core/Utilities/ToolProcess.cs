using System.ComponentModel;
using System.Diagnostics;

namespace Prybar.Core.Utilities;

/// <summary>Exit code and captured output of an external tool.</summary>
public sealed record ToolProcessResult(int ExitCode, string StandardOutput, string StandardError)
{
    public string Log => StandardOutput + StandardError;
}

/// <summary>Runs an external command-line tool to completion without a console.</summary>
public static class ToolProcess
{
    /// <summary>
    /// Starts <paramref name="tool"/> (a name on PATH or an explicit path) and captures its output.
    /// Cancelling kills the tool and everything it started.
    /// </summary>
    /// <exception cref="InvalidOperationException">The tool was not found or could not be started.</exception>
    public static async Task<ToolProcessResult> RunAsync(string tool, string arguments, CancellationToken ct = default)
    {
        var executable = ToolLocator.Resolve(tool)
            ?? throw new InvalidOperationException($"{tool} was not found.");

        using var proc = Start(tool, new ProcessStartInfo(executable, arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        });

        // Some launchers (apktool.bat) end with `pause`; end-of-input releases it instead of hanging.
        proc.StandardInput.Close();

        // Read both pipes while the tool runs, or a chatty tool fills one and blocks.
        var stdout = proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            return new ToolProcessResult(proc.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Launchers start a child (cmd, then java), so the whole tree has to go.
            try { proc.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* already exited */ }
            throw;
        }
    }

    private static Process Start(string tool, ProcessStartInfo startInfo)
    {
        try
        {
            return Process.Start(startInfo) ?? throw new InvalidOperationException($"{tool} could not be started.");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"{tool} was not found or could not be started: {ex.Message}", ex);
        }
    }
}
