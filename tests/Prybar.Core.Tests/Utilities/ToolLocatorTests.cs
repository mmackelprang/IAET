using FluentAssertions;
using Prybar.Core.Utilities;

namespace Prybar.Core.Tests.Utilities;

public sealed class ToolLocatorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("prybar-tool-locator-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Dir(string name, params string[] files)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        foreach (var f in files)
            File.WriteAllText(Path.Combine(dir, f), string.Empty);
        return dir;
    }

    [Theory]
    [InlineData("jadx.bat")]
    [InlineData("jadx.cmd")]
    [InlineData("jadx.exe")]
    public void ResolveWindows_finds_launchers_by_bare_name(string file)
    {
        var dir = Dir("a", file);

        ToolLocator.ResolveWindows("jadx", dir).Should().Be(Path.Combine(dir, file));
    }

    [Fact]
    public void ResolveWindows_ignores_the_unix_script_beside_the_launcher()
    {
        var dir = Dir("bin", "jadx", "jadx.bat");

        ToolLocator.ResolveWindows("jadx", dir).Should().Be(Path.Combine(dir, "jadx.bat"));
    }

    [Fact]
    public void ResolveWindows_honours_path_order()
    {
        var first = Dir("first", "jadx.bat");
        var second = Dir("second", "jadx.exe");

        ToolLocator.ResolveWindows("jadx", $"{first};{second}").Should().Be(Path.Combine(first, "jadx.bat"));
    }

    [Fact]
    public void ResolveWindows_returns_null_when_missing_or_only_on_a_relative_entry()
    {
        var dir = Dir("c", "jadx.bat");

        ToolLocator.ResolveWindows("apktool", dir).Should().BeNull();
        ToolLocator.ResolveWindows("jadx", ".;bin").Should().BeNull();
        ToolLocator.ResolveWindows("jadx", null).Should().BeNull();
    }

    [Fact]
    public void ResolveWindows_completes_an_explicit_path_that_names_the_unix_script()
    {
        var script = Path.Combine(Dir("d", "jadx", "jadx.bat"), "jadx");

        ToolLocator.ResolveWindows(script, null).Should().Be(script + ".bat");
        ToolLocator.ResolveWindows(script + ".bat", null).Should().Be(script + ".bat");
        ToolLocator.ResolveWindows(Path.Combine(_root, "none", "jadx"), null).Should().BeNull();
    }
}
