using FluentAssertions;
using Prybar.Native.Ghidra;

namespace Prybar.Native.Tests.Ghidra;

public sealed class GhidraLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "prybar-ghidra-" + Guid.NewGuid().ToString("N"));

    public GhidraLocatorTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "support"));
        File.WriteAllText(Path.Combine(_root, "support", "analyzeHeadless"), "#!/bin/sh\n");
        File.WriteAllText(Path.Combine(_root, "support", "analyzeHeadless.bat"), "@echo off\n");
    }

    [Fact]
    public void ResolveLauncher_accepts_install_root()
    {
        var launcher = GhidraLocator.ResolveLauncher(_root);

        launcher.Should().NotBeNull();
        Path.GetFileName(launcher!).Should().StartWith("analyzeHeadless");
    }

    [Fact]
    public void ResolveLauncher_accepts_support_dir_and_file()
    {
        GhidraLocator.ResolveLauncher(Path.Combine(_root, "support")).Should().NotBeNull();
        GhidraLocator.ResolveLauncher(Path.Combine(_root, "support", "analyzeHeadless")).Should().EndWith("analyzeHeadless");
    }

    [Fact]
    public void FindAnalyzeHeadless_uses_environment_variables_in_order()
    {
        var env = new Dictionary<string, string?> { ["GHIDRA_INSTALL_DIR"] = _root };

        var launcher = GhidraLocator.FindAnalyzeHeadless(explicitPath: null, getEnv: k => env.GetValueOrDefault(k), pathVariable: string.Empty);

        launcher.Should().NotBeNull();
        launcher!.Should().StartWith(_root);
    }

    [Fact]
    public void FindAnalyzeHeadless_searches_path_variable()
    {
        var launcher = GhidraLocator.FindAnalyzeHeadless(explicitPath: null, getEnv: _ => null, pathVariable: Path.Combine(_root, "support"));

        launcher.Should().NotBeNull();
    }

    [Fact]
    public void FindAnalyzeHeadless_returns_null_when_absent()
    {
        GhidraLocator.FindAnalyzeHeadless(explicitPath: null, getEnv: _ => null, pathVariable: "/definitely/not/here").Should().BeNull();
        GhidraLocator.FindAnalyzeHeadless(explicitPath: "/nope/ghidra", getEnv: _ => null, pathVariable: string.Empty).Should().BeNull();
    }

    [Theory]
    [InlineData("11.2.1", false)]
    [InlineData("9.2", false)]
    [InlineData("11.3", true)]
    [InlineData("11.10", true)]
    [InlineData("12.1.4", true)]
    [InlineData("12.2_DEV", true)]
    [InlineData("", true)]
    public async Task Doctor_names_a_Ghidra_that_is_too_old(string version, bool works)
    {
        Directory.CreateDirectory(Path.Combine(_root, "Ghidra"));
        await File.WriteAllTextAsync(Path.Combine(_root, "Ghidra", "application.properties"), $"application.version={version}\napplication.java.min=21\n");

        var health = await new GhidraToolProvider().CheckAsync(GhidraLocator.ResolveLauncher(_root), default);

        health.Available.Should().Be(works);
        if (works)
            health.Message.Should().StartWith("Headless analyzer available; it needs JDK 21");
        else
            health.Message.Should().Be($"This is Ghidra {version}, which is too old: Prybar needs version 11.3 or later.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
