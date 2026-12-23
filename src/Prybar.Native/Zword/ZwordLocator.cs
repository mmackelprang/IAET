namespace Prybar.Native.Zword;

/// <summary>
/// Finds the zword executable. Resolution order: explicit path, <c>PRYBAR_ZWORD_PATH</c> (file or folder; its former name <c>IAET_ZWORD_PATH</c> works too),
/// then PATH. Zword is bring-your-own: Prybar never downloads or installs it.
/// </summary>
public static class ZwordLocator
{
    public const string EnvironmentVariable = "PRYBAR_ZWORD_PATH";

    private static readonly OptionalTool Tool = new("zword", EnvironmentVariable);

    /// <summary>A warning when the environment variable is set but names no zword, so that another copy is used; else null.</summary>
    public static string? EnvironmentWarning(Func<string, string?>? getEnv = null) => Tool.EnvironmentWarning(getEnv);

    /// <summary>Returns the full path of the zword executable, or null when it cannot be found.</summary>
    public static string? Find(string? explicitPath = null, Func<string, string?>? getEnv = null, string? pathVariable = null) => Tool.Find(explicitPath, getEnv, pathVariable);

    /// <summary>Accepts the executable itself or the folder that contains it.</summary>
    public static string? ResolveExecutable(string path) => Tool.ResolveExecutable(path);
}
