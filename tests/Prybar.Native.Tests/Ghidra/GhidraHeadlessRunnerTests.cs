using FluentAssertions;
using Prybar.Native.Ghidra;

namespace Prybar.Native.Tests.Ghidra;

public sealed class GhidraHeadlessRunnerTests
{
    [Fact]
    public void BuildArguments_produces_headless_invocation_with_post_script()
    {
        var args = GhidraHeadlessRunner.BuildArguments("/work/proj", "prybar", "/bin/libx.so", "/work/scripts", "/work/out.json",
            new GhidraRunOptions { Decompile = true, MaxFunctions = 500, AnalysisTimeoutSeconds = 120 });

        args.Should().StartWith(["/work/proj", "prybar", "-import", "/bin/libx.so", "-deleteProject"]);
        args.Should().ContainInOrder("-analysisTimeoutPerFile", "120");
        args.Should().ContainInOrder("-scriptPath", "/work/scripts");
        args.Should().ContainInOrder("-postScript", GhidraHeadlessRunner.ScriptFileName, "/work/out.json", "decompile:true", "maxFunctions:500");
        args.Should().NotContain("-processor");
        args.Should().NotContain(a => a.Contains('='), "a Windows batch file splits its arguments at =");
    }

    [Fact]
    public void BuildArguments_adds_processor_when_language_given()
    {
        var args = GhidraHeadlessRunner.BuildArguments("p", "n", "b", "s", "o", new GhidraRunOptions { LanguageId = "ARM:LE:32:v8" });

        args.Should().ContainInOrder("-processor", "ARM:LE:32:v8");
    }

    [Fact]
    public async Task MaterializeScript_writes_embedded_java_source()
    {
        var dir = Path.Combine(Path.GetTempPath(), "prybar-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = await GhidraHeadlessRunner.MaterializeScriptAsync(dir);

            File.Exists(path).Should().BeTrue();
            var src = await File.ReadAllTextAsync(path);
            src.Should().Contain("class PrybarGhidraExport extends GhidraScript");
            src.Should().Contain($"SCRIPT_VERSION = \"{GhidraHeadlessRunner.ScriptVersion}\"");
            src.Should().Contain("getScriptArgs()");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Script_reads_the_separator_that_the_arguments_use()
    {
        using var files = new FakeGhidra(succeeds: true);
        var source = await File.ReadAllTextAsync(await GhidraHeadlessRunner.MaterializeScriptAsync(files.Root));

        foreach (var name in new[] { "decompile", "maxFunctions", "maxPseudocodeChars" })
            source.Should().Contain($"a.startsWith(\"{name}:\")");
    }

    [Fact]
    public async Task Run_gives_the_launcher_only_paths_that_Prybar_chose()
    {
        // Windows runs the launcher through cmd.exe, which would read the & in a file name as a second command,
        // and Ghidra refuses a project below a folder that starts with a dot.
        using var files = new FakeGhidra(succeeds: true);
        var program = files.AddProgram("a&b%c.exe");
        var work = Path.Combine(files.Root, ".prybar-projects", "x&y", "native");

        var result = await new GhidraHeadlessRunner(files.Launcher).RunAsync(program, work, new GhidraRunOptions { Decompile = true });

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.OutputJsonPath.Should().StartWith(work);
        (await File.ReadAllTextAsync(result.OutputJsonPath)).Should().Contain("scriptVersion");
        var args = files.Arguments();
        args.Should().Contain("decompile:true");
        args.Should().NotContain(a => a.Contains(".prybar-projects") || a.Contains('&') || a.Contains('%'));
        Directory.Exists(args[0]).Should().BeFalse("the temporary folder is deleted");
        File.Exists(program).Should().BeTrue();
    }

    [Fact]
    public async Task Failed_run_ends_without_a_key_press_and_says_why()
    {
        using var files = new FakeGhidra(succeeds: false);
        var work = Path.Combine(files.Root, "work");

        var result = await new GhidraHeadlessRunner(files.Launcher).RunAsync(files.AddProgram("a.exe"), work,
            new GhidraRunOptions { ProcessTimeout = TimeSpan.FromSeconds(30) });

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("exited with code 1").And.Contain("the project folder is not permitted");
        (await File.ReadAllTextAsync(Path.Combine(work, "ghidra.log"))).Should().Contain("the project folder is not permitted");
        Directory.Exists(files.Arguments()[0]).Should().BeFalse("the temporary folder is deleted");
    }

    [Theory]
    [InlineData("/tmp/prybar-ghidra-1", true)]
    [InlineData("/home/a/.cache/prybar-ghidra-1", false)]
    [InlineData("/tmp/a&b/prybar-ghidra-1", false)]
    [InlineData("/tmp/a%b/prybar-ghidra-1", false)]
    public void Temporary_folder_must_suit_Ghidra_and_its_launcher(string folder, bool usable) =>
        GhidraHeadlessRunner.IsUsableFolder(folder).Should().Be(usable);

    [Fact]
    public void ParameterKey_changes_with_options()
    {
        var a = new GhidraRunOptions { Decompile = false }.ParameterKey();
        var b = new GhidraRunOptions { Decompile = true }.ParameterKey();

        a.Should().NotBe(b);
    }
}
