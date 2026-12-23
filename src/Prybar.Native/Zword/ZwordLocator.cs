using Prybar.Core.Utilities;

namespace Prybar.Native.Zword;

/// <summary>
/// Finds the zword executable. Resolution order: explicit path, <c>PRYBAR_ZWORD_PATH</c> (file or folder; its former name <c>IAET_ZWORD_PATH</c> works too),
/// then PATH. Zword is bring-your-own: Prybar never downloads or installs it.
/// </summary>
public static class ZwordLocator
{
    public const string EnvironmentVariable = "PRYBAR_ZWORD_PATH";

    /// <summary>A warning when the environment variable is set but names no zword, so that another copy is used; else null.</summary>
    public static string? EnvironmentWarning(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        return StoredNames.FindSetting(EnvironmentVariable, getEnv) is not { } name || getEnv(name) is not { } value || ResolveExecutable(value) is not null
            ? null
            : $"{name} is set to '{value}', but there is no zword there, so PATH is searched instead.";
    }

    /// <summary>Returns the full path of the zword executable, or null when it cannot be found.</summary>
    public static string? Find(string? explicitPath = null, Func<string, string?>? getEnv = null, string? pathVariable = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;

        // An explicit path that does not resolve is reported as missing, never replaced by another copy.
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return ResolveExecutable(explicitPath);

        if (StoredNames.FindSetting(EnvironmentVariable, getEnv) is { } name && getEnv(name) is { } fromEnv && ResolveExecutable(fromEnv) is { } configured)
            return configured;

        if (pathVariable is null && OperatingSystem.IsWindows())
        {
            var resolved = ToolLocator.Resolve("zword");
            return resolved is not null && Path.IsPathFullyQualified(resolved) && File.Exists(resolved) ? resolved : null;
        }

        return (pathVariable ?? getEnv("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(Path.IsPathFullyQualified)
            .Select(ResolveInDirectory)
            .FirstOrDefault(p => p is not null);
    }

    /// <summary>Accepts the executable itself or the folder that contains it.</summary>
    public static string? ResolveExecutable(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return File.Exists(path) ? Path.GetFullPath(path) : ResolveInDirectory(path);
    }

    private static string? ResolveInDirectory(string directory)
    {
        var candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? "zword.exe" : "zword");
        return File.Exists(candidate) ? Path.GetFullPath(candidate) : null;
    }
}
