using FluentAssertions;
using Prybar.Secrets;

namespace Prybar.Secrets.Tests;

public sealed class GitGuardTests : IDisposable
{
    private readonly string _repoDir;

    public GitGuardTests()
    {
        _repoDir = Path.Combine(Path.GetTempPath(), "prybar-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_repoDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_repoDir))
            Directory.Delete(_repoDir, recursive: true);
    }

    [Fact]
    public void EnsureGitignore_creates_file_with_env_pattern()
    {
        GitGuard.EnsureGitignore(_repoDir);
        var gitignorePath = Path.Combine(_repoDir, ".gitignore");
        File.Exists(gitignorePath).Should().BeTrue();
        var content = File.ReadAllText(gitignorePath);
        content.Should().Contain(".env.prybar");
    }

    [Fact]
    public void EnsureGitignore_appends_to_existing_file()
    {
        var gitignorePath = Path.Combine(_repoDir, ".gitignore");
        File.WriteAllText(gitignorePath, "node_modules/\n");
        GitGuard.EnsureGitignore(_repoDir);
        var content = File.ReadAllText(gitignorePath);
        content.Should().Contain("node_modules/");
        content.Should().Contain(".env.prybar");
    }

    [Fact]
    public void EnsureGitignore_is_idempotent()
    {
        GitGuard.EnsureGitignore(_repoDir);
        GitGuard.EnsureGitignore(_repoDir);
        var content = File.ReadAllText(Path.Combine(_repoDir, ".gitignore"));
        var count = content.Split(".env.prybar").Length - 1;
        count.Should().Be(1);
    }

    [Fact]
    public void EnsureGitignore_covers_both_secrets_files_in_any_folder()
    {
        File.WriteAllText(Path.Combine(_repoDir, ".gitignore"), ".iaet-projects/**/.env.iaet");

        GitGuard.EnsureGitignore(_repoDir);

        File.ReadAllLines(Path.Combine(_repoDir, ".gitignore")).Should().Equal(".iaet-projects/**/.env.iaet", ".env.prybar", ".env.iaet");
    }

    [Fact]
    public void EnsureGitignore_keeps_a_complete_file_with_windows_line_ends()
    {
        const string complete = ".env.iaet\r\nbin/\r\n.env.prybar\r\n";
        File.WriteAllText(Path.Combine(_repoDir, ".gitignore"), complete);

        GitGuard.EnsureGitignore(_repoDir);

        File.ReadAllText(Path.Combine(_repoDir, ".gitignore")).Should().Be(complete);
    }

    [Fact]
    public void Renaming_the_projects_folder_keeps_it_ignored()
    {
        var gitignore = Path.Combine(_repoDir, ".gitignore");
        File.WriteAllText(gitignore, "# .iaet-projects\n!.iaet-projects/**\n.iaet-projects/\n.iaet-projects/**/.env.iaet\n");
        Directory.CreateDirectory(Path.Combine(_repoDir, ".iaet-projects", "p"));
        File.WriteAllText(Path.Combine(_repoDir, ".iaet-projects", "p", ".env.iaet"), "A=b");

        GitGuard.EnsureProjectsIgnored(_repoDir);
        GitGuard.EnsureProjectsIgnored(_repoDir);

        File.ReadAllLines(gitignore).Should().Equal("# .iaet-projects", "!.iaet-projects/**", ".iaet-projects/", ".iaet-projects/**/.env.iaet", ".prybar-projects/", ".env.prybar", ".env.iaet");
    }

    [Fact]
    public void A_folder_without_projects_or_secrets_gets_no_gitignore()
    {
        GitGuard.EnsureProjectsIgnored(_repoDir);
        Directory.CreateDirectory(Path.Combine(_repoDir, ".prybar-projects", "p"));
        GitGuard.EnsureProjectsIgnored(_repoDir);

        File.Exists(Path.Combine(_repoDir, ".gitignore")).Should().BeFalse();
    }
}
