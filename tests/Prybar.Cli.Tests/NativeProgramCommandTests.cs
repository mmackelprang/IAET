using System.CommandLine;
using System.Security.Cryptography;
using System.Text;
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

/// <summary>Runs <c>native analyze --program</c> on small .NET files in a folder with files of others.</summary>
public sealed class NativeProgramCommandTests : IDisposable
{
    private const string Settings = """<configuration><connectionStrings><add name="Shop" connectionString="Server=db;User=shop;Password=Tr0ub4dor&amp;3;" /></connectionStrings></configuration>""";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "prybar-program-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;
    private readonly FakeIlspy _ilspy = new();
    private string _error = string.Empty;

    public NativeProgramCommandTests()
    {
        Directory.CreateDirectory(App);
        _services = new ServiceCollection().AddPrybarProjects(Path.Combine(_dir, "projects")).AddSingleton<IIlspyRunner>(_ilspy).BuildServiceProvider();
        new ProjectStore(Path.Combine(_dir, "projects")).CreateAsync(new ProjectConfig
        {
            Name = "demo",
            DisplayName = "Demo",
            TargetType = TargetType.Desktop,
            EntryPoints = [new EntryPoint { Url = "file://demo", Label = "Main" }],
        }).GetAwaiter().GetResult();
    }

    private string App => Path.Combine(_dir, "app");
    private string Project => Path.Combine(_dir, "projects", "demo");
    private string Knowledge => Path.Combine(Project, "knowledge");

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private string Put(string path, byte[] content)
    {
        var full = Path.Combine(App, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
        return full;
    }

    private string PutAssembly(string file, params string[] references) => Put(file, TestAssembly.Create(Path.GetFileNameWithoutExtension(file), references));

    /// <summary>A program of three files with settings, and two files of others.</summary>
    private string PutSharedFolder()
    {
        PutAssembly("B.dll", "C");
        PutAssembly("C.dll");
        PutAssembly("D.exe", "E");
        PutAssembly("E.dll", "../outside");
        Put("A.exe.config", Encoding.UTF8.GetBytes(Settings));
        return PutAssembly("A.exe", "B");
    }

    private async Task<int> RunAsync(params string[] args)
    {
        using var error = new StringWriter();
        var root = new RootCommand { NativeCommand.Create(_services), ExportCommand.Create(_services) };
        var exit = await CliRunner.RunAsync(root, args, _services.GetRequiredService<IProjectStore>(), error);
        _error = error.ToString();
        return exit;
    }

    private Task<int> AnalyzeAsync(params string[] args) => RunAsync(["native", "analyze", "--project", "demo", .. args]);

    private async Task<NativeKnowledge> LoadAsync() => (await NativeKnowledge.LoadAsync(Knowledge))!;

    private Dictionary<string, string> KnowledgeBytes() => Directory.EnumerateFiles(Knowledge).ToDictionary(f => Path.GetFileName(f), f => Convert.ToHexString(File.ReadAllBytes(f)));

    private async Task AssertRefusedAsync(string message, params string[] args)
    {
        var before = KnowledgeBytes();
        (await AnalyzeAsync(args)).Should().Be(1);
        _error.Should().Contain(message).And.NotContain("Unexpected");
        KnowledgeBytes().Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task One_program_of_a_shared_folder_is_analyzed_alone()
    {
        (await AnalyzeAsync("--program", PutSharedFolder())).Should().Be(0);

        var knowledge = await LoadAsync();
        var inventory = knowledge.Inventory!;
        inventory.Files.Select(f => f.Path).Should().Equal("A.exe", "B.dll", "C.dll", "A.exe.config");
        inventory.Files.Where(f => f.IsMain).Select(f => f.Path).Should().Equal("A.exe");
        (inventory.Program, inventory.OtherFiles, inventory.TotalFiles).Should().Be(("A.exe", 2, 4));
        knowledge.Binaries.Select(knowledge.DisplayName).Should().Equal("A.exe", "B.dll", "C.dll");
        knowledge.Binaries.Should().OnlyContain(b => b.SourceFolder != null);
        foreach (var file in Directory.EnumerateFiles(Knowledge))
            (await File.ReadAllTextAsync(file)).Should().NotContain("D.exe").And.NotContain("E.dll").And.NotContain("Tr0ub4dor");
        Directory.EnumerateFiles(Path.Combine(Project, "native"), "*", SearchOption.AllDirectories).Should().NotContain(f => Path.GetFileName(f) == "D.exe" || Path.GetFileName(f) == "E.dll");

        var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Settings)));
        inventory.SettingsSha256.Should().Be(sha);
        inventory.SettingsCopy.Should().Be($"native/settings/{sha[..16]}-A.exe.config");
        (await File.ReadAllTextAsync(Path.Combine(Project, inventory.SettingsCopy!))).Should().Be(Settings);

