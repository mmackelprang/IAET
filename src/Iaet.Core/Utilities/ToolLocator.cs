namespace Iaet.Core.Utilities;

/// <summary>
/// Resolves external tool names to something <see cref="System.Diagnostics.Process"/> can start.
/// Without a shell, Windows only finds <c>.exe</c> files by bare name, so tools shipped as
/// <c>.bat</c>/<c>.cmd</c> launchers (jadx, apktool) look missing even when they are on PATH.
/// </summary>
public static class ToolLocator
{
    private static readonly string[] WindowsExtensions = [".exe", ".cmd", ".bat"];

    /// <summary>
    /// Returns the full path of <paramref name="tool"/> on Windows, or <paramref name="tool"/> unchanged when it
    /// already names a path, cannot be found, or the platform resolves bare names itself.
    /// </summary>
    public static string Resolve(string tool) =>
        OperatingSystem.IsWindows() ? ResolveWindows(tool, Environment.GetEnvironmentVariable("PATH")) : tool;

    internal static string ResolveWindows(string tool, string? pathVariable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);

        if (tool.Contains('/', StringComparison.Ordinal) || tool.Contains('\\', StringComparison.Ordinal) || string.IsNullOrEmpty(pathVariable))
            return tool;

        // An extensionless match is a Unix shell script that CreateProcess cannot run, so it is never returned.
        var names = WindowsExtensions.Any(e => tool.EndsWith(e, StringComparison.OrdinalIgnoreCase))
            ? [tool]
            : WindowsExtensions.Select(e => tool + e).ToArray();

        foreach (var entry in pathVariable.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = entry.Trim('"');
            // Relative entries would let the working directory (often an untrusted project) supply the tool.
            if (!Path.IsPathFullyQualified(dir))
                continue;

            foreach (var name in names)
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return tool;
    }
}
