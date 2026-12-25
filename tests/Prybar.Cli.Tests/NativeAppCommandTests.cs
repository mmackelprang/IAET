using System.CommandLine;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Prybar.Cli.Commands;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Export;
using Prybar.Native;
using Prybar.Native.DotNet;
using Prybar.Projects;
using Prybar.Tests.Probes;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Tests;

/// <summary>Runs <c>native</c> and <c>export</c> commands on synthetic files, without a decompiler.</summary>
public sealed class NativeAppCommandTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "prybar-appcmd-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;
    private readonly FakeIlspy _ilspy = new();

    public NativeAppCommandTests()
    {
        Directory.CreateDirectory(App);
        _services = new ServiceCollection().AddPrybarProjects(Path.Combine(_dir, "projects")).AddSingleton<IIlspyRunner>(_ilspy).BuildServiceProvider();
    }

    private string App => Path.Combine(_dir, "app");
    private string Project => Path.Combine(_dir, "projects", "demo");

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private void Put(string path, byte[] content)
    {
        var full = Path.Combine(App, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
    }

    /// <summary>An ELF header without sections, followed by a text that sets files apart.</summary>
    private static byte[] Elf(string text, byte type = 3)
    {
        var image = new byte[64 + text.Length + 1];
        byte[] start = [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1];
        start.CopyTo(image, 0);
        image[16] = type;
        image[18] = 0x3E;
        Encoding.ASCII.GetBytes(text).CopyTo(image, 64);
        return image;
    }

    private Task<ProjectConfig> CreateProjectAsync() => new ProjectStore(Path.Combine(_dir, "projects")).CreateAsync(new ProjectConfig
    {
        Name = "demo",
        DisplayName = "Demo",
        TargetType = TargetType.Desktop,
        EntryPoints = [new EntryPoint { Url = "file://demo", Label = "Main" }],
    });

    private Task<int> RunNativeAsync(params string[] args) => RunAsync(["native", .. args, "--project", "demo", "--engine", "none"]);

    /// <summary>Runs a command line as the tool does; <see cref="_error"/> has what the runner printed.</summary>
    private async Task<int> RunAsync(params string[] args)
    {
        using var error = new StringWriter();
        var root = new RootCommand { NativeCommand.Create(_services), ExportCommand.Create(_services) };
        var exit = await CliRunner.RunAsync(root, args, _services.GetRequiredService<IProjectStore>(), error);
        _error = error.ToString();
        return exit;
    }

    private string _error = string.Empty;

    [Fact]
    public async Task App_analysis_keeps_same_named_files_apart_and_lists_the_rest()
    {
        await CreateProjectAsync();
        Put("main", Elf("https://main.vendor.com/a", type: 2));
        Put("codec.so", Elf("https://one.vendor.com/a"));
        Put("plugins/codec.so", Elf("https://two.vendor.com/a"));
        Put("notes.txt", "text"u8.ToArray());
        File.SetAttributes(Path.Combine(App, "codec.so"), FileAttributes.ReadOnly);

        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);
        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0, "a second run replaces the copies");
        File.SetAttributes(Path.Combine(App, "codec.so"), FileAttributes.Normal);

        var knowledge = (await NativeKnowledge.LoadAsync(Path.Combine(Project, "knowledge")))!;
        knowledge.Binaries.Should().HaveCount(3);
        knowledge.Binaries.ToDictionary(knowledge.DisplayName, b => b.Urls.Single().Url).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["main"] = "https://main.vendor.com/a",
            ["codec.so"] = "https://one.vendor.com/a",
            ["plugins/codec.so"] = "https://two.vendor.com/a",
        });
        knowledge.Inventory!.Files.Single(f => f.Path == "notes.txt").NotAnalyzedReason.Should().Be(AppFileClassifier.NotCodeReason);
        knowledge.Inventory.Files.Should().OnlyContain(f => (f.AnalyzedAs == null) != (f.NotAnalyzedReason == null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Debug_file_beside_the_original_is_kept_in_the_project(bool app)
    {
        await CreateProjectAsync();
        using var ghidra = new Prybar.Native.Tests.Ghidra.FakeGhidra(succeeds: true, loadsDebugFile: true);
        Task<int> AnalyzeAsync(params string[] what) => RunAsync(["native", "analyze", .. what, "--project", "demo", "--engine", "ghidra", "--ghidra-path", ghidra.Launcher]);
        Put("bin/shop.exe", NativeProgram(@"C:\recordedfolder\Shop.pdb"));
        Put("bin/Shop.pdb", "first"u8.ToArray());
        string[] args = app ? ["--app", App] : ["--binary", Path.Combine(App, "bin", "shop.exe")];

        (await AnalyzeAsync(args)).Should().Be(0, _error);

        var first = (await LoadAsync())!.Binaries.Single();
        first.DebugFile!.Name.Should().Be("Shop.pdb");
        first.DebugFile.State.Should().Be(DebugFileState.Used);
        var copy = Directory.GetFiles(Path.Combine(Project, "native", "debug-files"), "*.pdb", SearchOption.AllDirectories).Should().ContainSingle().Subject;
        (await File.ReadAllTextAsync(copy)).Should().Be("first");
        first.DebugFile.Sha256.Should().Be(await NativeAnalysisCache.HashFileAsync(copy));

        Put("bin/Shop.pdb", "of the next build"u8.ToArray());
        (await AnalyzeAsync(args)).Should().Be(0, _error);
        (await LoadAsync())!.Binaries.Single().DebugFile.Should().Be(first.DebugFile, "Ghidra loaded the copy before");

        File.Delete(Path.Combine(App, "bin", "Shop.pdb"));
        (await AnalyzeAsync(args)).Should().Be(0, _error);
        (await LoadAsync())!.Binaries.Single().DebugFile.Should().Be(first.DebugFile, "the copy in the project is used");
        (await AnalyzeAsync("--binary", Path.Combine(Project, first.Path))).Should().Be(0, _error);
        (await LoadAsync())!.Binaries.Should().OnlyContain(b => b.DebugFile == first.DebugFile, "a run on the copy finds it too");

        foreach (var file in Directory.GetFiles(Path.Combine(Project, "knowledge")))
            (await File.ReadAllTextAsync(file)).Should().NotContain("recordedfolder");
    }

    /// <summary>A .NET program without the header that makes it one.</summary>
    private static byte[] NativeProgram(string debugFile)
    {
        var image = TestAssembly.CreateProgram("Shop", "Shop", "Program", new TestAssembly.Build { Pdb = debugFile });
        using var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(image));
        image.AsSpan(pe.PEHeaders.PEHeaderStartOffset + 96 + 14 * 8, 8).Clear();
        return image;
    }

    [Fact]
    public async Task App_with_nothing_native_still_records_the_inventory()
    {
        await CreateProjectAsync();
        Put("tool.jar", [(byte)'P', (byte)'K', 3, 4, 0, 0, 0, 0]);

        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);

        File.Exists(Path.Combine(Project, "knowledge", NativeKnowledge.BinariesFile)).Should().BeFalse();
        var knowledge = (await NativeKnowledge.LoadAsync(Path.Combine(Project, "knowledge")))!;
        knowledge.Inventory!.KindCounts.Should().ContainKey(AppFileKind.Java);
    }

    [Fact]
    public async Task App_limit_is_recorded()
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));
        Put("lib.so", Elf("b"));

        (await RunNativeAsync("analyze", "--app", App, "--max-files", "1")).Should().Be(0);

        var inventory = (await NativeKnowledge.LoadAsync(Path.Combine(Project, "knowledge")))!.Inventory!;
        inventory.MaxFiles.Should().Be(1);
        inventory.Files.Single(f => f.AnalyzedAs is not null).Path.Should().Be("main");
        inventory.Files.Single(f => f.Path == "lib.so").NotAnalyzedReason.Should().Contain("limit of 1");
    }

    [Fact]
    public async Task A_main_program_with_a_name_like_a_part_of_dotnet_is_not_over_the_limit()
    {
        await CreateProjectAsync();
        Put("Microsoft.Shop.exe", TestAssembly.Create("Microsoft.Shop"));
        Put("Orders.dll", TestAssembly.Create("Orders"));
        Put("Microsoft.Extra.dll", TestAssembly.Create("Microsoft.Extra"));

        (await RunNativeAsync("analyze", "--app", App, "--max-files", "1")).Should().Be(0);

        (await LoadAsync())!.Inventory!.Files.Single(f => f.AnalyzedAs is not null).Path.Should().Be("Microsoft.Shop.exe");
    }

    [Fact]
    public async Task App_and_binary_together_or_a_missing_folder_is_an_error()
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));

        (await RunNativeAsync("analyze", "--app", App, "--binary", Path.Combine(App, "main"))).Should().Be(1);
        _error.Should().Contain("not both");
        (await RunNativeAsync("analyze", "--app", Path.Combine(_dir, "missing"))).Should().Be(1);
        _error.Should().Contain("Folder not found").And.NotContain("Unexpected");
        (await RunNativeAsync("analyze", "--app", Path.Combine(App, "main"))).Should().Be(1);
        _error.Should().Contain("is a file").And.Contain("--binary");
    }

    private Task<NativeKnowledge?> LoadAsync() => NativeKnowledge.LoadAsync(Path.Combine(Project, "knowledge"));

    [Fact]
    public async Task Second_application_replaces_the_first_and_keeps_single_binaries()
    {
        await CreateProjectAsync();
        Put("main", Elf("https://old.vendor.com/a", type: 2));
        Put("old.so", Elf("https://oldlib.vendor.com/a"));
        await RunNativeAsync("analyze", "--binary", Path.Combine(App, "old.so"));
        await RunNativeAsync("analyze", "--app", App);
        await File.WriteAllTextAsync(Path.Combine(Project, "knowledge", NativeKnowledge.UnknownsFile), """
            {"unknowns":[
              {"id":"1","question":"app?","context":"native/app-binaries/old.so","source":"ghidra"},
              {"id":"2","question":"single?","context":"native/binaries/old.so","source":"ghidra"}]}
            """);
        (await LoadAsync())!.OpenUnknowns.Should().HaveCount(2);

        var second = Path.Combine(_dir, "second");
        Directory.CreateDirectory(second);
        await File.WriteAllBytesAsync(Path.Combine(second, "main"), Elf("https://new.vendor.com/a", type: 2));
        (await RunNativeAsync("analyze", "--app", second)).Should().Be(0);

        var knowledge = (await LoadAsync())!;
        knowledge.Binaries.Select(b => (b.Path, b.Urls.Single().Url, !knowledge.IsOutsideApp(b))).Should().BeEquivalentTo(
        [
            ("native/app-binaries/main", "https://new.vendor.com/a", true),
            ("native/binaries/old.so", "https://oldlib.vendor.com/a", false),
        ]);
        knowledge.OpenUnknowns.Should().NotContain(u => u.Context == "native/app-binaries/old.so").And.Contain(u => u.Context == "native/binaries/old.so");
        File.Exists(Path.Combine(App, "old.so")).Should().BeTrue("only Prybar's own data changes");

        await ExportAsync("native-report");
        var report = await File.ReadAllTextAsync(Path.Combine(Project, "output", "native-report.md"));
        report.Should().NotContain("old.vendor.com").And.Contain("`old.so` (not part of the application)");
    }

    [Fact]
    public async Task Lower_limit_keeps_only_unchanged_files()
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));
        Put("lib.so", Elf("b"));
        await RunNativeAsync("analyze", "--app", App);

        await RunNativeAsync("analyze", "--app", App, "--max-files", "1");
        var knowledge = (await LoadAsync())!;
        knowledge.Binaries.Select(knowledge.DisplayName).Should().Equal("main", "lib.so");
        knowledge.Binaries.Select(b => b.Limitations.Contains(NativeAppRun.NotRepeated)).Should().Equal(false, true);
        await RunNativeAsync("analyze", "--app", App, "--max-files", "1");
        (await LoadAsync())!.Binaries[1].Limitations.Count(l => l == NativeAppRun.NotRepeated).Should().Be(1);
        await ExportAsync("native-report");
        (await File.ReadAllTextAsync(Path.Combine(Project, "output", "native-report.md"))).Should().Contain("yes, by static analysis, in an earlier run");
        await RunNativeAsync("analyze", "--app", App);
        (await LoadAsync())!.Binaries.Should().OnlyContain(b => !b.Limitations.Contains(NativeAppRun.NotRepeated));

        Put("lib.so", Elf("changed"));
        Put("main", Elf("c", type: 2));
        await RunNativeAsync("analyze", "--app", App, "--max-files", "0");
        (await LoadAsync())!.Binaries.Should().BeEmpty("the files changed");
        (await LoadAsync())!.OpenUnknowns.Should().BeEmpty();
    }

    private string CopyOf(string name) => Path.Combine(Project, "native", "app-binaries", name);

    /// <summary>Makes every copy to this path fail, on every system.</summary>
    private void BlockCopy(string name)
    {
        File.Delete(CopyOf(name));
        Directory.CreateDirectory(CopyOf(name));
    }

    /// <summary>Until the result is disposed, nobody can read the file: it is in use on Windows, and has no rights elsewhere.</summary>
    private static IDisposable MakeUnreadable(string path)
    {
        if (OperatingSystem.IsWindows())
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.None);
        return new Undo(() =>
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, mode);
        });
    }

    private sealed class Undo(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    /// <summary>Analyzes <c>main</c> and <c>lib.so</c>, with an open question about the second one.</summary>
    private async Task AnalyzeTwoFilesAsync()
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));
        Put("lib.so", Elf("https://lib.vendor.com/b"));
        await RunNativeAsync("analyze", "--app", App);
        await File.WriteAllTextAsync(Path.Combine(Project, "knowledge", NativeKnowledge.UnknownsFile), $$"""
            {"unknowns":[{"id":"1","question":"lib?","context":"{{NativeKnowledge.AppBinariesFolder}}lib.so","source":"zword"}]}
            """);
    }

    private async Task AssertLibraryIsKeptAsync(string reason)
    {
        var knowledge = (await LoadAsync())!;
        var kept = knowledge.Binaries.Single(b => knowledge.DisplayName(b) == "lib.so");
        kept.Urls.Should().ContainSingle();
        kept.Limitations.Should().ContainSingle(l => l.StartsWith("All results for this file", StringComparison.Ordinal)).Which.Should().Contain(reason);
        knowledge.OpenUnknowns.Should().ContainSingle(u => u.Question == "lib?");
    }

    private async Task AssertNextRunClearsTheRemarkAsync()
    {
        await RunNativeAsync("analyze", "--app", App);
        (await LoadAsync())!.Binaries.Should().HaveCount(2).And.OnlyContain(b => !b.Limitations.Any(l => l.StartsWith("All results", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_file_that_cannot_be_copied_keeps_its_results_and_questions()
    {
        await AnalyzeTwoFilesAsync();
        BlockCopy("lib.so");

        var app = NativeAppRun.Start(App, Project, 25, null, [], default);
        app.CopyFailures.Should().ContainSingle().Which.Should().StartWith("lib.so could not be copied: ");
        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);

        await AssertLibraryIsKeptAsync("could not analyze it again");
        Directory.Delete(CopyOf("lib.so"));
        await AssertNextRunClearsTheRemarkAsync();
    }

    [Fact]
    public async Task A_file_whose_analysis_fails_keeps_its_results_and_questions()
    {
        await AnalyzeTwoFilesAsync();
        var before = (await LoadAsync())!;
        var app = NativeAppRun.Start(App, Project, 25, before.Inventory, before.Binaries, default);
        var results = new NativeResults(Project, app, []);
        foreach (var copy in app.Copies)
        {
            var name = NativeKnowledge.AppBinariesFolder + Path.GetFileName(copy);
            if (Path.GetFileName(copy) == "lib.so")
            {
                app.RecordFailure(copy, new InvalidOperationException("damaged"));
                continue;
            }
            app.RecordResult(copy, name, "static analysis");
            await results.AddAsync(before.Binaries.Single(b => b.Path == name), default);
        }
        await results.SaveAsync(isFinished: true, default);

        await AssertLibraryIsKeptAsync("could not analyze it again: analysis failed (InvalidOperationException)");
        await AssertNextRunClearsTheRemarkAsync();
    }

    [UnreadableFileFact]
    public async Task A_file_that_cannot_be_opened_keeps_its_results_and_questions()
    {
        await AnalyzeTwoFilesAsync();

        using (MakeUnreadable(Path.Combine(App, "lib.so")))
        {
            (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);
            await AssertLibraryIsKeptAsync("not known whether they still fit");
        }
        await AssertNextRunClearsTheRemarkAsync();
    }

    [UnreadableFileFact]
    public async Task Results_of_another_application_are_not_shown_for_a_file_that_cannot_be_opened()
    {
        await AnalyzeTwoFilesAsync();
        var second = Path.Combine(_dir, "second");
        Directory.CreateDirectory(second);
        await File.WriteAllBytesAsync(Path.Combine(second, "main"), Elf("a", type: 2));
        await File.WriteAllBytesAsync(Path.Combine(second, "lib.so"), Elf("https://second.vendor.com/b"));

        using (MakeUnreadable(Path.Combine(second, "lib.so")))
            (await RunNativeAsync("analyze", "--app", second)).Should().Be(0);

        var knowledge = (await LoadAsync())!;
        knowledge.Binaries.Select(knowledge.DisplayName).Should().Equal("main");
        knowledge.Inventory!.Files.Single(f => f.Path == "lib.so").AnalyzedAs.Should().BeNull();
    }

    [Fact]
    public async Task A_changed_file_that_cannot_be_copied_does_not_keep_old_results()
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));
        await RunNativeAsync("analyze", "--app", App);
        Put("main", Elf("b", type: 2));
        BlockCopy("main");

        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);

        (await LoadAsync())!.Binaries.Should().BeEmpty();
        (await LoadAsync())!.Inventory!.Files.Single().NotAnalyzedReason.Should().NotBeNull();
    }

    [Fact]
    public async Task A_stopped_run_over_single_files_says_that_it_is_incomplete()
    {
        await CreateProjectAsync();
        Put("a.so", Elf("a"));
        Put("b.so", Elf("b"));
        string[] targets = ["native/binaries/a.so", "native/binaries/b.so"];
        await RunNativeAsync("analyze", "--binary", Path.Combine(App, "a.so"));
        File.Copy(Path.Combine(App, "b.so"), Path.Combine(Project, targets[1]));
        (await LoadAsync())!.Unfinished.Should().BeNull();

        // The process can end here at any time, without a chance to clean up.
        await new NativeResults(Project, null, targets).SaveAsync(isFinished: false, default);

        const string sentence = "An analysis is not finished: it was stopped, or is still going on. 2 files were not reached yet; 1 of them has results of an earlier run.";
        (await LoadAsync())!.Unfinished.Should().Be(sentence);
        foreach (var (command, file) in new[] { ("native-report", "native-report.md"), ("smart-client-prompt", "smart-client-prompt.md") })
        {
            await ExportAsync(command);
            (await File.ReadAllTextAsync(Path.Combine(Project, "output", file))).Should().Contain(sentence);
        }

        await RunNativeAsync("analyze", "--binary", Path.Combine(App, "a.so"));
        (await LoadAsync())!.Unfinished.Should().EndWith(" 1 file was not reached yet.", "the other file is still missing");
        await RunNativeAsync("analyze", "--binary", Path.Combine(App, "b.so"));
        (await LoadAsync())!.Unfinished.Should().BeNull();
    }

    [Fact]
    public async Task A_stopped_run_keeps_the_finished_files_and_says_that_it_is_incomplete()
    {
        await CreateProjectAsync();
        Put("main", Elf("https://main.vendor.com/a", type: 2));
        Put("b.so", Elf("https://b.vendor.com/b"));
        Put("c.so", Elf("https://c.vendor.com/c"));
        await RunNativeAsync("analyze", "--app", App, "--max-files", "2");

        var before = (await LoadAsync())!;
        var app = NativeAppRun.Start(App, Project, 25, before.Inventory, before.Binaries, default);
        var results = new NativeResults(Project, app, []);
        await results.SaveAsync(isFinished: false, default);
        // The process can end here at any time, without a chance to clean up.
        var first = app.Copies[0];
        app.RecordResult(first, NativeKnowledge.AppBinariesFolder + Path.GetFileName(first), "static analysis");
        await results.AddAsync(before.Binaries[0] with { Limitations = [] }, default);
        await results.SaveAsync(isFinished: false, default); // Right after another save, a result waits for the next one.

        var stopped = (await LoadAsync())!;
        stopped.Inventory!.IsUnfinished.Should().BeTrue();
        stopped.Binaries.Select(stopped.DisplayName).Should().Equal("main", "b.so");
        stopped.Binaries[1].Limitations.Should().Contain(l => l.Contains("did not reach this file"));
        stopped.Inventory.Files.Single(f => f.Path == "c.so").NotAnalyzedReason.Should().Be(AppInventory.NotReachedReason);
        (await ExportAsync("native-report")).Should().Be(0);
        (await File.ReadAllTextAsync(Path.Combine(Project, "output", "native-report.md"))).Should().Contain("is still going on. 2 files were not reached yet; 1 of them has results of an earlier run.");

        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);
        (await LoadAsync())!.Inventory!.IsUnfinished.Should().BeFalse();
        (await LoadAsync())!.Binaries.Should().HaveCount(3).And.OnlyContain(b => !b.Limitations.Any(l => l.StartsWith("All results", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Very_large_files_are_analyzed_last()
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));
        Put("a.so", Elf("b"));
        using (var large = new FileStream(Path.Combine(App, "main"), FileMode.Open))
            large.SetLength(33 * 1024 * 1024);

        var app = NativeAppRun.Start(App, Project, 25, null, [], default);

        app.Copies.Select(c => Path.GetFileName(c)).Should().Equal("a.so", "main");
        app.ToInventory(isFinished: false).Files[0].IsMain.Should().BeTrue("the order of the list does not change");
    }

    [Fact]
    public async Task Listing_only_keeps_results_of_unchanged_files()
    {
        await CreateProjectAsync();
        Put("main", Elf("https://a.vendor.com/a", type: 2));
        Put("same.so", Elf("b"));
        Put("changed.so", Elf("c"));
        Put("gone.so", Elf("d"));
        await RunNativeAsync("analyze", "--app", App);
        await File.WriteAllTextAsync(Path.Combine(Project, "knowledge", NativeKnowledge.UnknownsFile), $$"""
            {"unknowns":[
              {"id":"1","question":"same?","context":"{{NativeKnowledge.AppBinariesFolder}}same.so","source":"ghidra"},
              {"id":"2","question":"gone?","context":"{{NativeKnowledge.AppBinariesFolder}}gone.so","source":"ghidra"}]}
            """);

        Put("changed.so", Elf("e"));
        File.Delete(Path.Combine(App, "gone.so"));
        Put("new.so", Elf("f"));
        (await RunNativeAsync("analyze", "--app", App, "--max-files", "0")).Should().Be(0);

        var knowledge = (await LoadAsync())!;
        knowledge.Binaries.Select(knowledge.Label).Should().BeEquivalentTo("main", "same.so");
        knowledge.Inventory!.Files.Where(f => f.AnalyzedAs is not null).Select(f => f.Path).Should().BeEquivalentTo("main", "same.so");
        knowledge.OpenUnknowns.Select(u => u.Question).Should().BeEquivalentTo("same?");

        var inventory = Path.Combine(Project, "knowledge", NativeKnowledge.InventoryFile);
        await File.WriteAllTextAsync(inventory, "[]");
        (await RunNativeAsync("analyze", "--app", App)).Should().Be(1, "without the old list, unchanged files cannot be told");
        (await File.ReadAllTextAsync(inventory)).Should().Be("[]");
    }

    [Fact]
    public async Task Files_with_the_same_name_keep_their_copies()
    {
        await CreateProjectAsync();
        Put("main", Elf("m", type: 2));
        Put("b/core.so", Elf("https://b.vendor.com/x"));
        await RunNativeAsync("analyze", "--app", App);

        Put("a/core.so", Elf("https://a.vendor.com/x")); // sorts before the old one
        await RunNativeAsync("analyze", "--app", App, "--max-files", "2");

        var knowledge = (await LoadAsync())!;
        knowledge.Binaries.Skip(1).Select(b => (knowledge.DisplayName(b), b.Urls.Single().Url)).Should().BeEquivalentTo(
            [("a/core.so", "https://a.vendor.com/x"), ("b/core.so", "https://b.vendor.com/x")]);
        knowledge.Binaries.Select(b => b.Path).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_binary_named_app_does_not_collide_with_the_copies(bool binaryFirst)
    {
        await CreateProjectAsync();
        Put("app", Elf("a", type: 2));
        string[] single = ["analyze", "--binary", Path.Combine(App, "app")];
        string[] folder = ["analyze", "--app", App];

        (await RunNativeAsync(binaryFirst ? single : folder)).Should().Be(0);
        (await RunNativeAsync(binaryFirst ? folder : single)).Should().Be(0);

        (await LoadAsync())!.Binaries.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(NativeKnowledge.BinariesFile, "{ broken")]
    [InlineData(NativeKnowledge.BinariesFile, "[]")]
    [InlineData(NativeKnowledge.BinariesFile, """{"binaries":[{"path":"no other field"}]}""")]
    [InlineData(NativeKnowledge.UnknownsFile, "[]")]
    [InlineData(NativeKnowledge.UnknownsFile, """{"unknowns":{}}""")]
    public async Task Damaged_knowledge_stops_the_run_before_anything_changes(string file, string content)
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));
        var knowledge = Path.Combine(Project, "knowledge");
        await File.WriteAllTextAsync(Path.Combine(knowledge, file), content);
        await File.WriteAllTextAsync(Path.Combine(knowledge, NativeKnowledge.InventoryFile), "untouched");

        (await RunNativeAsync("analyze", "--app", App)).Should().Be(1);

        _error.Should().Contain(file).And.Contain("Nothing was analyzed").And.NotContain("Unexpected");
        (await File.ReadAllTextAsync(Path.Combine(knowledge, file))).Should().Be(content);
        (await File.ReadAllTextAsync(Path.Combine(knowledge, NativeKnowledge.InventoryFile))).Should().Be("untouched");
        Directory.Exists(Path.Combine(Project, "native", "app-binaries")).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Functions_of_an_earlier_run_stay_when_this_one_finds_none(bool app)
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));
        string[] run = app ? ["analyze", "--app", App] : ["analyze", "--binary", Path.Combine(App, "main")];
        await RunNativeAsync(run);
        var binary = (await LoadAsync())!.Binaries.Single() with
        {
            Functions = [new NativeFunction { Name = "open_port", EntryAddress = "0x10", Pseudocode = "return 1;" }],
            FunctionTotal = 9,
            Providers = ["zword"],
            Evidence = [new Evidence { Provider = "zword", Kind = EvidenceKind.Derivation }],
        };
        await File.WriteAllTextAsync(Path.Combine(Project, "knowledge", NativeKnowledge.BinariesFile),
            JsonSerializer.Serialize(new { binaries = new[] { binary } }, NativeBinaryAnalyzer.JsonOptions));

        (await RunNativeAsync(run)).Should().Be(0);
        await ExportAsync("native-report");
        await ExportAsync("smart-client-prompt");

        (await LoadAsync())!.Binaries.Single().Functions.Should().ContainSingle();
        foreach (var file in new[] { "native-report.md", "smart-client-prompt.md" })
        {
            (await File.ReadAllTextAsync(Path.Combine(Project, "output", file))).Should()
                .Contain("open_port").And.Contain("1 of 9 functions stored").And.Contain("from an earlier run on the same bytes");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Results_that_another_run_stored_in_the_meantime_stay(bool app)
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));
        var knowledge = Path.Combine(Project, "knowledge");
        var copies = Path.Combine(Project, "native", app ? "app-binaries" : "binaries", "main");
        Directory.CreateDirectory(Path.Combine(Project, "native"));

        Task<int> run;
        using (await KnowledgeLock.AcquireAsync("x", Path.Combine(Project, "native", "knowledge.lock"), TimeSpan.Zero, default))
        {
            run = Task.Run(() => app ? RunNativeAsync("analyze", "--app", App) : RunNativeAsync("analyze", "--binary", Path.Combine(App, "main")));
            // The copy is made after the run has read the old, empty knowledge.
            while (!File.Exists(copies))
                await Task.Delay(10);
            await File.WriteAllTextAsync(Path.Combine(knowledge, NativeKnowledge.BinariesFile),
                """{"binaries":[{"path":"native/binaries/other.so","sha256":"1","format":"elf"}]}""");
            await File.WriteAllTextAsync(Path.Combine(knowledge, NativeKnowledge.UnknownsFile),
                """{"unknowns":[{"id":"zword-failed-other.so","question":"q","source":"zword","context":"native/binaries/other.so"}]}""");
            run.IsCompleted.Should().BeFalse("the lock is held");
        }

        (await run).Should().Be(0);
        var stored = (await LoadAsync())!;
        stored.Binaries.Select(b => Path.GetFileName(b.Path)).Should().BeEquivalentTo("main", "other.so");
        stored.OpenUnknowns.Should().ContainSingle(u => u.Id == "zword-failed-other.so");
    }

    [Fact]
    public async Task Parallel_runs_lose_nothing()
    {
        await CreateProjectAsync();
        Put("main", Elf("m", type: 2));
        Put("lib.so", Elf("l"));
        var singles = Enumerable.Range(0, 6).Select(i => Path.Combine(_dir, $"s{i}.so")).ToList();
        foreach (var single in singles)
            await File.WriteAllBytesAsync(single, Elf(single));

        var exits = await Task.WhenAll(singles.Select(s => Task.Run(() => RunNativeAsync("analyze", "--binary", s)))
            .Append(Task.Run(() => RunNativeAsync("analyze", "--app", App))));

        exits.Should().OnlyContain(e => e == 0);
        (await LoadAsync())!.Binaries.Should().HaveCount(8);
        (await LoadAsync())!.Inventory!.Files.Should().HaveCount(2).And.OnlyContain(f => f.AnalyzedAs != null);
    }

    [Fact]
    public async Task Second_app_run_at_the_same_time_stops_before_it_changes_the_copies()
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));
        Directory.CreateDirectory(Path.Combine(Project, "native"));

        using (KnowledgeLock.AcquireForApp(Path.Combine(Project, "native")))
            (await RunNativeAsync("analyze", "--app", App)).Should().Be(1);

        _error.Should().Contain("Another --app run");
        Directory.Exists(Path.Combine(Project, "native", "app-binaries")).Should().BeFalse();
        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);
    }

    [Theory]
    [InlineData("found,nocode", null)]
    [InlineData("found,nothing", null)]
    [InlineData("nocode,nocode", null)]
    [InlineData("", null)]
    [InlineData("nothing,nocode", "did not find functions in any file with code")]
    [InlineData("found,failed", "failed on f1.dll")]
    [InlineData("nocode,failed", "failed on f1.dll")]
    [InlineData("found,crash", "could not be copied or analyzed: f1.dll")]
    [InlineData("crash", "could not be copied or analyzed: f0.dll")]
    public void Named_engine_fails_an_app_run_only_for_a_reason(string outcomes, string? expected)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        var files = outcomes.Split(',', StringSplitOptions.RemoveEmptyEntries).Select((o, i) => (Path: $"native/app-binaries/f{i}.dll", Outcome: o)).ToList();
        var results = files.Where(f => f.Outcome != "crash").Select(f => new NativeBinaryInfo
        {
            Path = f.Path,
            Sha256 = "1",
            Format = BinaryFormat.Pe,
            Engine = new EngineReport(f.Outcome switch
            {
                "found" => EngineOutcome.FunctionsFound,
                "nocode" => EngineOutcome.NoCode,
                "nothing" => EngineOutcome.NothingFound,
                _ => EngineOutcome.Failed,
            }, []),
        }).ToList();
        var crashed = files.Where(f => f.Outcome == "crash").Select(f => Path.GetFileName(f.Path)).ToList();

        var error = NativeCommand.AppEngineError(NativeEngine.Zword, results, crashed);

        if (expected is null)
            error.Should().BeNull();
        else
            error.Should().Contain(expected);
        NativeCommand.AppEngineError(NativeEngine.Auto, results, crashed).Should().BeNull();
    }

    [Fact]
    public async Task Renamed_copy_shows_its_real_name_and_never_its_folder()
    {
        await CreateProjectAsync();
        Put("private-a/core.so", Elf("a"));
        Put("private-b/core.so", Elf("b"));

        (await RunNativeAsync("analyze", "--binary", Path.Combine(App, "private-a", "core.so"), Path.Combine(App, "private-b", "core.so"))).Should().Be(0);
        await ExportAsync("native-report");
        await ExportAsync("smart-client-prompt");

        (await LoadAsync())!.Binaries.Should().OnlyContain(b => b.SourcePath != null);
        foreach (var file in new[] { "native-report.md", "smart-client-prompt.md" })
        {
            var text = await File.ReadAllTextAsync(Path.Combine(Project, "output", file));
            text.Should().Contain("core.so (stored as private-b_core.so)").And.NotContain("private-a").And.NotContainEquivalentOf("shared copy").And.NotContainEquivalentOf("isSharedCopy").And.NotContain(Path.GetFileName(_dir));
        }
    }

    [Fact]
    public async Task Named_engine_that_yields_nothing_fails_an_app_run_but_keeps_the_rest()
    {
        await CreateProjectAsync();
        Put("main", Elf("https://main.vendor.com/a", type: 2));

        (await RunAsync("native", "analyze", "--app", App, "--project", "demo", "--engine", "zword", "--zword-path", Path.Combine(_dir, "none"))).Should().Be(1);

        (await LoadAsync())!.Binaries.Single().Urls.Should().ContainSingle();
    }

    [Fact]
    public async Task Engine_paths_stay_out_of_everything_that_is_shared()
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));
        var path = Path.Combine(_dir, "jane.doe", "zword");

        (await RunAsync("native", "analyze", "--app", App, "--project", "demo", "--engine", "zword", "--zword-path", path)).Should().Be(1);
        await ExportAsync("native-report");
        await ExportAsync("smart-client-prompt");

        string[] files = ["knowledge/" + NativeKnowledge.BinariesFile, "knowledge/" + NativeKnowledge.UnknownsFile, "output/native-report.md", "output/smart-client-prompt.md"];
        foreach (var file in files)
            (await File.ReadAllTextAsync(Path.Combine(Project, file))).Should().NotContain("jane").And.Contain("zword not available");
    }

    [Theory]
    [InlineData(EngineOutcome.NoCode, false)]
    [InlineData(EngineOutcome.NothingFound, true)]
    [InlineData(EngineOutcome.Failed, true)]
    public void Named_engine_is_not_blamed_for_a_single_file_without_code(EngineOutcome outcome, bool failed)
    {
        var info = new NativeBinaryInfo { Path = "a", Sha256 = "1", Format = BinaryFormat.Pe, Engine = new EngineReport(outcome, []) };

        NativeCommand.EngineFailed(NativeEngine.Zword, info).Should().Be(failed);
        NativeCommand.EngineFailed(NativeEngine.Auto, info).Should().BeFalse();
    }

    [Fact]
    public async Task Nulls_in_knowledge_are_survived()
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));
        var knowledge = Path.Combine(Project, "knowledge");
        await File.WriteAllTextAsync(Path.Combine(knowledge, NativeKnowledge.BinariesFile),
            """{"binaries":[null,{"path":"native/binaries/x.so","sha256":"1","format":"elf","functions":[null],"exports":null,"limitations":[null,"kept"]}]}""");
        await File.WriteAllTextAsync(Path.Combine(knowledge, NativeKnowledge.UnknownsFile), """{"unknowns":[null]}""");
        await File.WriteAllTextAsync(Path.Combine(knowledge, NativeKnowledge.InventoryFile), """{"folder":"C:/x","files":null,"kindCounts":null,"mainSelection":null}""");

        (await ExportAsync("native-report")).Should().Be(0);
        (await ExportAsync("smart-client-prompt")).Should().Be(0);
        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);

        (await LoadAsync())!.Binaries.Should().HaveCount(2);
    }

    [Fact]
    public async Task Prybar_project_data_is_not_an_application()
    {
        await CreateProjectAsync();
        var projects = Path.Combine(_dir, "projects");

        foreach (var folder in new[] { projects, projects + Path.DirectorySeparatorChar, Project, Path.Combine(Project, "knowledge") })
            (await RunNativeAsync("analyze", "--app", folder)).Should().Be(1, folder);
        (await LoadAsync()).Should().BeNull();

        Put("main", Elf("a", type: 2));
        (await RunNativeAsync("analyze", "--app", _dir)).Should().Be(0, "a folder around the projects is fine");
        (await LoadAsync())!.Binaries.Should().ContainSingle();
    }

    private Task<int> ExportAsync(string command, params string[] args) =>
        RunAsync(["export", command, "--project", "demo", .. args]);

    [Fact]
    public async Task Native_only_project_gets_a_prompt_and_a_report()
    {
        await CreateProjectAsync();
        (await ExportAsync("native-report")).Should().Be(1, "there is no knowledge yet");
        Put("main", Elf("a", type: 2));
        await RunNativeAsync("analyze", "--app", App);

        (await ExportAsync("smart-client-prompt")).Should().Be(0);
        (await ExportAsync("native-report")).Should().Be(0);

        var prompt = await File.ReadAllTextAsync(Path.Combine(Project, "output", "smart-client-prompt.md"));
        prompt.Should().Contain("client for this native application").And.Contain("## Native Code Findings").And.Contain("P/Invoke");
        (await File.ReadAllTextAsync(Path.Combine(Project, "output", "native-report.md"))).Should().Contain("# Demo: what its files show");
    }

    [Fact]
    public async Task Prompt_of_a_web_and_ble_project_is_unchanged()
    {
        await CreateProjectAsync();
        var knowledge = Path.Combine(Project, "knowledge");
        await File.WriteAllTextAsync(Path.Combine(knowledge, "endpoints.json"), """{"endpoints":[{"sig":"GET /a"}]}""" + "\n");
        await File.WriteAllTextAsync(Path.Combine(knowledge, "dependencies.json"), "{}" + "\n");
        await File.WriteAllTextAsync(Path.Combine(knowledge, "protocols.json"), """{"p":1}""" + "\n");
        await File.WriteAllTextAsync(Path.Combine(knowledge, "bluetooth.json"), """{"services":["180A"]}""" + "\n");
        await File.WriteAllTextAsync(Path.Combine(knowledge, "protocol-summary.md"), "# sum" + "\n");
        await File.WriteAllTextAsync(Path.Combine(Project, "output", "api.yaml"), "openapi: 3.1.0" + "\n");

        (await ExportAsync("smart-client-prompt")).Should().Be(0);

        var prompt = await File.ReadAllTextAsync(Path.Combine(Project, "output", "smart-client-prompt.md"));
        prompt.ReplaceLineEndings("\n").Should().Be(HybridPrompt.ReplaceLineEndings("\n") + "\n");
    }

    /// <summary>What the command writes for a project without native knowledge.</summary>
    private const string HybridPrompt = """
            # Client Generation Request — Demo

            Generate a complete, production-ready **C#** client for this hybrid (REST API + BLE).

            ## BLE Protocol

            Entries with confidence `low` are unverified numbers from the code. Do not build on them.

            ```json
            {"services":["180A"]}

            ```

            ## BLE Protocol Summary

            # sum


            ## API Endpoints

            ```json
            {"endpoints":[{"sig":"GET /a"}]}

            ```

            ## OpenAPI Specification

            ```yaml
            openapi: 3.1.0

            ```

            ## Auth Chains & Dependencies

            ```json
            {}

            ```

            ## Streaming Protocols

            ```json
            {"p":1}

            ```

            ## Client Requirements

            - Language: **C#**
            - Async/await for all operations
            - Strongly-typed methods for every discovered command/endpoint
            - Event-driven architecture with typed callbacks for all response/notification types
            - BLE connection lifecycle: scan, connect, discover services, enable notifications, handshake
            - Thread-safe BLE command queue (writes must be serialized)
            - Reconnection logic with exponential backoff
            - Configurable base URL and authentication (API key, OAuth, cookies)
            - Retry logic with exponential backoff
            - Typed request/response models for all endpoints
            - Proper error handling with typed exceptions
            - XML doc comments / docstrings on all public members
            - Follow idiomatic patterns for the target language

            Generate the complete client code now.
            """;

    /// <summary>Writes one source file, or fails.</summary>
    private sealed class FakeIlspy : IIlspyRunner
    {
        public string ExecutablePath => "ilspycmd";
        public bool Fails { get; set; }
        public int Decompiled { get; private set; }

        public async Task<IlspyRunResult> RunAsync(IReadOnlyList<string> arguments, string? outputDirectory, TimeSpan timeout, CancellationToken ct = default)
        {
            if (arguments.Contains("--version"))
                return new IlspyRunResult(0, "ilspycmd: 9.1.0.1", "");
            if (Fails)
                return new IlspyRunResult(70, "", "cannot read it");
            Decompiled++;
            await File.WriteAllTextAsync(Path.Combine(outputDirectory!, "Client.cs"), "using System.Net.Http; HttpClient http; http.PostAsync(\"/api/orders?token=FakeQuery99\", x);\n", ct);
            await File.WriteAllTextAsync(Path.Combine(outputDirectory!, "Shop.csproj"), "<Project />", ct);
            return new IlspyRunResult(0, "", "");
        }
    }

    private static byte[] Asar(string script)
    {
        var json = Encoding.ASCII.GetBytes(("{\"files\":{\"main.js\":{\"offset\":\"0\",\"size\":" + script.Length + "}}}").PadRight(80));
        using var stream = new MemoryStream();
        foreach (var number in new[] { 4, json.Length + 8, json.Length + 4, json.Length })
            stream.Write(BitConverter.GetBytes(number));
        stream.Write(json);
        stream.Write(Encoding.ASCII.GetBytes(script));
        return stream.ToArray();
    }

    private void PutMixedApp()
    {
        Put("shop", Elf("https://main.vendor.com/a", type: 2));
        Put("Shop.dll", File.ReadAllBytes(typeof(NativeAppCommandTests).Assembly.Location));
        Put("resources/app.asar", Asar("fetch(\"https://js.vendor.com/v1/a\")"));
        Put("demo.apk", [(byte)'P', (byte)'K', 3, 4, 0, 0, 0, 0]);
    }

    private Task<int> RunMixedAsync(params string[] args) => RunAsync(["native", "analyze", "--app", App, "--project", "demo", .. args]);

    [Fact]
    public async Task Each_kind_goes_to_its_analyzer_and_an_apk_to_the_apk_commands()
    {
        await CreateProjectAsync();
        PutMixedApp();
        File.Delete(Path.Combine(App, "shop")); // Its result would depend on an installed decompiler.

        (await RunMixedAsync()).Should().Be(0);

        var knowledge = (await LoadAsync())!;
        knowledge.Inventory!.Files.ToDictionary(f => f.Path, f => f.AnalyzedBy).Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["Shop.dll"] = "dotnet-metadata, ilspycmd",
            ["resources/app.asar"] = "asar-reader, js-analysis",
            ["demo.apk"] = null,
        });
        knowledge.Binaries.SelectMany(b => b.Urls).Should().Contain(u => u.Url == "https://js.vendor.com/v1/a" && u.HttpMethod == "GET")
            .And.Contain(u => u.Url == "/api/orders?token=FakeQuery99" && u.HttpMethod == "POST", "stored knowledge stays raw");
        knowledge.OpenUnknowns.Should().ContainSingle().Which.SuggestedAction.Should().Contain("prybar apk decompile --project demo");
        NativeAppRun.DescribeAnalyzers(knowledge.Inventory).Should().Contain(l => l.StartsWith("Shop.dll [.NET] -> dotnet-metadata")).And.Contain(l => l.Contains("demo.apk [Android] -> not read: ") && l.Contains("jadx"));

        (await ExportAsync("native-report")).Should().Be(0);
        (await File.ReadAllTextAsync(Path.Combine(Project, "output", "native-report.md"))).Should().Contain("POST /api/orders").And.NotContain("FakeQuery99");

        // The project now holds this APK, decompiled by jadx.
        Directory.CreateDirectory(Path.Combine(Project, "apk", "decompiled"));
        File.Copy(Path.Combine(App, "demo.apk"), Path.Combine(Project, "apk", "app.apk"));
        await File.WriteAllTextAsync(Path.Combine(Project, "apk", "decompiled", "A.java"), "x");
        (await RunMixedAsync()).Should().Be(0);
        knowledge = (await LoadAsync())!;
        knowledge.Inventory!.Files.Single(f => f.Path == "demo.apk").AnalyzedBy.Should().Contain("jadx");
        knowledge.OpenUnknowns.Should().BeEmpty("the question about the APK is answered");
        _ilspy.Decompiled.Should().Be(1, "the source of the same bytes is used again");
    }

    [Fact]
    public async Task Without_external_tools_every_kind_still_gives_results()
    {
        await CreateProjectAsync();
        PutMixedApp();

        (await RunMixedAsync("--engine", "none")).Should().Be(0);

        var knowledge = (await LoadAsync())!;
        knowledge.Inventory!.Files.ToDictionary(f => f.Path, f => f.AnalyzedBy).Should().Contain("shop", "static analysis").And.Contain("Shop.dll", "dotnet-metadata");
        knowledge.Binaries.Single(b => b.Kind == AppFileKind.DotNet).Types.Should().NotBeEmpty();
        knowledge.OpenUnknowns.Should().Contain(u => u.Source == DotNetAnalyzer.IlspyProvider && u.SuggestedAction!.Contains("without --engine none") && !u.SuggestedAction.Contains("install"));
        knowledge.Binaries.SelectMany(b => b.Limitations).Should().NotContain(l => l.Contains("dotnet tool install"));
        _ilspy.Decompiled.Should().Be(0);
    }

    [Fact]
    public async Task A_failing_ilspycmd_keeps_the_facts_and_the_question_is_closed_when_it_works()
    {
        await CreateProjectAsync();
        PutMixedApp();
        File.Delete(Path.Combine(App, "shop"));
        _ilspy.Fails = true;

        (await RunMixedAsync()).Should().Be(0);
        (await LoadAsync())!.OpenUnknowns.Should().Contain(u => u.Source == DotNetAnalyzer.IlspyProvider && u.Question.Contains("cannot read it"));

        _ilspy.Fails = false;
        (await RunMixedAsync()).Should().Be(0);
        (await LoadAsync())!.OpenUnknowns.Should().OnlyContain(u => u.Source == NativeKnowledge.InventorySource);
    }

    [Fact]
    public async Task Files_over_the_limit_keep_earlier_results_and_raise_a_question()
    {
        await CreateProjectAsync();
        PutMixedApp();
        await RunMixedAsync("--engine", "none");

        (await RunMixedAsync("--engine", "none", "--max-files", "0")).Should().Be(0);

        var knowledge = (await LoadAsync())!;
        knowledge.Binaries.Should().HaveCount(3);
        knowledge.Inventory!.Files.Where(f => f.Kind != AppFileKind.Android).Should().OnlyContain(f => f.FromEarlierRun && f.AnalyzedBy != null);
    }

    [Fact]
    public async Task An_unpacked_electron_application_is_read_as_one()
    {
        await CreateProjectAsync();
        Put("chrome_100_percent.pak", [1]);
        Put("resources/app/package.json", "{}"u8.ToArray());
        Put("resources/app/main.js", "fetch(\"https://js.vendor.com/v1/a\")"u8.ToArray());
        Put("resources/app/node_modules/x/i.js", "1"u8.ToArray());

        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);

        var knowledge = (await LoadAsync())!;
        var binary = knowledge.Binaries.Should().ContainSingle().Which;
        binary.Kind.Should().Be(AppFileKind.ElectronFolder);
        binary.Urls.Should().ContainSingle().Which.SourceFile.Should().Be("main.js");
        var files = knowledge.Inventory!.Files.ToDictionary(f => f.Path);
        files["resources/app/main.js"].AnalyzedAs.Should().Be(binary.Path);
        files["resources/app/node_modules/x/i.js"].NotAnalyzedReason.Should().Contain("node_modules");

        // Results stay as long as the scripts are the same.
        await RunNativeAsync("analyze", "--app", App, "--max-files", "0");
        (await LoadAsync())!.Binaries.Single().Limitations.Should().Equal([.. binary.Limitations, NativeAppRun.NotRepeated]);
        Put("resources/app/main.js", "changed"u8.ToArray());
        await RunNativeAsync("analyze", "--app", App, "--max-files", "0");
        (await LoadAsync())!.Binaries.Should().BeEmpty();
    }

    [Fact]
    public async Task A_program_with_the_name_of_a_script_is_analyzed_as_a_program()
    {
        await CreateProjectAsync();
        Put("chrome_100_percent.pak", [1]);
        Put("resources/app/package.json", "{}"u8.ToArray());
        Put("resources/app/main.js", "fetch(\"/api/a\")"u8.ToArray());
        Put("resources/app/own.js", Elf("https://own.vendor.com/a"));
        Put("resources/app/node_modules/x/native.js", Elf("https://native.vendor.com/a"));

        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);

        var knowledge = (await LoadAsync())!;
        knowledge.Binaries.Should().HaveCount(3);
        knowledge.Inventory!.Files.Where(f => f.Kind == AppFileKind.Native).Should().HaveCount(2).And.OnlyContain(f => f.AnalyzedBy == "static analysis" && f.NotAnalyzedReason == null);
    }

    [Fact]
    public async Task Source_of_a_changed_file_is_replaced()
    {
        await CreateProjectAsync();
        PutMixedApp();
        File.Delete(Path.Combine(App, "shop"));
        await RunMixedAsync();
        var folder = Path.Combine(Project, "native", "source", "Shop.dll");
        var first = Directory.EnumerateDirectories(folder).Single();

        Put("Shop.dll", await File.ReadAllBytesAsync(typeof(NativeKnowledge).Assembly.Location));
        await RunMixedAsync();
        Directory.EnumerateDirectories(folder).Should().ContainSingle().Which.Should().NotBe(first);

        File.Delete(Path.Combine(App, "Shop.dll"));
        await RunMixedAsync();
        Directory.Exists(folder).Should().BeFalse();
    }

    /// <summary>A clock that stands still between saves, and whose timers end at once.</summary>
    private sealed class SlowSaves : TimeProvider
    {
        private long _now = 1;
        public TimeSpan Step { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Add(ref _now, Step.Ticks);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => base.CreateTimer(callback, state, TimeSpan.Zero, period);
    }

    [Fact]
    public async Task A_finished_file_is_saved_while_the_next_one_takes_long()
    {
        await CreateProjectAsync();
        NativeBinaryInfo Result(string name) => new() { Path = "native/binaries/" + name, Sha256 = new string('a', 64), Format = BinaryFormat.Elf };
        Directory.CreateDirectory(Path.Combine(Project, "native"));
        var time = new SlowSaves { Step = TimeSpan.FromSeconds(1) };
        var results = new NativeResults(Project, null, [], time: time);
        await results.AddAsync(Result("a.so"), default);
        time.Step = TimeSpan.Zero;
        await results.AddAsync(Result("app.asar"), default);
        results.Unsaved.Should().Be(1, "the save before was slow");

        var next = new TaskCompletionSource<NativeBinaryInfo>();
        var waiting = results.WhileAsync(next.Task, default);
        for (var i = 0; i < 200 && results.Unsaved > 0; i++)
            await Task.Delay(20);

        waiting.IsCompleted.Should().BeFalse();
        (await LoadAsync())!.Binaries.Select(b => b.Path).Should().Contain("native/binaries/app.asar");
        next.SetResult(Result("c.so"));
        (await waiting).Path.Should().Be("native/binaries/c.so");
    }

    [Fact]
    public async Task Search_reads_the_stored_source_and_says_what_it_did_not_search()
    {
        await CreateProjectAsync();
        PutMixedApp();
        File.Delete(Path.Combine(App, "shop"));
        await RunMixedAsync();
        var binaries = (await LoadAsync())!.Binaries;

        var search = new SourceSearch(Project, binaries, "API/orders", line => line);
        search.Find(default).Should().ContainSingle().Which.Should().Match<(string Binary, string Kind, string Value)>(h => h.Binary == "Shop.dll" && h.Kind == "source" && h.Value.StartsWith("Client.cs:1: ") && h.Value.Contains("/api/orders"));
        search.Gaps.Should().BeEmpty();

        var outside = new SourceSearch(Project, [binaries[0] with { SourceFolder = "../../app" }], "x", line => line);
        outside.Find(default).Should().BeEmpty();
        outside.Gaps.Should().ContainSingle();
        NativeCommand.SearchGaps(binaries[0] with { UnreadLibraries = ["vendor.net.dll"] }).Should().Contain(g => g.Contains("not searched: vendor.net.dll"));


        (await RunAsync("native", "search", "--project", "demo", "--query", "orders")).Should().Be(0);
    }

    [Fact]
    public async Task Empty_folders_and_damaged_archives_are_not_passed_over()
    {
        await CreateProjectAsync();
        var target = Path.Combine(_dir, "projects", "demo");
        NativeAppRun.Start(App, target, 25, null, [], default).Describe().Should().StartWith("Nothing was found");
        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);

        Put("resources/app.asar", [1, 2, 3, 4]);
        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);
        (await LoadAsync())!.OpenUnknowns.Should().ContainSingle().Which.Question.Should().Contain("resources/app.asar").And.Contain("damaged");
    }

    [Fact]
    public async Task An_unpacked_electron_application_states_its_packages()
    {
        await CreateProjectAsync();
        Put("chrome_100_percent.pak", [1]);
        Put("resources/app/package.json", """{"name":"shop","dependencies":{"axios":"1"}}"""u8.ToArray());

        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);

        (await LoadAsync())!.Binaries.Should().ContainSingle().Which.Package!.Dependencies.Should().Equal(new PackageDependency("axios", "1"));
    }

    /// <summary>Without native code, which a decompiler on this computer would read.</summary>
    private void PutManagedApp()
    {
        PutMixedApp();
        File.Delete(Path.Combine(App, "shop"));
    }

    [Fact]
    public async Task Search_hides_credentials_as_an_export_does()
    {
        await CreateProjectAsync();
        PutManagedApp();
        await RunMixedAsync();
        var client = Directory.EnumerateFiles(Path.Combine(Project, "native", "source"), "Client.cs", SearchOption.AllDirectories).Single();
        await File.AppendAllTextAsync(client, """
            string orders1 = "AKIAIOSFODNN7EXAMPLE";
            string orders2 = "password=hunter2-orders";
            string orders3 = "Server=db;User=shop;Password=Tr0ub4dor&3;";
            [DefaultSettingValue("hunter2-setting")]
            public string OrdersPassword => (string)this["OrdersPassword"];
            """);

        async Task<string> SearchAsync(string query) => string.Join('\n', await NativeCommand.SearchAsync(_services, "demo", query, 50, default));

        var output = await SearchAsync("orders");

        output.Should().Contain("Client.cs:1").And.Contain("/api/orders").And.Contain("string orders3").And.Contain("that a credential was hidden");
        output.Should().NotContain("FakeQuery99").And.NotContain("AKIAIOSFODNN7EXAMPLE").And.NotContain("hunter2").And.NotContain("Tr0ub4dor");
        (await SearchAsync("DefaultSettingValue")).Should().Contain("[DefaultSettingValue(\"[REDACTED]\")]").And.NotContain("hunter2");

        // The stored function has a credential that only the pseudocode names.
        var knowledge = (await LoadAsync())!;
        var binary = knowledge.Binaries[0] with { Functions = [new NativeFunction { Name = "sign_in", EntryAddress = "0x10", Pseudocode = "password = \"hunter2x\"; puts(\"hello you\");", ReferencedStrings = ["hunter2x", "hello you"] }] };
        await File.WriteAllTextAsync(Path.Combine(Project, "knowledge", NativeKnowledge.BinariesFile), JsonSerializer.Serialize(new { binaries = new[] { binary } }, NativeBinaryAnalyzer.JsonOptions));
        (await SearchAsync("hunter2x")).Should().Contain("No matches");
        (await SearchAsync("hello you")).Should().Contain("hello you");
        var function = string.Join('\n', await NativeCommand.DescribeFunctionAsync(_services, "demo", "sign_in", null, null, TimeSpan.FromMinutes(1), default));
        function.Should().Contain("hello you").And.Contain("that a credential was hidden").And.NotContain("hunter2x");
        string.Join('\n', await NativeCommand.DescribeFunctionAsync(_services, "demo", "gone", null, null, TimeSpan.FromMinutes(1), default)).Should().Contain("no function named 'gone'").And.NotContain("credential");
        (await SearchAsync("NativeAppCommandTests")).Should().NotContain("credential was hidden");
    }

    [Fact]
    public async Task Search_hides_stored_secrets_by_their_value()
    {
        var redactor = new TrafficRedactor([new("SHOP_KEY", "plain-words-only")]);

        redactor.RedactFound("source", "Open(\"plain-words-only\");").Should().Contain("[REDACTED:SHOP_KEY]");
        redactor.RedactFound("url", "https://a.test/plain-words-only/b").Should().NotContain("plain-words-only");
        redactor.RedactFound("function", "plain-words-only").Should().NotContain("plain-words-only");
        redactor.RedactFound("string", "plain-words-only").Should().Contain("REDACTED");
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_type_name_leads_to_its_source_file()
    {
        await CreateProjectAsync();
        PutManagedApp();
        await RunMixedAsync();
        var binary = (await LoadAsync())!.Binaries.Single(b => b.Kind == AppFileKind.DotNet);
        var folder = Path.Combine(Project, binary.SourceFolder!);
        void Source(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, path))!);
            File.WriteAllText(Path.Combine(folder, path), text);
        }
        Source("Shop/Order.cs", "namespace Shop;\npublic class Order { class Line { } }");
        Source("Shop.Views/Order.cs", "namespace Shop.Views\n{ class Order<T> { } }");
        binary = binary with { Types = [new("Shop.Order", "class"), new("Shop.Views.Order`1", "class"), new("Shop.Order.Line", "class"), new("Shop.Gone", "enum")] };
        IReadOnlyList<string> Find(string name, NativeBinaryInfo? from = null) => DotNetTypeSource.Find(Project, from ?? binary, name, default);

        Find("shop.order").Should().Equal($"Shop.dll: Shop.Order is a .NET class, not a function. Its C# source: {binary.SourceFolder}/Shop/Order.cs");
        Find("Order").Should().HaveCount(2).And.Contain(l => l.EndsWith("/Shop.Views/Order.cs"));
        Find("Line").Should().ContainSingle(l => l.EndsWith("/Shop/Order.cs"));
        Find("Gone").Should().ContainSingle(l => l.Contains("was not found by its name"));
        Find("rder").Should().BeEmpty();
        Find("Order", binary with { SourceFolder = "../../app" }).Should().OnlyContain(l => l.Contains("not in the project any more"));
        Find("Gone", binary with { SourceFolder = null }).Should().ContainSingle(l => l.Contains("There is no C# source"));

        var lookup = new NativeFunctionLookup(Project, null, null, TimeSpan.FromMinutes(1));
        (await lookup.FindAsync([binary], "Shop.Order", null, default)).Should().BeEmpty();
        (lookup.IsType, lookup.Misses.Count).Should().Be((true, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_without_files_does_not_remove_earlier_results(bool other)
    {
        await CreateProjectAsync();
        PutManagedApp();
        await RunMixedAsync();
        var before = await LoadAsync();
        var source = Directory.EnumerateFiles(Path.Combine(Project, "native", "source"), "*.cs", SearchOption.AllDirectories).Single();
        var folder = other ? Path.Combine(_dir, "unmounted") : App;
        if (!other)
            Directory.Delete(App, recursive: true);
        Directory.CreateDirectory(folder);

        (await RunNativeAsync("analyze", "--app", folder)).Should().Be(1);

        _error.Should().Contain("holds no files").And.Contain("--accept-missing").And.Contain("Nothing was analyzed or changed");
        (await LoadAsync()).Should().BeEquivalentTo(before);
        File.Exists(source).Should().BeTrue();

        (await RunNativeAsync("analyze", "--app", folder, "--accept-missing")).Should().Be(0);
        (await LoadAsync())!.Binaries.Should().BeEmpty();
        File.Exists(source).Should().BeFalse();
    }

    [Fact]
    public async Task A_folder_that_lost_most_of_its_files_does_not_remove_earlier_results()
    {
        await CreateProjectAsync();
        PutManagedApp();
        Put("resources/second.asar", Asar("fetch(\"/b\")"));
        await RunMixedAsync();
        File.Delete(Path.Combine(App, "resources/second.asar"));
        File.Delete(Path.Combine(App, "Shop.dll"));

        (await RunMixedAsync()).Should().Be(1);
        _error.Should().Contain("2 of the 3 files that were analyzed");
        (await LoadAsync())!.Binaries.Should().HaveCount(3);

        // A new version that has its files in another folder.
        Put("v2/Shop.dll", await File.ReadAllBytesAsync(typeof(NativeAppCommandTests).Assembly.Location));
        (await RunMixedAsync()).Should().Be(0);
        (await LoadAsync())!.Binaries.Should().HaveCount(2);
    }

    [UnreadableFileFact]
    public async Task Files_in_a_folder_that_cannot_be_read_keep_their_results()
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));
        Put("plugins/one.so", Elf("https://one.vendor.com/a"));
        Put("plugins/deep/two.so", Elf("https://two.vendor.com/a"));
        await RunNativeAsync("analyze", "--app", App);

        using (MakeFolderUnreadable(Path.Combine(App, "plugins")))
            (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);

        var knowledge = (await LoadAsync())!;
        knowledge.Binaries.Select(knowledge.DisplayName).Should().BeEquivalentTo("main", "plugins/one.so", "plugins/deep/two.so");
        knowledge.Binaries.Count(b => b.Limitations.Any(l => l.Contains("not known whether they still fit", StringComparison.Ordinal))).Should().Be(2);
        await RunNativeAsync("analyze", "--app", App);
        (await LoadAsync())!.Binaries.Should().HaveCount(3).And.OnlyContain(b => !b.Limitations.Any(l => l.StartsWith("All results", StringComparison.Ordinal)));
    }

    private static Undo MakeFolderUnreadable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
            return new Undo(() =>
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            });
        }
        var folder = new DirectoryInfo(path);
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        Change(add: true);
        return new Undo(() => Change(add: false));

        void Change(bool add)
        {
            if (!OperatingSystem.IsWindows())
                return;
            var rights = folder.GetAccessControl();
            if (add)
                rights.AddAccessRule(rule);
            else
                rights.RemoveAccessRule(rule);
            folder.SetAccessControl(rights);
        }
    }

    [Fact]
    public async Task A_save_that_fails_keeps_the_results_for_the_next_one()
    {
        await CreateProjectAsync();
        Directory.CreateDirectory(Path.Combine(Project, "native"));
        NativeBinaryInfo Result(string name) => new() { Path = "native/binaries/" + name, Sha256 = new string('a', 64), Format = BinaryFormat.Elf };
        var results = new NativeResults(Project, null, []) { Patience = TimeSpan.FromMilliseconds(200), ShortPatience = TimeSpan.Zero };
        var path = Path.Combine(Project, "knowledge", NativeKnowledge.BinariesFile);

        await File.WriteAllTextAsync(path, "{}");

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await results.AddAsync(Result("a.so"), default);
            (await results.TrySaveAsync(TimeSpan.Zero, default)).Should().BeFalse();
            results.Unsaved.Should().Be(1);
            (await FluentActions.Awaiting(() => results.SaveAsync(isFinished: true, default)).Should().ThrowAsync<CliException>())
                .Which.Message.Should().Contain("another program has it open").And.Contain("1 finished result is not saved").And.NotContain("Repair");
        }

        await results.SaveAsync(isFinished: true, default);
        results.Unsaved.Should().Be(0);
        (await LoadAsync())!.Binaries.Should().ContainSingle();
    }

    [Fact]
    public async Task Knowledge_that_is_open_elsewhere_is_not_called_damaged()
    {
        await AnalyzeTwoFilesAsync();

        using (new FileStream(Path.Combine(Project, "knowledge", NativeKnowledge.BinariesFile), FileMode.Open, FileAccess.Read, FileShare.None))
            (await RunNativeAsync("analyze", "--app", App)).Should().Be(1);

        _error.Should().Contain("another program has it open").And.Contain("Nothing was analyzed").And.NotContain("Repair").And.NotContain("Unexpected");
    }
}
