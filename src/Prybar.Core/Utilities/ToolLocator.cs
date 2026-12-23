namespace Prybar.Core.Utilities;

/// <summary>
/// Resolves external tool names to something <see cref="System.Diagnostics.Process"/> can start.
/// Without a shell, Windows only finds <c>.exe</c> files by bare name, so tools shipped as
/// <c>.bat</c>/<c>.cmd</c> launchers (jadx, apktool) look missing even when they are on PATH.
/// </summary>
public static class ToolLocator
{
    private static readonly string[] WindowsExtensions = [".exe", ".cmd", ".bat"];

    /// <summary>
    /// Returns what to start for <paramref name="tool"/>, or null when Windows has no such launcher.
    /// Callers must not start the bare name instead: Windows would then search the working directory,
    /// which is often an untrusted project. Other platforms resolve names themselves, so the input is returned.
    /// </summary>
    public static string? Resolve(string tool) =>
        OperatingSystem.IsWindows() ? ResolveWindows(tool, Environment.GetEnvironmentVariable("PATH")) : tool;

    internal static string? ResolveWindows(string tool, string? pathVariable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);

        // A match without one of these extensions is a Unix script that CreateProcess cannot run, so it is never returned.
        string[] names = WindowsExtensions.Any(e => tool.EndsWith(e, StringComparison.OrdinalIgnoreCase))
            ? [tool]
            : [.. WindowsExtensions.Select(e => tool + e)];

        if (tool.Contains('/', StringComparison.Ordinal) || tool.Contains('\\', StringComparison.Ordinal))
            return names.FirstOrDefault(File.Exists);

        foreach (var entry in (pathVariable ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = entry.Trim('"');
            // A relative entry would let the working directory supply the tool.
            if (!Path.IsPathFullyQualified(dir))
                continue;

            var match = names.Select(name => Path.Combine(dir, name)).FirstOrDefault(File.Exists);
            if (match is not null)
                return match;
        }

        return null;
    }
}
