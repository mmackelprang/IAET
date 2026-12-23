using FluentAssertions;
using Prybar.Core.Utilities;

namespace Prybar.Secrets.Tests;

/// <summary>Projects from before the rename keep their secrets in <c>.env.iaet</c>.</summary>
public sealed class FormerSecretsFileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("prybar-former-").FullName;
    private readonly string _former;
    private readonly string _current;
    private readonly DotEnvSecretsStore _store;

    public FormerSecretsFileTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "p"));
        _former = Path.Combine(_root, "p", StoredNames.FormerSecretsFile);
        _current = Path.Combine(_root, "p", StoredNames.SecretsFile);
        _store = new DotEnvSecretsStore(_root);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task The_former_file_stays_in_use_when_it_is_the_only_one()
    {
        await File.WriteAllTextAsync(_former, "A=one\n");

        await _store.SetAsync("p", "B", "two");

        File.Exists(_current).Should().BeFalse();
        (await _store.ListAsync("p")).Should().Equal(new Dictionary<string, string> { ["A"] = "one", ["B"] = "two" });
    }

    [Fact]
    public async Task Secrets_of_both_files_are_found_and_the_new_file_wins()
    {
        await File.WriteAllTextAsync(_former, "A=one\nB=old\n");
        await File.WriteAllTextAsync(_current, "B=new\n");

        (await _store.ListAsync("p")).Should().Equal(new Dictionary<string, string> { ["A"] = "one", ["B"] = "new" });
        (await _store.GetAsync("p", "A")).Should().Be("one");
        (await _store.GetAsync("p", "B")).Should().Be("new");
    }

    [Fact]
    public async Task A_removed_secret_does_not_come_back_from_the_former_file()
    {
        await File.WriteAllTextAsync(_former, "A=one\nB=old\n");
        await File.WriteAllTextAsync(_current, "B=new\n");

        await _store.RemoveAsync("p", "B");

        (await _store.GetAsync("p", "B")).Should().BeNull();
        (await _store.GetAsync("p", "A")).Should().Be("one");
    }

    [Fact]
    public async Task A_new_project_gets_the_new_file()
    {
        await _store.SetAsync("p", "A", "one");

        File.Exists(_current).Should().BeTrue();
        File.Exists(_former).Should().BeFalse();
    }

    [Fact]
    public async Task Exports_get_replaced_values_and_those_of_the_folder_that_is_not_in_use()
    {
        void Write(string folder, string file, string text)
        {
            Directory.CreateDirectory(Path.Combine(_root, folder, "q"));
            File.WriteAllText(Path.Combine(_root, folder, "q", file), text);
        }
        Write(StoredNames.ProjectsFolder, StoredNames.SecretsFile, "A=new\n");
        Write(StoredNames.ProjectsFolder, StoredNames.FormerSecretsFile, "A=old\n");
        Write(StoredNames.FormerProjectsFolder, StoredNames.FormerSecretsFile, "B=other\n");

        foreach (var folder in new[] { StoredNames.ProjectsFolder, StoredNames.FormerProjectsFolder, Path.Combine(StoredNames.ProjectsFolder, ".") })
            (await new DotEnvSecretsStore(Path.Combine(_root, folder)).ListAllAsync()).Select(s => s.Value).Should().BeEquivalentTo("new", "old", "other");
    }
}
