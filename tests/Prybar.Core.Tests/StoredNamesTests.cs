using FluentAssertions;
using Prybar.Core.Utilities;

namespace Prybar.Core.Tests;

public sealed class StoredNamesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("prybar-names-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(false, false, ".prybar-projects")]
    [InlineData(false, true, ".iaet-projects")]
    [InlineData(true, false, ".prybar-projects")]
    [InlineData(true, true, ".prybar-projects")]
    public void Projects_stay_in_the_folder_they_are_in(bool current, bool former, string expected)
    {
        if (current)
            Directory.CreateDirectory(Path.Combine(_root, ".prybar-projects"));
        if (former)
            Directory.CreateDirectory(Path.Combine(_root, ".iaet-projects", "p"));

        StoredNames.FindProjectsFolder(_root).Should().Be(Path.Combine(_root, expected));
        (StoredNames.ProjectsFolderWarning(_root) is not null).Should().Be(current && former);
    }

    [Fact]
    public void A_setting_is_found_under_its_former_name()
    {
        string? Former(string name) => name == "IAET_ZWORD_PATH" ? "x" : null;

        StoredNames.FindSetting("PRYBAR_ZWORD_PATH", Former).Should().Be("IAET_ZWORD_PATH");
        StoredNames.FindSetting("PRYBAR_ZWORD_PATH", _ => "x").Should().Be("PRYBAR_ZWORD_PATH");
        StoredNames.FindSetting("PRYBAR_ZWORD_PATH", _ => " ").Should().BeNull();
    }
}
