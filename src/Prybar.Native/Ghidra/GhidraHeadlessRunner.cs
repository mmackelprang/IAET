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

    /// <summary>The program's debug file (PDB). Ghidra gets a copy under the name recorded in the program.</summary>
    public string? DebugFilePath { get; init; }

    /// <summary>The content of the file at <see cref="DebugFilePath"/>, which must be given with it.</summary>
    public string? DebugFileSha256 { get; init; }

    public string ParameterKey() => string.Create(CultureInfo.InvariantCulture,
        $"decompile={Decompile};maxFunctions={MaxFunctions};maxPseudocodeChars={MaxPseudocodeChars};lang={LanguageId}")
        + (DebugFilePath is null ? string.Empty : $";pdb={DebugFileSha256 ?? throw new InvalidOperationException($"{nameof(DebugFileSha256)} is missing.")}");
}

public sealed record GhidraRunResult
{
    public required bool Success { get; init; }

    /// <summary>The JSON that the post-script wrote; null when the run failed.</summary>
    public string? ExportJson { get; init; }

    public long DurationMs { get; init; }
    public string? ErrorMessage { get; init; }

    /// <summary>The debug file could not be copied or was changed in the meantime, so Ghidra was not started.</summary>
    public bool DebugFileFailed { get; init; }

    /// <summary>Ghidra stopped its analysis at <see cref="GhidraRunOptions.AnalysisTimeoutSeconds"/> and exported what it had.</summary>
    public bool AnalysisTimedOut { get; init; }

    /// <summary>The run failed for a reason that another debug file, or none, does not change.</summary>
    public bool CannotWork { get; init; }

    /// <summary>What Ghidra and its launcher wrote; null when they were not started.</summary>
    public string? Log { get; init; }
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
    public const string ScriptVersion = "3";
    public const string LogFileName = "ghidra.log";
    public const string DebugFileLogName = "ghidra-with-debug-file.log";

    /// <summary>The first version with the source file map, which the script needs to compile.</summary>
    internal const string MinVersion = "11.3";
    private const string TooOld = "package ghidra.program.model.sourcemap does not exist";
    private const string TimedOut = "Analysis timed out at ";
    private const int MaxReasonChars = 300;
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(5);
    private const int DeleteAttempts = 5;

    /// <summary>What the launcher says when it finds no Java that this Ghidra can run with.</summary>
    private static readonly string[] NoJava = ["ERROR: The 'java' command could not be found", "ERROR: Failed to find a supported JDK", "ERROR: Unable to prompt user for JDK path"];

    /// <summary>Lines of a stack trace, of <c>java -showversion</c> and of the launcher's <c>pause</c>.</summary>
    private static readonly string[] NoReason = ["at ", "... ", "openjdk ", "java version ", "Java(TM) ", "Java HotSpot(TM) ", "INFO ", "Press any key "];
    private static readonly TimeSpan DeletePause = TimeSpan.FromMilliseconds(200);
    private static readonly SearchValues<char> BatchCharacters = SearchValues.Create("&|<>^%!\"(),;=");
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

    /// <summary>
    /// Whether Ghidra accepts a project in this folder and its launcher can be given the path. On Windows the
    /// launcher is a batch file, and an argument is quoted only when it holds a space, so more characters break it.
    /// </summary>
    internal static bool IsUsableFolder(string folder, bool windows) =>
        !(windows && folder.AsSpan().ContainsAny(BatchCharacters))
        && !folder.Split('/', '\\').Any(part => part.StartsWith('.'));

