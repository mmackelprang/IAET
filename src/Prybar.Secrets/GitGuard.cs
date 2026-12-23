using Prybar.Core.Utilities;

namespace Prybar.Secrets;

/// <summary>
/// Ensures the repository .gitignore contains the patterns that prevent committing secrets files.
/// </summary>
public static class GitGuard
{
    /// <summary>Without a folder, a pattern holds in every folder, also in one from before the rename or with another name.</summary>
    private static readonly string[] Entries = [StoredNames.SecretsFile, StoredNames.FormerSecretsFile];

    /// <summary>
    /// Keeps private data out of git when the projects folder is renamed: a .gitignore line for <c>.iaet-projects</c>, which
    /// can also cover captures, gets a copy for <c>.prybar-projects</c>, and stored secrets are ignored in any folder.
    /// Does nothing in a directory without projects.
    /// </summary>
    public static void EnsureProjectsIgnored(string directory)
    {
        var projects = new[] { StoredNames.ProjectsFolder, StoredNames.FormerProjectsFolder }.Select(name => Path.Combine(directory, name)).Where(Directory.Exists).ToList();
        if (projects.Count == 0)
            return;

        var gitignorePath = Path.Combine(directory, ".gitignore");
        if (File.Exists(gitignorePath))
        {
            // A copied exception ("!") would come last and could undo the lines that hide secrets.
            Append(gitignorePath, File.ReadAllText(gitignorePath).Split('\n', StringSplitOptions.TrimEntries)
                .Where(line => line is not ['#' or '!', ..] && line.Contains(StoredNames.FormerProjectsFolder, StringComparison.Ordinal) && !line.EndsWith(StoredNames.FormerSecretsFile, StringComparison.Ordinal))
                .Select(line => line.Replace(StoredNames.FormerProjectsFolder, StoredNames.ProjectsFolder, StringComparison.Ordinal)));
        }
        if (projects.SelectMany(Directory.EnumerateDirectories).Any(p => Entries.Any(name => File.Exists(Path.Combine(p, name)))))
            EnsureGitignore(directory);
    }

    /// <summary>
    /// Idempotently adds <c>.env.prybar</c> and its former name to the .gitignore in <paramref name="repoDirectory"/>.
    /// Creates the .gitignore if it does not exist.
    /// </summary>
    public static void EnsureGitignore(string repoDirectory) => Append(Path.Combine(repoDirectory, ".gitignore"), Entries);

    private static void Append(string gitignorePath, IEnumerable<string> entries)
    {
        var existing = File.Exists(gitignorePath) ? File.ReadAllText(gitignorePath) : string.Empty;
        var missing = entries.Except(existing.Split('\n', StringSplitOptions.TrimEntries), StringComparer.Ordinal).ToList();
        if (missing.Count == 0)
            return;

        // Ensure there is a trailing newline before appending
        var separator = existing.Length > 0 && existing[^1] != '\n' ? "\n" : string.Empty;
        File.AppendAllText(gitignorePath, $"{separator}{string.Join('\n', missing)}\n");
    }
}
