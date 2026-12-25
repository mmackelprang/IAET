namespace Prybar.Native.Tests.Ghidra;

/// <summary>
/// Stands in for Ghidra's analyzeHeadless: records its arguments, then writes an empty export or fails
/// and waits for a key press, as the real launcher does on Windows.
/// </summary>
internal sealed class FakeGhidra : IDisposable
{
    private const string Error = "ERROR Abort due to Headless analyzer error: the project folder is not permitted (HeadlessAnalyzer)";

    public FakeGhidra(bool succeeds)
    {
        Root = Directory.CreateTempSubdirectory("prybar-fake-ghidra-").FullName;
        Launcher = Path.Combine(Root, OperatingSystem.IsWindows() ? "analyzeHeadless.bat" : "analyzeHeadless");
        var script = OperatingSystem.IsWindows()
            ? $"""
              @echo off
              :next
              if "%~1"=="" goto done
              >>"%~dp0args.txt" echo %~1
              if "%~1"=="PrybarGhidraExport.java" set "OUT=%~2"
              shift /1
              goto next
              :done
              {(succeeds
                  ? "echo {\"scriptVersion\":\"2\"}>\"%OUT%\"\nexit /b 0"
                  : $"echo {Error}\npause\nexit /b 1")}
              """
            : $"""
              #!/bin/sh
              printf '%s\n' "$@" > "$(dirname "$0")/args.txt"
              while [ $# -gt 0 ]; do [ "$1" = PrybarGhidraExport.java ] && out="$2"; shift; done
              {(succeeds
                  ? "echo '{\"scriptVersion\":\"2\"}' > \"$out\"; exit 0"
                  : $"echo '{Error}'; read -r key; exit 1")}
              """;
        File.WriteAllText(Launcher, OperatingSystem.IsWindows() ? script.ReplaceLineEndings("\r\n") : script.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public string Root { get; }

    public string Launcher { get; }

    public string[] Arguments() => File.ReadAllLines(Path.Combine(Root, "args.txt"));

    public string AddProgram(string name)
    {
        var path = Path.Combine(Root, name);
        File.WriteAllBytes(path, [0x4D, 0x5A]);
        return path;
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
