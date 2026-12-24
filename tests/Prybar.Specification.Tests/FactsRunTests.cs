using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Export;
using Prybar.Native;
using Prybar.Native.DotNet;
using Prybar.Tests.Probes;

namespace Prybar.Specification.Tests;

/// <summary>Runs all extractors on the stored results of an invented program with a library.</summary>
public sealed class FactsRunTests : IDisposable
{
    private const string Folder = "native/source/ShopFill.exe/0123456789abcdef-9.1.0";
    private const string LibraryFolder = "native/source/Shop.Core.dll/1123456789abcdef-9.1.0";
    private const string Settings = "<configuration>\n<appSettings>\n<add key=\"MaxRows\" value=\"500\" />\n</appSettings>\n</configuration>";

    private readonly string _project = Directory.CreateTempSubdirectory("prybar-facts-").FullName;
    private readonly TrafficRedactor _redactor = new([]);
    private NativeKnowledge _knowledge;

    public FactsRunTests()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Samples", "ShopFill"), "*.cs"))
            Put($"{Folder}/{Path.GetFileName(file)}", File.ReadAllText(file).ReplaceLineEndings("\n"));
        // A library that can be started too, with the same names as the program.
        Put(LibraryFolder + "/Program.cs", "namespace ShopFill;\nclass Program\n{\n    static void Main(string[] args) { Run(); }\n    static void Run() { }\n}");
        var settings = Encoding.UTF8.GetBytes(Settings);
        var copy = $"native/settings/{HashOf(settings)[..16]}-ShopFill.exe.config";
        Put(copy, settings);
        var program = Binary("ShopFill.exe", Folder, 7, TestAssembly.CreateProgram("ShopFill", "ShopFill", "Program"));
        var library = Binary("Shop.Core.dll", LibraryFolder, 1, TestAssembly.CreateProgram("Shop.Core", "ShopFill", "Program"));
        _knowledge = new NativeKnowledge
        {
            Binaries = [program, library],
            Inventory = new AppInventory
            {
                Folder = "C:/shop", Program = "ShopFill.exe", SettingsCopy = copy, SettingsSha256 = HashOf(settings),
                Files = [new AppFile { Path = "ShopFill.exe", Kind = AppFileKind.DotNet, IsMain = true, AnalyzedAs = program.Path }, new AppFile { Path = "Shop.Core.dll", Kind = AppFileKind.DotNet, AnalyzedAs = library.Path }],
            },
        };
    }

    private string Spec => Path.Combine(_project, "spec");
    private SpecStore Store => new(_project);

    public void Dispose() => Directory.Delete(_project, recursive: true);

    private static string HashOf(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private void Put(string path, string text) => Put(path, Encoding.UTF8.GetBytes(text));

    private void Put(string path, byte[] bytes)
    {
        var full = Path.Combine(_project, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
    }

    private NativeBinaryInfo Binary(string name, string source, int files, byte[] image)
    {
        Put(NativeKnowledge.AppBinariesFolder + name, image);
        return new NativeBinaryInfo
        {
            Path = NativeKnowledge.AppBinariesFolder + name, Sha256 = HashOf(image), Kind = AppFileKind.DotNet, Format = BinaryFormat.Pe, SourceFolder = source, SourceFileCount = files,
            Assemblies = [new DotNetAssembly { Name = Path.GetFileNameWithoutExtension(name), TargetFramework = ".NETFramework,Version=v4.0", References = [new("System.Web", "4.0.0.0", true)] }],
        };
    }

    private Task<FactsResult> RunAsync(bool acceptMissing = false, CancellationToken ct = default) => FactsRun.WriteAsync(_project, () => Task.FromResult<NativeKnowledge?>(_knowledge), _redactor, TimeSpan.Zero, acceptMissing, ct);

    /// <summary>Stores a fact whose subject names no member, so that it can only be kept while the copy is the same.</summary>
    private async Task<SpecFact> AddAgentFactAsync()
    {
        var spec = (await RunAsync()).Changes.Spec;
        var line = SourceSamples.LineWith(await File.ReadAllTextAsync(Path.Combine(Spec, "evidence", "source", "ShopFill", "Program.cs")), "int max = 100;");
        var fact = spec.Facts[0] with { Id = "F-900", Kind = FactKind.Code, Subject = "the limit", Value = "At most 100 rows.", Quote = "int max = 100;", File = "source/ShopFill/Program.cs", Line = line, Sha256 = _knowledge.Binaries[0].Sha256, ByAgent = true };
        await Store.SaveAsync(spec with { Facts = [.. spec.Facts, fact] });
        return fact;
    }

    private void BuildAgain()
    {
        var image = TestAssembly.CreateProgram("ShopFill", "ShopFill", "Program").Append((byte)0).ToArray();
        Put(_knowledge.Binaries[0].Path, image);
        _knowledge = _knowledge with { Binaries = [_knowledge.Binaries[0] with { Sha256 = HashOf(image) }, _knowledge.Binaries[1]] };
    }

    /// <summary>All files except the lock, which every run makes.</summary>
    private Dictionary<string, string> Snapshot() => !Directory.Exists(Spec) ? []
        : Directory.EnumerateFiles(Spec, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) != ".lock").ToDictionary(f => Path.GetRelativePath(Spec, f).Replace('\\', '/'), File.ReadAllText);

    private async Task AssertUnchangedAsync<T>(Func<Task> run, string message) where T : Exception
    {
        var before = Snapshot();
        (await FluentActions.Awaiting(run).Should().ThrowAsync<T>()).WithMessage(message);
        Snapshot().Should().BeEquivalentTo(before);
        Directory.EnumerateDirectories(Spec).Select(Path.GetFileName).Should().BeSubsetOf(["evidence"]);
    }

    [Fact]
    public async Task All_extractors_read_the_copies_and_a_second_run_changes_nothing()
    {
        var changes = (await RunAsync()).Changes;
        var before = Snapshot();

        var spec = (await Store.LoadAsync())!;
        spec.Should().BeEquivalentTo(changes.Spec);
        spec.Facts.Select(f => f.Kind).Distinct().Should().BeEquivalentTo([FactKind.Table, FactKind.Procedure, FactKind.SqlText, FactKind.Argument, FactKind.Message, FactKind.Failure, FactKind.Step, FactKind.Setting, FactKind.Metadata, FactKind.Reference, FactKind.Platform]);
        spec.Facts.Select(f => f.Id).Should().OnlyHaveUniqueItems().And.NotContain("");
        foreach (var fact in spec.Facts)
            before["evidence/" + fact.File].Split('\n')[fact.Line - 1].Should().Contain(fact.Quote);

        var again = (await RunAsync()).Changes;
        (again.Added.Count, again.Kept, again.Gone.Count).Should().Be((0, spec.Facts.Count, 0));
        Snapshot().Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task A_library_with_a_Main_does_not_hide_the_steps_of_the_program()
    {
        var spec = (await RunAsync()).Changes.Spec;

        spec.Facts.Should().ContainSingle(f => f.Kind == FactKind.Step).Which.File.Should().Be("source/ShopFill/Program.cs");
        spec.Facts.Should().Contain(f => f.Kind == FactKind.Argument);
        spec.Notes.Should().NotContain(n => n.Contains("entry point", StringComparison.Ordinal));

        // Also when the copy is not the analyzed file, so that nothing is known from its metadata.
        Put(_knowledge.Binaries[0].Path, "x");
        (await RunAsync()).Changes.Spec.Facts.Should().ContainSingle(f => f.Kind == FactKind.Step).Which.File.Should().Be("source/ShopFill/Program.cs");

        // The Main of the library is never that of the program.
        Put(Folder + "/Program.cs", "class Other { }");
        (await RunAsync()).Changes.Spec.Facts.Should().NotContain(f => f.Kind == FactKind.Step);
    }

    [Fact]
    public void The_entry_type_comes_from_the_metadata()
    {
        DotNetAnalyzer.EntryTypeOf(TestAssembly.CreateProgram("A", "Shop.Fill", "Program")).Should().Be("Shop.Fill.Program");
        DotNetAnalyzer.EntryTypeOf(TestAssembly.CreateProgram("A", "", "<Program>$")).Should().Be("<Program>$");
        DotNetAnalyzer.EntryTypeOf(TestAssembly.CreateProgram("A", "", new string('a', 2000))).Should().BeNull();
        DotNetAnalyzer.EntryTypeOf(TestAssembly.Create("A")).Should().BeNull();
        DotNetAnalyzer.EntryTypeOf("no program"u8.ToArray()).Should().BeNull();
        FactsRun.InSource("Shop.<Program>$").Should().Be("Shop._003CProgram_003E_0024");
    }

    [Fact]
    public async Task A_new_build_keeps_the_ids_of_what_did_not_change()
    {
        var first = (await RunAsync()).Changes.Spec;
        var old = first.Facts.Single(f => f.Value.Contains("All orders were filled.", StringComparison.Ordinal));
        var source = await File.ReadAllTextAsync(Path.Combine(_project, Folder, "Program.cs"));
        Put(Folder + "/Program.cs", "// A new build.\n" + source.Replace("All orders were filled.", "Ready.", StringComparison.Ordinal));
        var image = TestAssembly.CreateProgram("ShopFill", "ShopFill", "Program").Append((byte)0).ToArray();
        _knowledge = _knowledge with { Binaries = [Binary("ShopFill.exe", Folder, 7, image) , _knowledge.Binaries[1]] };

        var changes = (await RunAsync()).Changes;

        changes.Gone.Select(f => f.Id).Should().Equal(old.Id);
        (changes.Added.Count, changes.Kept).Should().Be((1, first.Facts.Count - 1));
        var ids = first.Facts.ToDictionary(f => (f.Kind, f.Subject, f.Value), f => f.Id);
        foreach (var fact in changes.Spec.Facts.Where(f => f.Value != "Ready."))
            ids[(fact.Kind, fact.Subject, fact.Value)].Should().Be(fact.Id);
        changes.Spec.Facts.Where(f => f.File == "source/ShopFill/Program.cs").Should().OnlyContain(f => f.Sha256 == HashOf(image));
    }

    [Fact]
    public async Task What_does_not_fit_is_refused_and_changes_nothing()
    {
        await RunAsync();
        var knowledge = _knowledge;

        _knowledge = knowledge with { Inventory = knowledge.Inventory! with { IsUnfinished = true } };
        await AssertUnchangedAsync<InvalidDataException>(() => RunAsync(), "*is not finished*not changed*");
        _knowledge = knowledge with { Problems = ["knowledge/native-binaries.json: 1 of 2 entries are damaged"] };
        await AssertUnchangedAsync<InvalidDataException>(() => RunAsync(), "*1 of 2 entries are damaged*not changed*");
        _knowledge = knowledge with { Inventory = knowledge.Inventory! with { Program = "Shop.Core.dll" } };
        await AssertUnchangedAsync<InvalidDataException>(() => RunAsync(), "*about ShopFill.exe*now holds Shop.Core.dll*project of its own*not changed*");
        _knowledge = knowledge;

        using (await Store.LockAsync(TimeSpan.Zero))
            await AssertUnchangedAsync<IOException>(() => RunAsync(), "*another run of prybar*");
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        await AssertUnchangedAsync<OperationCanceledException>(() => RunAsync(ct: stopped.Token), "*");

        Put("spec/answers.json", "{ broken");
        await AssertUnchangedAsync<InvalidDataException>(() => RunAsync(), "*answers.json*");
        File.Delete(Path.Combine(Spec, "answers.json"));
        Put("spec/spec.json", "{ broken");
        await AssertUnchangedAsync<InvalidDataException>(() => RunAsync(), "*spec.json*");
    }

    [Fact]
    public async Task The_earlier_copies_come_back_when_the_specification_cannot_be_saved()
    {
        await RunAsync();
        Put(Folder + "/Program.cs", "class Changed { }");
        async Task ReplaceAsync()
        {
            using var draft = await EvidenceCopies.PrepareAsync(_project, _knowledge, _redactor, default);
            await draft.ReplaceAsync(async () =>
            {
                (await File.ReadAllTextAsync(Path.Combine(Spec, "evidence", "source", "ShopFill", "Program.cs"))).Should().Be("class Changed { }");
                throw new IOException("The disk is full.");
            }, default);
        }

        await AssertUnchangedAsync<IOException>(ReplaceAsync, "The disk is full.");

        Directory.Delete(Path.Combine(Spec, "evidence"), recursive: true);
        await AssertUnchangedAsync<IOException>(ReplaceAsync, "The disk is full.");
    }

    /// <summary>What a run leaves that ends at this moment without any cleaning up.</summary>
    [Theory]
    [InlineData("between the moves")]
    [InlineData("before the save")]
    [InlineData("while deleting")]
    public async Task A_run_after_a_crash_ends_with_files_that_fit(string crash)
    {
        await AddAgentFactAsync();
        await RunAsync(); // Sorts it in.
        var before = Snapshot();
        var evidence = Path.Combine(Spec, "evidence");
        if (crash == "while deleting")
        {
            Put("spec/evidence.old/program.txt", "stale");
        }
        else
        {
            Directory.Move(evidence, evidence + ".old");
            if (crash == "before the save")
            {
                foreach (var (file, text) in before.Where(f => f.Key.StartsWith("evidence/", StringComparison.Ordinal)))
                    Put("spec/" + file, text + " ");
            }
        }
        Put("spec/evidence.new/half.txt", "x");
        var unfinished = $"spec/spec.json.{Guid.NewGuid():N}.tmp";
        Put(unfinished, "{");
        Put("spec/spec.json.mine.tmp", "x");

        // A run that fails too leaves what belongs to spec.json.
        var knowledge = _knowledge;
        _knowledge = knowledge with { Binaries = [knowledge.Binaries[0] with { SourceFileCount = 99 }, knowledge.Binaries[1]] };
        await FluentActions.Awaiting(() => RunAsync()).Should().ThrowAsync<InvalidDataException>();
        foreach (var (file, text) in before)
            (await File.ReadAllTextAsync(Path.Combine(Spec, file))).Should().Be(text);
        _knowledge = knowledge;

        (await RunAsync()).Changes.Gone.Should().BeEmpty();

        before["spec.json.mine.tmp"] = "x";
        Snapshot().Should().BeEquivalentTo(before);
        Directory.EnumerateDirectories(Spec).Should().Equal(evidence);
    }

    [Fact]
    public async Task Earlier_copies_from_a_crash_are_only_deleted_after_a_save()
    {
        if (!OperatingSystem.IsWindows())
            return; // Only Windows keeps an open file from being replaced.
        await RunAsync();
        Put("spec/evidence.old/program.txt", "found at the start");
        await using (var open = new FileStream(Path.Combine(Spec, "spec.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            // It comes to the save and waits there.
            using var stop = new CancellationTokenSource(600);
            await FluentActions.Awaiting(() => RunAsync(ct: stop.Token)).Should().ThrowAsync<OperationCanceledException>();
        }
        (await File.ReadAllTextAsync(Path.Combine(Spec, "evidence.old", "program.txt"))).Should().Be("found at the start");

        await RunAsync();
        Directory.EnumerateDirectories(Spec).Select(Path.GetFileName).Should().Equal("evidence");
    }

    /// <summary>The copies in place belong to spec.json, and the others are complete too.</summary>
    [Theory]
    [InlineData("nothing")]
    [InlineData("a copy")] // Not complete, but it is known that they belong to it.
    [InlineData("the hash")]
    [InlineData("the index")] // It fits neither folder.
    public async Task Complete_copies_from_before_a_finished_save_are_not_put_back(string damage)
    {
        await RunAsync();
        var evidence = Path.Combine(Spec, "evidence");
        foreach (var (file, text) in Snapshot().Where(f => f.Key.StartsWith("evidence/", StringComparison.Ordinal)))
            Put("spec/evidence.old/" + file["evidence/".Length..], text + " ");
        if (damage == "a copy")
            File.Delete(Path.Combine(evidence, "program.txt"));
        else if (damage == "the hash")
            await Store.SaveAsync((await Store.LoadAsync())! with { EvidenceSha256 = null });
        else if (damage == "the index")
            await File.AppendAllTextAsync(Path.Combine(evidence, "index.json"), "\n");
        var before = Snapshot();

        var knowledge = _knowledge;
        _knowledge = knowledge with { Binaries = [knowledge.Binaries[0] with { SourceFileCount = 99 }, knowledge.Binaries[1]] };
        await FluentActions.Awaiting(() => RunAsync()).Should().ThrowAsync<InvalidDataException>();
        Snapshot().Should().BeEquivalentTo(before);

        _knowledge = knowledge;
        await RunAsync();
        Directory.EnumerateDirectories(Spec).Should().Equal(evidence);
    }

    [Fact]
    public async Task Without_the_hash_a_crash_before_the_save_retires_nothing()
    {
        await AddAgentFactAsync();
        await RunAsync();
        await Store.SaveAsync((await Store.LoadAsync())! with { EvidenceSha256 = null });
        var evidence = Path.Combine(Spec, "evidence");
        // The new copies are complete, and nothing tells that spec.json belongs to the others.
        foreach (var (file, text) in Snapshot().Where(f => f.Key.StartsWith("evidence/", StringComparison.Ordinal)))
            Put("spec/evidence.old/" + file["evidence/".Length..], text);
        Put("spec/evidence/source/ShopFill/Program.cs", "class New { }");
        BuildAgain();

        var changes = (await RunAsync()).Changes;

        (changes.Added.Count, changes.Gone.Count).Should().Be((0, 0));
        Directory.EnumerateDirectories(Spec).Should().Equal(evidence);
    }

    [Theory]
    [InlineData("a line", false)]
    [InlineData("a line", true)]
    [InlineData("line ends", false)]
    [InlineData("line ends", true)]
    [InlineData("a line and the index", false)]
    [InlineData("the index", false)]
    public async Task A_copy_that_was_edited_does_not_retire_the_facts_of_an_agent(string edit, bool isNewBuild)
    {
        var fact = await AddAgentFactAsync();
        var copy = Path.Combine(Spec, "evidence", "source", "ShopFill", "Program.cs");
        var index = Path.Combine(Spec, "evidence", "index.json");
        var text = await File.ReadAllTextAsync(copy);
        if (edit != "the index")
        {
            await File.WriteAllTextAsync(copy, edit == "line ends" ? text.ReplaceLineEndings("\r\n") : "// mine\n" + text);
            if (edit == "a line and the index")
                await File.WriteAllTextAsync(index, (await File.ReadAllTextAsync(index)).Replace(HashOf(Encoding.UTF8.GetBytes(text)), HashOf(await File.ReadAllBytesAsync(copy)), StringComparison.Ordinal));
        }
        else
        {
            await File.AppendAllTextAsync(index, "\n");
        }
        if (isNewBuild)
            BuildAgain();

        var changes = (await RunAsync()).Changes;

        changes.Gone.Should().BeEmpty();
        changes.Spec.Facts.Should().ContainSingle(f => f.ByAgent).Which.Should().BeEquivalentTo(fact with { Sha256 = _knowledge.Binaries[0].Sha256 });
        changes.Spec.Notes.Should().ContainSingle(n => n.Contains("missing or were changed", StringComparison.Ordinal) && n.Contains("F-900", StringComparison.Ordinal));
        (await File.ReadAllTextAsync(copy)).Should().Be(text);
    }

    [Theory]
    [InlineData("index.json")]
    [InlineData("source")]
    [InlineData("")]
    public async Task Copies_that_are_gone_do_not_retire_the_facts_of_an_agent(string part)
    {
        var fact = await AddAgentFactAsync();
        var path = Path.Combine(Spec, "evidence", part);
        if (part == "index.json")
            await File.WriteAllTextAsync(path, "{ broken");
        else
            Directory.Delete(path, recursive: true);

        var spec = (await RunAsync()).Changes.Spec;

        spec.Facts.Should().ContainSingle(f => f.ByAgent).Which.Should().BeEquivalentTo(fact);
        spec.Notes.Should().ContainSingle(n => n.Contains("only looked for by their quotes: F-900", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(400)]
    [InlineData(1200)]
    public async Task A_run_that_is_cancelled_at_any_time_changes_nothing(int milliseconds)
    {
        if (!OperatingSystem.IsWindows())
            return; // Only Windows keeps an open file from being replaced.
        await AddAgentFactAsync();
        Put(Folder + "/Journal.cs", "class Changed { }");
        // It can be read, and not replaced, so the run cannot come to its end before it is cancelled.
        await using var open = new FileStream(Path.Combine(Spec, "spec.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        using var stop = new CancellationTokenSource(milliseconds);

        await AssertUnchangedAsync<OperationCanceledException>(() => RunAsync(ct: stop.Token), "*");
    }

    [Fact]
    public async Task Lost_source_is_refused_until_it_is_accepted()
    {
        await AddAgentFactAsync();
        var knowledge = _knowledge;
        _knowledge = knowledge with { Binaries = [knowledge.Binaries[0] with { SourceFolder = null, SourceFileCount = 0, Limitations = [DotNetAnalyzer.NoSource + ": ilspycmd was not found."] }, knowledge.Binaries[1]] };
        await AssertUnchangedAsync<InvalidDataException>(() => RunAsync(), "*ShopFill (*facts)*ilspycmd was not found.*--accept-missing*not changed*");

        // Over the limit of files.
        _knowledge = knowledge with { Binaries = [knowledge.Binaries[0]], Inventory = knowledge.Inventory! with { Files = [knowledge.Inventory.Files[0], new AppFile { Path = "Shop.Core.dll", Kind = AppFileKind.DotNet, NotAnalyzedReason = "over the limit of 1" }] } };
        var library = (await RunAsync()).Changes;
        library.Gone.Should().OnlyContain(f => f.File.StartsWith("libraries/", StringComparison.Ordinal), "no fact came from its source");

        _knowledge = knowledge with { Binaries = [knowledge.Binaries[0] with { SourceFolder = null, SourceFileCount = 0 }, knowledge.Binaries[1]] };
        var changes = (await RunAsync(acceptMissing: true)).Changes;
        changes.Gone.Should().Contain(f => f.Id == "F-900").And.Contain(f => f.Kind == FactKind.Step);
    }

    [Fact]
    public async Task The_source_of_a_library_is_lost_only_while_the_program_has_the_library()
    {
        Put(LibraryFolder + "/Program.cs", "class Core { void Check() { throw new System.ArgumentException(\"No file.\"); } }");
        await RunAsync();
        var knowledge = _knowledge;
        var files = knowledge.Inventory!.Files;

        _knowledge = knowledge with { Binaries = [knowledge.Binaries[0]], Inventory = knowledge.Inventory with { Files = [files[0], files[1] with { AnalyzedAs = null, NotAnalyzedReason = "over the limit of 1" }] } };
        await AssertUnchangedAsync<InvalidDataException>(() => RunAsync(), "*Shop.Core (1 fact): over the limit of 1.*");
        _knowledge = knowledge with { Binaries = [knowledge.Binaries[0]], Inventory = knowledge.Inventory with { Files = [files[0]] } };
        (await RunAsync()).Changes.Gone.Should().Contain(f => f.File == "source/Shop.Core/Program.cs");
    }

    [Fact]
    public async Task A_question_is_open_again_when_a_fact_behind_its_answer_is_gone_from_the_program()
    {
        await AddAgentFactAsync();
        var spec = (await Store.LoadAsync())!;
        await Store.SaveAsync(spec with { Entries = [new SpecEntry { Id = "QUE-1", Kind = EntryKind.Question, Title = "Limit", Text = "Is the limit wanted?", Certainty = Certainty.Unknown, BasedOn = ["F-900"] }], LastIds = new Dictionary<string, int>(spec.LastIds) { ["F"] = 900, ["QUE"] = 1 } });
        await Store.SaveAnswersAsync(new OwnerAnswers { Answers = [new OwnerAnswer("QUE-1", "Yes.", DateTimeOffset.UnixEpoch, ["F-900"])] });

        (await RunAsync()).OpenAgain.Should().BeEmpty();
        BuildAgain();
        Put(Folder + "/Program.cs", "// A new build.\n" + await File.ReadAllTextAsync(Path.Combine(_project, Folder, "Program.cs")));
        (await RunAsync()).OpenAgain.Should().Equal("QUE-1");
        // It is said once; after that the check says it.
        (await RunAsync()).OpenAgain.Should().BeEmpty();
    }

    [Fact]
    public async Task Facts_of_an_agent_are_kept_with_their_ids()
    {
        var fact = await AddAgentFactAsync();

        (await RunAsync()).Changes.Spec.Facts.Should().ContainSingle(f => f.ByAgent).Which.Should().BeEquivalentTo(fact);

        // Its subject names no member, so it cannot be followed into a changed file.
        BuildAgain();
        Put(Folder + "/Program.cs", "// A new build.\n" + await File.ReadAllTextAsync(Path.Combine(_project, Folder, "Program.cs")));
        (await RunAsync()).Changes.Gone.Should().ContainSingle().Which.Id.Should().Be("F-900");
    }
}
