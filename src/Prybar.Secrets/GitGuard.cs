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
    /// Idempotently adds <c>.env.prybar</c> and its former name to the .gitignore in <paramref name="repoDirectory"/>.
    /// Creates the .gitignore if it does not exist.
    /// </summary>
    public static void EnsureGitignore(string repoDirectory)
    {
        var gitignorePath = Path.Combine(repoDirectory, ".gitignore");
        var existing = File.Exists(gitignorePath) ? File.ReadAllText(gitignorePath) : string.Empty;
        var missing = Entries.Except(existing.Split('\n', StringSplitOptions.TrimEntries), StringComparer.Ordinal).ToList();
        if (missing.Count == 0)
            return;

        // Ensure there is a trailing newline before appending
        var separator = existing.Length > 0 && existing[^1] != '\n' ? "\n" : string.Empty;
        File.AppendAllText(gitignorePath, $"{separator}{string.Join('\n', missing)}\n");
    }
}
