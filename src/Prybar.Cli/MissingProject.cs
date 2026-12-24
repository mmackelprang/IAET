using Prybar.Core.Utilities;

namespace Prybar.Cli;

/// <summary>What to say about a project that is not there: mostly the command runs in the wrong folder.</summary>
internal static class MissingProject
{
    /// <param name="directory">Where the project would be.</param>
    /// <param name="name">Its name, already checked.</param>
    public static string Describe(string directory, string name)
    {
        var projects = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)))!;
        var text = $"Project '{name}' not found. This may be the wrong folder: Prybar looked only in {projects}.";
        return FindAbove(projects, folder => File.Exists(Path.Combine(folder, name, "project.json"))) is { } other ? $"{text} There is a project with this name in {other}: change to that folder and run the command again." : text;
    }

    /// <param name="projects">The folder in which projects are looked for. It has none.</param>
    public static string DescribeNone(string projects)
    {
        projects = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projects));
        var text = $"No projects found. This may be the wrong folder: Prybar looked only in {projects}.";
        var other = FindAbove(projects, folder => Directory.Exists(folder) && Directory.EnumerateDirectories(folder).Any(p => File.Exists(Path.Combine(p, "project.json"))));
        return other is null ? text : $"{text} There are projects in {other}: change to that folder and run the command again.";
    }

    private static string? FindAbove(string projects, Func<string, bool> has)
    {
        for (var folder = Path.GetDirectoryName(Path.GetDirectoryName(projects)); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            if (has(StoredNames.FindProjectsFolder(folder)))
                return folder;
        }
        return null;
    }
}
