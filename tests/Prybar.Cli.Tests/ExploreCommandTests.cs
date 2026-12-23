using FluentAssertions;
using Prybar.Catalog;
using Prybar.Cli.Commands;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Prybar.Cli.Tests;

public sealed class ExploreCommandTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("prybar-explore").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Projects => Path.Combine(_folder, "projects");

    [Fact]
    public void Opens_the_default_database_only_when_it_exists()
    {
        Directory.CreateDirectory(Projects);
        ExploreCommand.ResolveDatabase(null, Projects, _folder).Should().Match<ExploreCommand.CaptureSource>(s => s.Path == null && s.Error == null);

        var database = CreateDatabase("catalog.db");
        ExploreCommand.ResolveDatabase(null, Projects, _folder).Path.Should().Be(database);
    }

    [Fact]
    public void A_path_with_separators_of_connection_strings_works()
    {
        var database = CreateDatabase("a;b='c.db");

        ExploreCommand.ResolveDatabase(database, Projects, _folder).Path.Should().Be(database);
    }

    [Theory]
    [InlineData("")]
    [InlineData("this is not a database file, only some text that is long enough to fill the header of one")]
    public void An_unusable_database_is_left_alone(string content)
    {
        Directory.CreateDirectory(Projects);
        var path = Path.Combine(_folder, "other.db");
        File.WriteAllText(path, content);

        var source = ExploreCommand.ResolveDatabase(path, Projects, _folder);

        source.Path.Should().BeNull();
        source.Error.Should().BeNull();
        source.Notice.Should().Contain(path).And.Contain("project data only").And.NotContain("--db");
        File.ReadAllText(path).Should().Be(content);
        Directory.EnumerateFiles(_folder).Should().ContainSingle();

        Directory.Delete(Projects);
        ExploreCommand.ResolveDatabase(path, Projects, _folder).Error.Should().Contain("nothing to show");
    }

    [Fact]
    public void A_database_without_the_tables_of_prybar_is_left_alone()
    {
        Directory.CreateDirectory(Projects);
        var path = CreateDatabase("old.db", "DROP TABLE Streams");
        var before = File.ReadAllBytes(path);

        ExploreCommand.ResolveDatabase(path, Projects, _folder).Path.Should().BeNull();

        File.ReadAllBytes(path).Should().Equal(before);
    }

    private string CreateDatabase(string name, string? change = null)
    {
        var path = Path.Combine(_folder, name);
        var connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var context = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>().UseSqlite(connection).Options);
        context.Database.Migrate();
        if (change is not null)
            context.Database.ExecuteSqlRaw(change);
        return path;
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
