using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;

namespace Prybar.Native.Ghidra;

public sealed record GhidraRunOptions
{
    public bool Decompile { get; init; }
    public int MaxFunctions { get; init; } = 2000;
    public int MaxPseudocodeChars { get; init; } = 20_000;

    /// <summary>Per-file analysis timeout passed to Ghidra (<c>-analysisTimeoutPerFile</c>), in seconds.</summary>
    public int AnalysisTimeoutSeconds { get; init; } = 600;

    /// <summary>Overall wall-clock budget for the headless process.</summary>
    public TimeSpan ProcessTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Optional Ghidra language id (e.g. <c>ARM:LE:32:v8</c>) when auto-detection picks the wrong processor.</summary>
    public string? LanguageId { get; init; }

    public string ParameterKey() => string.Create(CultureInfo.InvariantCulture,
        $"decompile={Decompile};maxFunctions={MaxFunctions};maxPseudocodeChars={MaxPseudocodeChars};lang={LanguageId}");
}

public sealed record GhidraRunResult
{
    public required bool Success { get; init; }
    public required string OutputJsonPath { get; init; }
    public long DurationMs { get; init; }
    public string? ErrorMessage { get; init; }
    public string? LogExcerpt { get; init; }
}

/// <summary>
/// Drives Ghidra's headless analyzer against one binary and collects the JSON written by the
/// packaged <c>PrybarGhidraExport.java</c> post-script. Ghidra works on a copy in a temporary folder, which is
/// deleted afterwards, and every path it gets lies in that folder. Two reasons: it refuses a project below a
/// folder that starts with a dot, such as <c>.prybar-projects</c>, and on Windows its launcher is a batch file,
/// where a name with <c>&amp;</c> could run as a command.
/// </summary>
public sealed class GhidraHeadlessRunner(string analyzeHeadlessPath)
{
    public const string ScriptFileName = "PrybarGhidraExport.java";
    public const string ScriptVersion = "2";
    public const string LogFileName = "ghidra.log";
    private const int MaxReasonChars = 300;
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(5);
    private static readonly SearchValues<char> LauncherCharacters = SearchValues.Create("&|<>^%!\"");
    private const string ResourceName = "Prybar.Native.Ghidra.PrybarGhidraExport.java";

    public string AnalyzeHeadlessPath { get; } = analyzeHeadlessPath;

    public static IReadOnlyList<string> BuildArguments(string projectDir, string projectName, string binaryPath, string scriptDir, string outputJson, GhidraRunOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var args = new List<string>
        {
            projectDir,
            projectName,
            "-import", binaryPath,
            "-deleteProject",
            "-analysisTimeoutPerFile", options.AnalysisTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
            "-scriptPath", scriptDir,
            "-postScript", ScriptFileName,
            outputJson,
            string.Create(CultureInfo.InvariantCulture, $"decompile:{(options.Decompile ? "true" : "false")}"),
            string.Create(CultureInfo.InvariantCulture, $"maxFunctions:{options.MaxFunctions}"),
            string.Create(CultureInfo.InvariantCulture, $"maxPseudocodeChars:{options.MaxPseudocodeChars}"),
        };
        if (!string.IsNullOrWhiteSpace(options.LanguageId))
        {
            args.Add("-processor");
            args.Add(options.LanguageId);
        }
        return args;
    }

    /// <summary>Writes the embedded post-script into <paramref name="scriptDir"/> and returns its path.</summary>
    public static async Task<string> MaterializeScriptAsync(string scriptDir, CancellationToken ct = default)
    {
        Directory.CreateDirectory(scriptDir);
        var target = Path.Combine(scriptDir, ScriptFileName);
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{ResourceName}' not found.");
        await using (stream.ConfigureAwait(false))
        {
            var file = File.Create(target);
            await using (file.ConfigureAwait(false))
            {
                await stream.CopyToAsync(file, ct).ConfigureAwait(false);
            }
        }
        return target;
    }

    /// <summary>Whether Ghidra accepts a project in this folder and its launcher can be given the path.</summary>
    internal static bool IsUsableFolder(string folder) =>
        !folder.AsSpan().ContainsAny(LauncherCharacters)
        && !folder.Split('/', '\\').Any(part => part.StartsWith('.'));

