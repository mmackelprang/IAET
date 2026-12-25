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
        result.ExportJson.Should().Contain("scriptVersion");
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
    [InlineData("/tmp/a (b) & c/prybar-ghidra-1", false, true)]
    [InlineData("/home/a/.cache/prybar-ghidra-1", false, false)]
    [InlineData(@"C:\Users\Jürgen B\Temp\prybar-ghidra-1", true, true)]
    [InlineData(@"C:\.tmp\prybar-ghidra-1", true, false)]
    [InlineData(@"C:\a&b\prybar-ghidra-1", true, false)]
    [InlineData(@"C:\a%b\prybar-ghidra-1", true, false)]
    [InlineData(@"C:\a (b)\prybar-ghidra-1", true, false)]
    [InlineData(@"C:\a,b\prybar-ghidra-1", true, false)]
    [InlineData(@"C:\a;b\prybar-ghidra-1", true, false)]
    [InlineData(@"C:\a=b\prybar-ghidra-1", true, false)]
    public void Temporary_folder_must_suit_Ghidra_and_its_launcher(string folder, bool windows, bool usable) =>
        GhidraHeadlessRunner.IsUsableFolder(folder, windows).Should().Be(usable);

    [Fact]
    public async Task Two_runs_of_the_same_file_do_not_disturb_each_other()
    {
        using var first = new FakeGhidra(succeeds: true);
        using var second = new FakeGhidra(succeeds: true);
        var program = first.AddProgram("a.exe");
        var work = Path.Combine(first.Root, "work");

        var results = await Task.WhenAll(new[] { first, second }.Select(f =>
            new GhidraHeadlessRunner(f.Launcher).RunAsync(program, work, new GhidraRunOptions())));

        results.Should().OnlyContain(r => r.Success && r.ExportJson != null);
    }

    [Fact]
    public async Task Cache_entry_that_another_run_holds_open_does_not_stop_the_analysis()
    {
        using var files = new FakeGhidra(succeeds: true);
        var program = files.AddProgram("a.exe");
        var work = Path.Combine(files.Root, "work");
        var key = NativeAnalysisCache.ComputeKey(await NativeAnalysisCache.HashFileAsync(program), "ghidra-export", GhidraHeadlessRunner.ScriptVersion, new GhidraRunOptions().ParameterKey());
        var entry = new NativeAnalysisCache(Path.Combine(work, "cache")).PathFor(key);
        Directory.CreateDirectory(Path.GetDirectoryName(entry)!);
        await using var held = new FileStream(entry, FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        var info = await NativeBinaryAnalyzer.AnalyzeAsync(program, "native/binaries/a.exe", null, new NativeAnalysisOptions { Engine = NativeEngine.Ghidra, GhidraPath = files.Launcher, WorkDirectory = work });

        info.Functions.Should().ContainSingle(f => f.Name == "FUN_1");
    }

    [Theory]
    [InlineData("INFO x\nERROR first (A)\nERROR second", ": ERROR first (A)")]
    [InlineData("INFO x\nException in thread \"main\" E: Unsupported language: b\n\tat ghidra.Ghidra.main(Ghidra.java:54)", ": Exception in thread \"main\" E: Unsupported language: b")]
    [InlineData("C:\\t\\project was unexpected at this time.\r\n", ": C:\\t\\project was unexpected at this time.")]
    [InlineData("the reason\nopenjdk version \"21\"\nOpenJDK Runtime Environment\nOpenJDK 64-Bit Server VM (build 21)", ": the reason")]
    [InlineData("ERROR Export.java:40: error: package ghidra.program.model.sourcemap does not exist\nERROR other", ": this Ghidra is too old, Prybar needs version 11.3 or later")]
    [InlineData("INFO x\nPress any key to continue . . . ", "")]
    [InlineData("", "")]
    public void Reason_quotes_the_line_that_names_the_error(string log, string reason) =>
        GhidraHeadlessRunner.Reason(log).Should().Be(reason);

    [Fact]
    public async Task Launcher_that_cannot_start_is_a_failed_run()
    {
        using var files = new FakeGhidra(succeeds: true);

        var result = await new GhidraHeadlessRunner(Path.Combine(files.Root, "missing")).RunAsync(files.AddProgram("a.exe"), files.Root, new GhidraRunOptions());

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().StartWith("Ghidra could not be run: ");
    }

    [Fact]
    public async Task Input_that_cannot_be_read_is_a_failed_run()
    {
        using var files = new FakeGhidra(succeeds: true);

        var result = await new GhidraHeadlessRunner(files.Launcher).RunAsync(Path.Combine(files.Root, "gone.exe"), files.Root, new GhidraRunOptions());

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().StartWith("Ghidra could not be run: ");
    }

    [Fact]
    public async Task Copy_of_a_read_only_file_is_deleted()
    {
        using var files = new FakeGhidra(succeeds: true);
        var program = files.AddProgram("a.exe");
        File.SetAttributes(program, FileAttributes.ReadOnly);

        var result = await new GhidraHeadlessRunner(files.Launcher).RunAsync(program, files.Root, new GhidraRunOptions());

        File.GetAttributes(program).Should().HaveFlag(FileAttributes.ReadOnly);
        File.SetAttributes(program, FileAttributes.Normal);
        result.Success.Should().BeTrue(result.ErrorMessage);
        Directory.Exists(Path.GetDirectoryName(files.Arguments()[0])).Should().BeFalse();
    }

    [Fact]
    public void ParameterKey_changes_with_options()
    {
        var a = new GhidraRunOptions { Decompile = false }.ParameterKey();
        var b = new GhidraRunOptions { Decompile = true }.ParameterKey();

        a.Should().NotBe(b);
    }
}