    public async Task<GhidraRunResult> RunAsync(string binaryPath, string workDir, GhidraRunOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var sw = Stopwatch.StartNew();
        string? scratch = null;
        try
        {
            Directory.CreateDirectory(workDir);
            var logPath = Path.Combine(workDir, LogFileName);
            TryDeleteLog(logPath);

            scratch = Directory.CreateTempSubdirectory("prybar-ghidra-").FullName;
            if (!IsUsableFolder(scratch, OperatingSystem.IsWindows()))
                return Failed(OperatingSystem.IsWindows()
                    ? $"Ghidra cannot work in the temporary folder {scratch}: no folder in its path may start with a dot or contain one of & | < > ^ % ! ( ) , ; =. Set TMP to another folder."
                    : $"Ghidra cannot work in the temporary folder {scratch}: no folder in its path may start with a dot. Set TMPDIR to another folder.");

            var projectDir = Path.Combine(scratch, "project");
            var scriptDir = Path.Combine(scratch, "scripts");
            var program = Path.Combine(scratch, "program.bin");
            var export = Path.Combine(scratch, "export.json");
            Directory.CreateDirectory(projectDir);
            File.Copy(binaryPath, program);
            // A read-only copy could not be deleted on Windows.
            File.SetAttributes(program, FileAttributes.Normal);
            if (options.DebugFilePath is { } debugFile && !await TryCopyDebugFileAsync(debugFile, options.DebugFileSha256, program, ct).ConfigureAwait(false))
                return Failed("The debug file could not be copied.") with { DebugFileFailed = true };
            await MaterializeScriptAsync(scriptDir, ct).ConfigureAwait(false);

            var (exitCode, log) = await RunLauncherAsync(BuildArguments(projectDir, "prybar", program, scriptDir, export, options), scratch, options.ProcessTimeout, ct).ConfigureAwait(false);
            if (exitCode is null)
                return Failed($"Ghidra headless run exceeded {options.ProcessTimeout.TotalMinutes:0} minutes and was terminated.") with { Log = log };

            if (exitCode == 0 && File.Exists(export))
            {
                var json = await File.ReadAllTextAsync(export, ct).ConfigureAwait(false);
                return new GhidraRunResult { Success = true, ExportJson = json, DurationMs = sw.ElapsedMilliseconds, Log = log, AnalysisTimedOut = log.Contains(TimedOut, StringComparison.Ordinal) };
            }

            var message = $"analyzeHeadless exited with code {exitCode}{(File.Exists(export) ? string.Empty : " and produced no export file")}{Reason(log)}";
            await TryWriteLogAsync(logPath, log, ct).ConfigureAwait(false);
            return Failed(message) with { Log = log, CannotWork = CannotWork(log) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            // What the other providers found stays usable, as after any failed run.
            return Failed($"Ghidra could not be run: {ex.Message}");
        }
        finally
        {
            if (scratch is not null)
                await DeleteScratchAsync(scratch).ConfigureAwait(false);
        }

        GhidraRunResult Failed(string message) => new() { Success = false, DurationMs = sw.ElapsedMilliseconds, ErrorMessage = message };
    }

    /// <summary>
    /// Puts the debug file beside the program under the name that the program gives it, where Ghidra finds it. False when
    /// that failed, or when the content is not the one that the result will be stored for.
    /// </summary>
    private static async Task<bool> TryCopyDebugFileAsync(string debugFile, string? sha256, string program, CancellationToken ct)
    {
        if (DebugFiles.NameOf(DebugFiles.RecordedPath(program)) is not { } name)
            return true;
        var copy = Path.Combine(Path.GetDirectoryName(program)!, name);
        try
        {
            return DebugFiles.HasContent(new FileInfo(debugFile)) && await DebugFiles.CopyAsync(debugFile, copy, DebugFiles.MaxBytes, ct).ConfigureAwait(false) is { } copied && copied == sha256;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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

    /// <summary>
    /// The line in which Ghidra, Java or the launcher names an error, for the message to the user. The command
    /// interpreter does not mark its own errors, so without such a line the last one that can be a reason is used.
    /// </summary>
    internal static string Reason(string log)
    {
        if (log.Contains(TooOld, StringComparison.Ordinal))
            return $": this Ghidra is too old, Prybar needs version {MinVersion} or later";
        var lines = log.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var line = lines.FirstOrDefault(l => l.StartsWith("ERROR", StringComparison.Ordinal))
            ?? lines.FirstOrDefault(l => l.StartsWith("Exception in thread", StringComparison.Ordinal))
            ?? lines.LastOrDefault(l => !NoReason.Any(start => l.StartsWith(start, StringComparison.OrdinalIgnoreCase)));
        if (line is null)
            return string.Empty;
        return ": " + (line.Length <= MaxReasonChars ? line : line[..MaxReasonChars] + "...");
    }

    /// <summary>True when this Ghidra is too old or has no Java to run with.</summary>
    internal static bool CannotWork(string log) =>
        log.Contains(TooOld, StringComparison.Ordinal)
        || log.Split('\n').Any(line => NoJava.Any(start => line.StartsWith(start, StringComparison.Ordinal)));

    /// <summary>
    /// Keeps what a run with the debug file wrote, because the run that follows without it removes the log. Replaces
    /// the one of an earlier run.
    /// </summary>
    internal static Task KeepDebugFileLogAsync(string workDir, string? reason, string log, CancellationToken ct) =>
        TryWriteLogAsync(Path.Combine(workDir, DebugFileLogName), reason + Environment.NewLine + Environment.NewLine + log, ct);

    private static void TryDeleteLog(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* open in another program */ }
    }

    private static async Task TryWriteLogAsync(string path, string log, CancellationToken ct)
    {
        try { await File.WriteAllTextAsync(path, log, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the reason in the message matters more */ }
    }

    private static async Task DeleteScratchAsync(string folder)
    {
        for (var attempt = 1; attempt <= DeleteAttempts; attempt++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A Java process that was just stopped can hold it a moment longer.
                if (attempt < DeleteAttempts)
                    await Task.Delay(DeletePause).ConfigureAwait(false);
            }
        }
    }
}
