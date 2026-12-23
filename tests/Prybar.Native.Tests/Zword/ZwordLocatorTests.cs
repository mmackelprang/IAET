using FluentAssertions;
using Prybar.Native.Zword;

namespace Prybar.Native.Tests.Zword;

public sealed class ZwordLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "prybar-zword-" + Guid.NewGuid().ToString("N"));
    private readonly string _exe;

    public ZwordLocatorTests()
    {
        Directory.CreateDirectory(_root);
        _exe = Path.Combine(_root, OperatingSystem.IsWindows() ? "zword.exe" : "zword");
        File.WriteAllText(_exe, string.Empty);
    }

    [Fact]
    public void Explicit_path_can_be_the_file_or_its_folder()
    {
        ZwordLocator.Find(_exe, _ => null, string.Empty).Should().Be(_exe);
        ZwordLocator.Find(_root, _ => null, string.Empty).Should().Be(_exe);
    }

    [Fact]
    public void Missing_explicit_path_is_not_replaced_by_another_copy()
    {
        ZwordLocator.Find(Path.Combine(_root, "nope"), _ => _exe, _root).Should().BeNull();
    }

    [Fact]
    public void Environment_variable_then_path_are_used()
    {
        ZwordLocator.Find(null, k => k == "PRYBAR_ZWORD_PATH" ? _root : null, string.Empty).Should().Be(_exe);
        ZwordLocator.Find(null, k => k == "IAET_ZWORD_PATH" ? _root : null, string.Empty).Should().Be(_exe);
        ZwordLocator.Find(null, k => k == "PRYBAR_ZWORD_PATH" ? "/no/such/zword" : null, _root).Should().Be(_exe);
        ZwordLocator.Find(null, _ => null, string.Empty).Should().BeNull();
    }

    [Fact]
    public void Relative_path_entries_are_ignored()
    {
        ZwordLocator.Find(null, _ => null, Path.GetRelativePath(Path.GetTempPath(), _root)).Should().BeNull();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
