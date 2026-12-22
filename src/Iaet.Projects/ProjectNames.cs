namespace Iaet.Projects;

/// <summary>A project name is used as a folder name, so it must not be able to point anywhere else.</summary>
public static class ProjectNames
{
    /// <summary>What a valid name looks like, for error messages.</summary>
    public const string Rule = "Use a plain folder name: not empty, without '/', '\\' or '..', and not ending in a dot or a space.";

    /// <summary>True when <paramref name="name"/> is a single file or folder name.</summary>
    public static bool IsValid(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && !name.Contains("..", StringComparison.Ordinal)
        && !name.Contains('/', StringComparison.Ordinal)
        && !name.Contains('\\', StringComparison.Ordinal)
        // Windows drops trailing dots and spaces, so "web." would be the folder of "web", and "." the projects root.
        && name[^1] is not ('.' or ' ')
        && name == Path.GetFileName(name);

    /// <summary>The folder of a project inside <paramref name="rootDirectory"/>.</summary>
    /// <exception cref="ArgumentException">The name is not valid.</exception>
    public static string DirectoryOf(string rootDirectory, string projectName) =>
        IsValid(projectName)
            ? Path.Combine(rootDirectory, projectName)
            : throw new ArgumentException($"Invalid project name '{projectName}'. {Rule}", nameof(projectName));
}
