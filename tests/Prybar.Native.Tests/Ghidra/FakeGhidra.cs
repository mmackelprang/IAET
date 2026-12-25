namespace Prybar.Native.Tests.Ghidra;

/// <summary>
/// Stands in for Ghidra's analyzeHeadless: records its arguments, then writes an export with one function or fails
/// and waits for a key press, as the real launcher does on Windows.
/// </summary>
internal sealed class FakeGhidra : IDisposable
{
    private const string Error = "ERROR Abort due to Headless analyzer error: the project folder is not permitted (HeadlessAnalyzer)";

    private const string Export = """{"scriptVersion":"3","program":{"pdbLoaded":LOADED},"functionCount":1,"functions":[FUNCTION]}""";

    /// <param name="succeeds">Whether it writes an export.</param>
    /// <param name="loadsDebugFile">What the export says about the debug file.</param>
    /// <param name="withDebugFile">What it does when a debug file lies beside the program: "fail", "time out", "hang", or null for the same as without one.</param>
    /// <param name="timesOut">Whether its analysis always reaches the time limit.</param>
    /// <param name="error">What it says when it fails.</param>
    /// <param name="findsFunction">Whether the export has a function.</param>
    public FakeGhidra(bool succeeds, bool loadsDebugFile = false, string? withDebugFile = null, bool timesOut = false, string error = Error, bool findsFunction = true)
    {
        const string timedOut = "ERROR REPORT: Analysis timed out at 600 seconds. Processing not completed for file: program.bin (HeadlessAnalyzer)";
        var export = Export.Replace("LOADED", loadsDebugFile ? "true" : "false", StringComparison.Ordinal)
            .Replace("FUNCTION]", findsFunction ? """{"name":"FUN_1","entry":"0x1000"}]""" : "]", StringComparison.Ordinal);
        Root = Directory.CreateTempSubdirectory("prybar-fake-ghidra-").FullName;
        Launcher = Path.Combine(Root, OperatingSystem.IsWindows() ? "analyzeHeadless.bat" : "analyzeHeadless");
        var script = OperatingSystem.IsWindows()
            ? $"""
              @echo off
              :next
              if "%~1"=="" goto done
              >>"%~dp0args.txt" echo %~1
              if "%~1"=="PrybarGhidraExport.java" set "OUT=%~2"
              if "%~1"=="-import" dir /b "%~dp2">"%~dp0files.txt"
              if "%~1"=="-import" if exist "%~dp2*.pdb" set PDB=1
              shift /1
              goto next
              :done
              >>"%~dp0runs.txt" echo run
              {(withDebugFile switch
              {
                  "fail" => $"if defined PDB echo {Error}\nif defined PDB exit /b 1",
                  "time out" => $"if defined PDB echo {timedOut}",
                  "hang" => "if defined PDB ping -n 60 127.0.0.1 >nul",
                  _ => string.Empty,
              })}
              {(timesOut ? $"echo {timedOut}" : string.Empty)}
              {(succeeds
                  ? $"echo {export}>\"%OUT%\"\nexit /b 0"
                  : $"echo {error}\npause\nexit /b 1")}
              """
            : $"""
              #!/bin/sh
              printf '%s\n' "$@" > "$(dirname "$0")/args.txt"
              while [ $# -gt 0 ]; do
                [ "$1" = PrybarGhidraExport.java ] && out="$2"
                [ "$1" = -import ] && ls "$(dirname "$2")" > "$(dirname "$0")/files.txt"
                shift
              done
              echo run >> "$(dirname "$0")/runs.txt"
              grep -q 'pdb$' "$(dirname "$0")/files.txt" && {(withDebugFile switch
              {
                  "fail" => $"{{ echo '{Error}'; exit 1; }}",
                  "time out" => $"echo '{timedOut}'",
                  "hang" => "sleep 60",
                  _ => "true",
              })}
              {(timesOut ? $"echo '{timedOut}'" : string.Empty)}
              {(succeeds
                  ? $"echo '{export}' > \"$out\"; exit 0"
                  : $"echo \"{error}\"; read -r key; exit 1")}
              """;
        File.WriteAllText(Launcher, OperatingSystem.IsWindows() ? script.ReplaceLineEndings("\r\n") : script.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public string Root { get; }

    public string Launcher { get; }

    public string[] Arguments() => File.ReadAllLines(Path.Combine(Root, "args.txt"));

    public bool WasStarted => File.Exists(Path.Combine(Root, "args.txt"));

    public int Runs => File.Exists(Path.Combine(Root, "runs.txt")) ? File.ReadAllLines(Path.Combine(Root, "runs.txt")).Length : 0;

    /// <summary>What lay in the folder of the program while the launcher ran.</summary>
    public string[] FilesBesideProgram() => File.ReadAllLines(Path.Combine(Root, "files.txt"));

    public string AddProgram(string name)
    {
        var path = Path.Combine(Root, name);
        File.WriteAllBytes(path, [0x4D, 0x5A]);
        return path;
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