    public async Task<GhidraRunResult> RunAsync(string binaryPath, string workDir, GhidraRunOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var sw = Stopwatch.StartNew();

        Directory.CreateDirectory(workDir);
        var outputJson = Path.Combine(workDir, Path.GetFileName(binaryPath) + ".ghidra.json");
        var logPath = Path.Combine(workDir, LogFileName);
        File.Delete(outputJson);
        File.Delete(logPath);

        var scratch = Directory.CreateTempSubdirectory("prybar-ghidra-").FullName;
        try
        {
            if (!IsUsableFolder(scratch))
                return Failed($"Ghidra cannot work in the temporary folder {scratch}: no folder in its path may start with a dot or contain one of & | < > ^ % !. Set {(OperatingSystem.IsWindows() ? "TMP" : "TMPDIR")} to another folder.");

            var projectDir = Path.Combine(scratch, "project");
            var program = Path.Combine(scratch, "program.bin");
            var export = Path.Combine(scratch, "export.json");
            Directory.CreateDirectory(projectDir);
            File.Copy(binaryPath, program);
            await MaterializeScriptAsync(Path.Combine(scratch, "scripts"), ct).ConfigureAwait(false);

            var (exitCode, log) = await RunLauncherAsync(BuildArguments(projectDir, "prybar", program, Path.Combine(scratch, "scripts"), export, options), scratch, options.ProcessTimeout, ct).ConfigureAwait(false);
            if (exitCode is null)
                return Failed($"Ghidra headless run exceeded {options.ProcessTimeout.TotalMinutes:0} minutes and was terminated.");

            if (exitCode == 0 && File.Exists(export))
            {
                File.Move(export, outputJson);
                return new GhidraRunResult { Success = true, OutputJsonPath = outputJson, DurationMs = sw.ElapsedMilliseconds, LogExcerpt = Tail(log, 4000) };
            }

            await File.WriteAllTextAsync(logPath, log, ct).ConfigureAwait(false);
            return Failed($"analyzeHeadless exited with code {exitCode}{(File.Exists(export) ? string.Empty : " and produced no export file")}{Reason(log)}", log);
        }
        finally
        {
            DeleteScratch(scratch);
        }

        GhidraRunResult Failed(string message, string? log = null) => new()
        {
            Success = false,
            OutputJsonPath = outputJson,
            DurationMs = sw.ElapsedMilliseconds,
            ErrorMessage = message,
            LogExcerpt = log is null ? null : Tail(log, 4000),
        };
    }

    /// <summary>Runs the launcher to its end. The exit code is null when the time limit was reached.</summary>
    private async Task<(int? ExitCode, string Log)> RunLauncherAsync(IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(AnalyzeHeadlessPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
        };
        foreach (var a in arguments)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start Ghidra at: {AnalyzeHeadlessPath}");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            // The launcher asks for a Java folder or a key press when something is wrong; nobody can answer.
            proc.StandardInput.Close();
            var stdout = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderr = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return (proc.ExitCode, await stdout.ConfigureAwait(false) + Environment.NewLine + await stderr.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Timeout or caller cancellation: never leave a headless JVM running against the scratch project.
            try { proc.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* already exited */ }
            catch (Win32Exception) { /* exiting or access denied; nothing more to do */ }

            // Its files can only be deleted once it is really gone.
            try { await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(ExitGrace, CancellationToken.None).ConfigureAwait(false); }
            catch (TimeoutException) { /* the folder stays in the temporary files */ }

            ct.ThrowIfCancellationRequested();
            return (null, string.Empty);
        }
    }

    /// <summary>The first line in which Ghidra or its launcher names an error, for the message to the user.</summary>
    private static string Reason(string log)
    {
        var line = log.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("ERROR", StringComparison.Ordinal));
        if (line is null)
            return string.Empty;
        return ": " + (line.Length <= MaxReasonChars ? line : line[..MaxReasonChars] + "...");
    }

    private static void DeleteScratch(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (IOException) { /* still in use; it lies in the temporary files */ }
        catch (UnauthorizedAccessException) { /* the same */ }
    }

    private static string Tail(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[^maxChars..];
}
