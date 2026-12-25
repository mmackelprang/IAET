using Prybar.Native.Ghidra;
using Prybar.Native.Zword;

namespace Prybar.Native;

/// <summary>
/// Decides which decompiler engines a run may use. An engine the user named (by <c>--engine</c> or <c>--zword-path</c>)
/// that cannot be found is an <see cref="Error"/>; it is never replaced by the other one.
/// </summary>
public sealed record NativeEngineSelection
{
    public IZwordRunner? Zword { get; private init; }

    /// <summary>Ghidra launcher. When <see cref="Zword"/> is also set, <see cref="EngineRun"/> decides per file which one comes first.</summary>
    public string? GhidraLauncher { get; private init; }

    /// <summary>Name of the engine that was asked for and not found.</summary>
    public string? MissingEngine { get; private init; }
    public string? Error { get; private init; }

    public static NativeEngineSelection Select(NativeAnalysisOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Engine == NativeEngine.None)
            return new NativeEngineSelection();

        IZwordRunner? zword = null;
        if (options.Engine != NativeEngine.Ghidra)
        {
            zword = options.ZwordRunner ?? (ZwordLocator.Find(options.ZwordPath) is { } path ? new ZwordRunner(path) : null);
            if (zword is null && (options.Engine == NativeEngine.Zword || !string.IsNullOrWhiteSpace(options.ZwordPath)))
            {
                return new NativeEngineSelection
                {
                    MissingEngine = "zword",
                    Error = $"zword not available{At(options.ZwordPath)}. Put zword {ZwordClient.TestedVersion} on PATH, set {ZwordLocator.EnvironmentVariable} or pass --zword-path.",
                };
            }
        }

        var launcher = options.UseGhidra && options.Engine != NativeEngine.Zword ? GhidraLocator.FindAnalyzeHeadless(options.GhidraPath) : null;
        if (launcher is null && options.Engine == NativeEngine.Ghidra)
        {
            return new NativeEngineSelection
            {
                MissingEngine = "ghidra",
                Error = $"Ghidra not available{At(options.GhidraPath)}. Install Ghidra and set GHIDRA_INSTALL_DIR or pass --ghidra-path.",
            };
        }
        return new NativeEngineSelection { Zword = zword, GhidraLauncher = launcher };
    }

    private static string At(string? path) => string.IsNullOrWhiteSpace(path) ? string.Empty : $" at '{path}'";
}
