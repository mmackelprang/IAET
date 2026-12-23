using Prybar.Core.Utilities;

namespace Prybar.Native;

/// <summary>
/// Finds an optional third-party program. Resolution order: explicit path, setting (file or folder; its former name works
/// too), then PATH. Prybar never downloads or installs it.
/// </summary>
/// <param name="name">Name of the program without extension.</param>
/// <param name="setting">Name of the <c>PRYBAR_</c> environment variable.</param>
internal sealed class OptionalTool(string name, string setting)
{
    /// <summary>A warning when the setting names no such program, so that another copy is used; else null.</summary>
    public string? EnvironmentWarning(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        return StoredNames.FindSetting(setting, getEnv) is not { } used || getEnv(used) is not { } value || ResolveExecutable(value) is not null
            ? null
            : $"{used} is set to '{value}', but there is no {name} there, so PATH is searched instead.";
    }

    /// <summary>Returns the full path of the executable, or null when it cannot be found.</summary>
    public string? Find(string? explicitPath = null, Func<string, string?>? getEnv = null, string? pathVariable = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;

        // An explicit path that does not resolve is reported as missing, never replaced by another copy.
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return ResolveExecutable(explicitPath);

        if (StoredNames.FindSetting(setting, getEnv) is { } used && getEnv(used) is { } fromEnv && ResolveExecutable(fromEnv) is { } configured)
            return configured;

        if (pathVariable is null && OperatingSystem.IsWindows())
        {
            var resolved = ToolLocator.Resolve(name);
            return resolved is not null && Path.IsPathFullyQualified(resolved) && File.Exists(resolved) ? resolved : null;
        }

        return (pathVariable ?? getEnv("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(Path.IsPathFullyQualified)
            .Select(ResolveInDirectory)
            .FirstOrDefault(p => p is not null);
    }

    /// <summary>Accepts the executable itself or the folder that contains it.</summary>
    public string? ResolveExecutable(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return File.Exists(path) ? Path.GetFullPath(path) : ResolveInDirectory(path);
    }

    private string? ResolveInDirectory(string directory)
    {
        var candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name);
        return File.Exists(candidate) ? Path.GetFullPath(candidate) : null;
    }
}