        // ILSpy got the files of the program, although E.dll would make the whole folder unsafe.
        _ilspy.References.Should().HaveCount(3).And.OnlyContain(r => r == "A.exe,B.dll,C.dll");
        Directory.EnumerateFileSystemEntries(Path.Combine(Project, "native", "work")).Should().BeEmpty();
    }

    [Fact]
    public async Task The_report_and_the_prompt_say_that_other_files_were_not_read()
    {
        await AnalyzeAsync("--program", PutSharedFolder());

        (await RunAsync("export", "native-report", "--project", "demo")).Should().Be(0);
        (await RunAsync("export", "smart-client-prompt", "--project", "demo")).Should().Be(0);

        var report = await File.ReadAllTextAsync(Path.Combine(Project, "output", "native-report.md"));
        report.Split('\n').Take(4).Should().Contain("Program: A.exe. 2 other files in the same folder were not read.");
        report.Should().Contain("4 files belong to the program").And.NotContain("guess from the file layout").And.NotContain("Tr0ub4dor").And.NotContain("D.exe");
        var prompt = await File.ReadAllTextAsync(Path.Combine(Project, "output", "smart-client-prompt.md"));
        prompt.Should().Contain("Program: A.exe. 2 other files in the same folder were not read.").And.NotContain("Tr0ub4dor");
    }

    [Fact]
    public async Task What_cannot_be_analyzed_is_refused_and_changes_nothing()
    {
        var program = PutSharedFolder();
        await AnalyzeAsync("--program", program);
        var native = Put("tool.exe", "MZ"u8.ToArray());

        await AssertRefusedAsync("File not found", "--program", Path.Combine(App, "gone.exe"));
        await AssertRefusedAsync("Folder not found", "--program", Path.Combine(_dir, "unmounted", "A.exe"));
        await AssertRefusedAsync("is a folder", "--program", App);
        await AssertRefusedAsync("--program reads .NET programs only for now. For this file use --app or --binary.", "--program", native);
        await AssertRefusedAsync("without --app and --binary", "--program", program, "--app", App);
        await AssertRefusedAsync("without --app and --binary", "--program", program, "--binary", program);
        var own = Path.Combine(Project, "native", "app-binaries", "A.exe");
        await AssertRefusedAsync("Prybar's own project data", "--program", own);
    }

    [Fact]
    public async Task A_project_holds_one_program()
    {
        var program = PutSharedFolder();
        await AnalyzeAsync("--program", program);

        await AssertRefusedAsync("holds the results of A.exe", "--program", Path.Combine(App, "D.exe"));
        _error.Should().Contain("project of its own").And.Contain("--accept-missing");
        await AssertRefusedAsync("holds the results of A.exe", "--app", App);

        // A new build of it.
        Put("A.exe", TestAssembly.Create("A", null, ("B", null), ("C", null), ("New", null)));
        (await AnalyzeAsync("--program", program)).Should().Be(0);
        (await LoadAsync()).OpenUnknowns.Should().ContainSingle(u => u.Question.Contains("New"));

        (await AnalyzeAsync("--program", Path.Combine(App, "D.exe"), "--accept-missing")).Should().Be(0);
        var knowledge = await LoadAsync();
        knowledge.Binaries.Select(knowledge.DisplayName).Should().Equal("D.exe", "E.dll");
        (knowledge.Inventory!.Program, knowledge.Inventory.SettingsCopy, knowledge.Inventory.OtherFiles).Should().Be(("D.exe", null, 4));
    }

    [Theory]
    [InlineData("25")]
    [InlineData("0")]
    public async Task Results_of_a_whole_folder_are_not_replaced(string maxFiles)
    {
        var program = PutSharedFolder();
        await AnalyzeAsync("--app", App, "--max-files", maxFiles);

        await AssertRefusedAsync("holds the results of a whole folder", "--program", program);

        (await AnalyzeAsync("--program", program, "--accept-missing")).Should().Be(0);
        (await LoadAsync()).Binaries.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_program_that_lost_most_of_its_files_does_not_remove_earlier_results()
    {
        var program = PutSharedFolder();
        await AnalyzeAsync("--program", program);

        // The same program in another folder is taken as a new place of it, so the same protection counts.
        var second = Directory.CreateDirectory(Path.Combine(_dir, "second")).FullName;
        File.Copy(program, Path.Combine(second, "A.exe"));
        await AssertRefusedAsync("2 of the 3 files", "--program", Path.Combine(second, "A.exe"));
        _error.Should().Contain("--accept-missing");

        File.Copy(Path.Combine(App, "B.dll"), Path.Combine(second, "B.dll"));
        File.Copy(Path.Combine(App, "C.dll"), Path.Combine(second, "C.dll"));
        (await AnalyzeAsync("--program", Path.Combine(second, "A.exe"))).Should().Be(0);
        (await LoadAsync()).Inventory!.Folder.Should().Be(second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_file_with_the_name_in_another_folder_is_another_program(bool isAnalyzed)
    {
        var program = PutAssembly("A.exe");
        await AnalyzeAsync("--program", program, "--max-files", isAnalyzed ? "25" : "0");
        var second = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "second")).FullName, "A.exe");
        await File.WriteAllBytesAsync(second, isAnalyzed ? TestAssembly.Create("A", "Other") : await File.ReadAllBytesAsync(program));

        await AssertRefusedAsync(isAnalyzed ? "another folder and has other content" : "another folder and the earlier one was not analyzed", "--program", second);

        (await AnalyzeAsync("--program", second, "--accept-missing")).Should().Be(0);
        (await LoadAsync()).Inventory!.Folder.Should().Be(Path.GetDirectoryName(second));
    }

    [Fact]
    public async Task The_files_that_start_a_program_and_its_second_settings_are_not_other_files()
    {
        var starter = Put("A.exe", [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, .. new byte[57]]);
        PutAssembly("A.dll");
        Put("A.runtimeconfig.json", "{}"u8.ToArray());
        Put("A.deps.json", "{}"u8.ToArray());
        Put("A.dll.config", "<x/>"u8.ToArray());
        Put("appsettings.json", "{}"u8.ToArray());
        PutAssembly("D.exe");

        (await AnalyzeAsync("--program", starter)).Should().Be(0);

        var knowledge = await LoadAsync();
        knowledge.Inventory!.OtherFiles.Should().Be(1);
        knowledge.Inventory.Files.Select(f => f.Path).Should().Equal("A.dll", "A.exe", "A.runtimeconfig.json", "A.deps.json", "appsettings.json", "A.dll.config");
        knowledge.Inventory.Files.Skip(1).Should().OnlyContain(f => f.AnalyzedAs == null && f.NotAnalyzedReason != null);
        knowledge.Inventory.SettingsCopy.Should().EndWith("-A.dll.config");
        knowledge.Binaries.Should().ContainSingle();
        knowledge.OpenUnknowns.Should().ContainSingle().Which.Question.Should().Contain("appsettings.json").And.Contain("A.dll.config");
        NativeProgram.Find(new FileInfo(starter)).Describe().Should().Contain("appsettings.json was not copied");
    }

    [Fact]
    public async Task A_stopped_run_keeps_what_it_finished_and_goes_on_later()
    {
        var program = PutSharedFolder();
        _ilspy.StopsAt = 2;

        (await AnalyzeAsync("--program", program)).Should().Be(1);

        var stopped = await LoadAsync();
        (stopped.Inventory!.Program, stopped.Inventory.IsUnfinished, stopped.Inventory.OtherFiles).Should().Be(("A.exe", true, 2));
        File.Exists(Path.Combine(Project, stopped.Inventory.SettingsCopy!)).Should().BeTrue();
        stopped.Binaries.Select(stopped.DisplayName).Should().Equal("A.exe");
        Directory.EnumerateFileSystemEntries(Path.Combine(Project, "native", "work")).Should().BeEmpty();

        _ilspy.StopsAt = 0;
        (await AnalyzeAsync("--program", program)).Should().Be(0);
        (await LoadAsync()).Binaries.Should().HaveCount(3);
        (await LoadAsync()).Inventory!.IsUnfinished.Should().BeFalse();
    }

    [Fact]
    public async Task Without_copies_of_the_references_the_run_goes_on_and_says_so()
    {
        var program = PutSharedFolder();
        // ILSpy is asked for its version after the files are copied for the analysis, and before they are for ILSpy.
        _ilspy.OnVersion = () => File.Delete(Path.Combine(App, "C.dll"));

        (await AnalyzeAsync("--program", program)).Should().Be(0);

        _ilspy.References.Should().Equal("none", "none", "none");
        (await LoadAsync()).Binaries.Should().HaveCount(3).And.OnlyContain(b => b.SourceFolder != null && b.Limitations.Any(l => l.Contains("could not be copied", StringComparison.Ordinal) && !l.Contains(_dir, StringComparison.Ordinal)));
        Directory.EnumerateFileSystemEntries(Path.Combine(Project, "native", "work")).Should().BeEmpty();
    }

    [Fact]
    public async Task Missing_assemblies_become_a_question()
    {
        var program = PutAssembly("A.exe", "Shop.Gone", "Shop.Far");
        await AnalyzeAsync("--program", program);

        var question = (await LoadAsync()).OpenUnknowns.Should().ContainSingle().Which;
        question.Question.Should().Contain("Shop.Gone, Shop.Far");

        PutAssembly("Shop.Gone.dll");
        await AnalyzeAsync("--program", program);
        (await LoadAsync()).OpenUnknowns.Should().ContainSingle().Which.Question.Should().Contain("Shop.Far").And.NotContain("Shop.Gone");

        PutAssembly("Shop.Far.dll");
        await AnalyzeAsync("--program", program);
        (await LoadAsync()).OpenUnknowns.Should().BeEmpty();
    }

    [Fact]
    public async Task Settings_that_are_too_large_or_gone_are_not_copied()
    {
        var program = PutSharedFolder();
        Put("A.exe.config", new byte[NativeProgram.MaxSettingsBytes + 1]);
        (await AnalyzeAsync("--program", program)).Should().Be(0);

        var inventory = (await LoadAsync()).Inventory!;
        (inventory.SettingsCopy, inventory.SettingsSha256).Should().Be((null, null));
        inventory.Files[^1].NotAnalyzedReason.Should().Contain("larger than");
        (await LoadAsync()).OpenUnknowns.Should().ContainSingle(u => u.Question.Contains("A.exe.config"));

        File.Delete(Path.Combine(App, "A.exe.config"));
        (await AnalyzeAsync("--program", program)).Should().Be(0);
        (await LoadAsync()).Inventory!.Files.Should().HaveCount(3);
        (await LoadAsync()).OpenUnknowns.Should().BeEmpty();
    }

    [Fact]
    public async Task Settings_with_the_content_of_a_program_are_still_settings()
    {
        var program = PutSharedFolder();
        Put("A.exe.config", TestAssembly.Create("Hidden"));

        (await AnalyzeAsync("--program", program)).Should().Be(0);

        (await LoadAsync()).Binaries.Should().HaveCount(3);
        (await LoadAsync()).Inventory!.SettingsCopy.Should().NotBeNull();
    }

    [WindowsFact]
    public async Task Files_that_cannot_be_opened_keep_what_is_known()
    {
        var program = PutSharedFolder();
        await AnalyzeAsync("--program", program);
        var copy = (await LoadAsync()).Inventory!.SettingsCopy;

        using (new FileStream(Path.Combine(App, "B.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
            await AssertRefusedAsync("B.dll", "--program", program);
        using (new FileStream(Path.Combine(App, "A.exe.config"), FileMode.Open, FileAccess.Read, FileShare.None))
            (await AnalyzeAsync("--program", program)).Should().Be(0);

        var inventory = (await LoadAsync()).Inventory!;
        inventory.SettingsCopy.Should().Be(copy);
        inventory.Files[^1].NotAnalyzedReason.Should().Contain("earlier run");
    }

    [Fact]
    public async Task The_limit_counts_for_a_program_too_and_the_program_comes_first()
    {
        PutAssembly("System.Shop.exe", "B");
        PutAssembly("B.dll");

        (await AnalyzeAsync("--program", Path.Combine(App, "System.Shop.exe"), "--max-files", "1")).Should().Be(0);

        var inventory = (await LoadAsync()).Inventory!;
        inventory.Files.Single(f => f.AnalyzedAs is not null).Path.Should().Be("System.Shop.exe");
        inventory.Files.Single(f => f.Path == "B.dll").NotAnalyzedReason.Should().Contain("limit of 1");
    }

    /// <summary>Writes one source file, and keeps which files it could look at.</summary>
    private sealed class FakeIlspy : IIlspyRunner
    {
        public string ExecutablePath => "ilspycmd";
        public List<string> References { get; } = [];
        public Action? OnVersion { get; set; }

        /// <summary>The run is stopped when this file, counted from 1, is decompiled.</summary>
        public int StopsAt { get; set; }

        public async Task<IlspyRunResult> RunAsync(IReadOnlyList<string> arguments, string? outputDirectory, TimeSpan timeout, CancellationToken ct = default)
        {
            if (arguments.Contains("--version"))
            {
                OnVersion?.Invoke();
                return new IlspyRunResult(0, "ilspycmd: 9.1.0.1", "");
            }
            if (References.Count + 1 == StopsAt)
                throw new OperationCanceledException();
            var at = arguments.ToList().IndexOf("-r");
            References.Add(at < 0 ? "none" : string.Join(',', Directory.EnumerateFiles(arguments[at + 1]).Select(Path.GetFileName).Order(StringComparer.Ordinal)));
            await File.WriteAllTextAsync(Path.Combine(outputDirectory!, "Main.cs"), "class Main;", ct);
            await File.WriteAllTextAsync(Path.Combine(outputDirectory!, "Shop.csproj"), "<Project />", ct);
            return new IlspyRunResult(0, "", "");
        }
    }
}
