namespace Prybar.Native.DotNet;

/// <summary>
/// Finds the command line of ILSpy. Resolution order: explicit path, <c>PRYBAR_ILSPY_PATH</c> (file or folder), then PATH.
/// It is bring-your-own: Prybar never downloads or installs it.
/// </summary>
public static class IlspyLocator
{
    public const string EnvironmentVariable = "PRYBAR_ILSPY_PATH";

    public const string InstallHint = "Install it with 'dotnet tool install --global ilspycmd', or name an existing copy with --ilspy-path or " + EnvironmentVariable;

    private static readonly OptionalTool Tool = new("ilspycmd", EnvironmentVariable);

    /// <summary>A warning when the environment variable is set but names no ilspycmd, so that another copy is used; else null.</summary>
    public static string? EnvironmentWarning(Func<string, string?>? getEnv = null) => Tool.EnvironmentWarning(getEnv);

    /// <summary>
    /// Returns the full path of ilspycmd, or null when it cannot be found. A <c>.cmd</c> or <c>.bat</c> file is not used,
    /// because Windows would read the names of analyzed files in its arguments as commands.
    /// </summary>
    public static string? Find(string? explicitPath = null, Func<string, string?>? getEnv = null, string? pathVariable = null) =>
        Tool.Find(explicitPath, getEnv, pathVariable) is { } path && Path.GetExtension(path).ToUpperInvariant() is not (".CMD" or ".BAT") ? path : null;
}
