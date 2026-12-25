namespace Prybar.Native.Tests.Ghidra;

/// <summary>
/// Stands in for Ghidra's analyzeHeadless: records its arguments, then writes an export with one function or fails
/// and waits for a key press, as the real launcher does on Windows.
/// </summary>
internal sealed class FakeGhidra : IDisposable
{
    private const string Error = "ERROR Abort due to Headless analyzer error: the project folder is not permitted (HeadlessAnalyzer)";

    private const string Export = """{"scriptVersion":"3","program":{"pdbLoaded":LOADED},"functionCount":1,"functions":[{"name":"FUN_1","entry":"0x1000"}]}""";

    public FakeGhidra(bool succeeds, bool loadsDebugFile = false)
    {
        var export = Export.Replace("LOADED", loadsDebugFile ? "true" : "false", StringComparison.Ordinal);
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
              shift /1
              goto next
              :done
              {(succeeds
                  ? $"echo {export}>\"%OUT%\"\nexit /b 0"
                  : $"echo {Error}\npause\nexit /b 1")}
              """
            : $"""
              #!/bin/sh
              printf '%s\n' "$@" > "$(dirname "$0")/args.txt"
              while [ $# -gt 0 ]; do
                [ "$1" = PrybarGhidraExport.java ] && out="$2"
                [ "$1" = -import ] && ls "$(dirname "$2")" > "$(dirname "$0")/files.txt"
                shift
              done
              {(succeeds
                  ? $"echo '{export}' > \"$out\"; exit 0"
                  : $"echo '{Error}'; read -r key; exit 1")}
              """;
        File.WriteAllText(Launcher, OperatingSystem.IsWindows() ? script.ReplaceLineEndings("\r\n") : script.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public string Root { get; }

    public string Launcher { get; }

    public string[] Arguments() => File.ReadAllLines(Path.Combine(Root, "args.txt"));

    public bool WasStarted => File.Exists(Path.Combine(Root, "args.txt"));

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
