using System.Diagnostics;
using Prybar.Core.Utilities;

namespace Prybar.Android.Decompilation;

public sealed class ApktoolRunner(string apktoolPath = "apktool")
{
    public static string BuildArguments(string apkPath, string outputDir)
    {
        return $"d -o \"{outputDir}\" -f \"{apkPath}\"";
    }

    public async Task<DecompileResult> RunAsync(string apkPath, string outputDir, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        await ToolProcess.RunAsync(apktoolPath, "--version", ct).ConfigureAwait(false);

        Directory.CreateDirectory(outputDir);
        var run = await ToolProcess.RunAsync(apktoolPath, BuildArguments(apkPath, outputDir), ct).ConfigureAwait(false);
        sw.Stop();

        return new DecompileResult
        {
            Success = run.ExitCode == 0,
            OutputDirectory = outputDir,
            Tool = "apktool",
            DurationMs = sw.ElapsedMilliseconds,
            ErrorMessage = run.ExitCode != 0 ? run.Log : null,
        };
    }
}
