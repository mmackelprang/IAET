using FluentAssertions;
using Iaet.Core.Utilities;

namespace Iaet.Core.Tests.Utilities;

public sealed class ToolLocatorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("iaet-tool-locator-").FullName;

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
    public void ResolveWindows_returns_input_when_missing_explicit_or_only_on_a_relative_entry()
    {
        var dir = Dir("c", "jadx.bat");

        ToolLocator.ResolveWindows("apktool", dir).Should().Be("apktool");
        ToolLocator.ResolveWindows("C:/tools/jadx.bat", dir).Should().Be("C:/tools/jadx.bat");
        ToolLocator.ResolveWindows("jadx", ".;bin").Should().Be("jadx");
    }
}
