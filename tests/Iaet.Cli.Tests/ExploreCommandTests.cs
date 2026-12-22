using FluentAssertions;
using Iaet.Cli.Commands;

namespace Iaet.Cli.Tests;

public sealed class ExploreCommandTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("iaet-explore").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Projects => Path.Combine(_folder, "projects");

    [Fact]
    public void Opens_the_default_database_only_when_it_exists()
    {
        Directory.CreateDirectory(Projects);
        ExploreCommand.ResolveDatabase(null, Projects, _folder).Should().Be(((string?)null, (string?)null));

        var database = Path.Combine(_folder, "catalog.db");
        File.WriteAllText(database, "");
        ExploreCommand.ResolveDatabase(null, Projects, _folder).Should().Be((database, (string?)null));
    }

    [Fact]
    public void A_missing_database_is_never_created()
    {
        Directory.CreateDirectory(Projects);
        var missing = Path.Combine(_folder, "typo.db");

        ExploreCommand.ResolveDatabase(missing, Projects, _folder).Path.Should().BeNull();
        File.Exists(missing).Should().BeFalse();
    }

    [Fact]
    public void Without_database_and_projects_there_is_an_error() =>
        ExploreCommand.ResolveDatabase(null, Projects, _folder).Error.Should().Contain("nothing to show");
}
