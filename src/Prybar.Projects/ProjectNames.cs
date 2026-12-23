namespace Prybar.Projects;

/// <summary>A project name is used as a folder name, so it must not be able to point anywhere else.</summary>
public static class ProjectNames
{
    /// <summary>What a valid name looks like, for error messages.</summary>
    public const string Rule = "Use a plain folder name: not empty, without '..' or any of / \\ : * ? \" < > |, not ending in a dot or a space, and not a Windows device name such as CON.";

    /// <summary>Refused on every platform, because a project folder may be copied to Windows.</summary>
    private const string InvalidCharacters = "/\\:*?\"<>|";

    private static readonly HashSet<string> DeviceNames = new(
        [
            "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
            .. "0123456789¹²³".SelectMany(digit => new[] { $"COM{digit}", $"LPT{digit}" }),
        ],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="name"/> is a single file or folder name.</summary>
    public static bool IsValid(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && !name.Contains("..", StringComparison.Ordinal)
        && !name.Any(c => char.IsControl(c) || InvalidCharacters.Contains(c, StringComparison.Ordinal))
        // A device name keeps its meaning with an extension: "con.txt" is the console too.
        && !DeviceNames.Contains(name.Split('.')[0].TrimEnd())
        // Windows drops trailing dots and spaces, so "web." would be the folder of "web", and "." the projects root.
        && name[^1] is not ('.' or ' ');

    /// <summary>The folder of a project inside <paramref name="rootDirectory"/>.</summary>
    /// <exception cref="ArgumentException">The name is not valid.</exception>
    public static string DirectoryOf(string rootDirectory, string projectName) =>
        IsValid(projectName)
            ? Path.Combine(rootDirectory, projectName)
            : throw new ArgumentException($"Invalid project name '{projectName}'. {Rule}", nameof(projectName));
}
