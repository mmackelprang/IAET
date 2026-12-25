using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Native.Ghidra;
using Prybar.Native.Tests.Ghidra;
using Prybar.Native.Tests.Zword;
using Prybar.Tests.Probes;

namespace Prybar.Native.Tests;

/// <summary>Finding the debug file (PDB) that a program names, keeping it in the project and handing it to Ghidra.</summary>
public sealed class DebugFilesTests : IDisposable
{
    private const string Recorded = @"C:\build\shop\Shop.pdb";
    private const string NotFound = "The program names a debug file (Shop.pdb) that was not found; function names are made up by the engine.";
    private const string OtherBuild = "The debug file Shop.pdb belongs to another build and was not used.";
    private const string NotReadable = "The debug file Shop.pdb could not be read and was not used.";

    private readonly string _dir = Directory.CreateTempSubdirectory("prybar-debug-files-").FullName;

    private string Native => Path.Combine(_dir, "project", "native");

    /// <summary>Stands for drive C: in the tests, so that they need no such drive.</summary>
    private string Drive => Path.Combine(_dir, "drive-c");

    [Fact]
    public void Finds_the_file_next_to_the_program()
    {
        var program = Program(Recorded);
        var beside = Write("app/Shop.pdb", "beside");
        Write("drive-c/build/shop/Shop.pdb", "recorded");

        Find(program, Path.Combine(_dir, "app"))!.FullName.Should().Be(beside, "the folder of the program comes first");
        DebugFiles.Find(program, Path.Combine(_dir, "app"))!.FullName.Should().Be(beside);
        Find(program, null)!.FullName.Should().Be(beside, "without another folder, the program's own is used");
    }

    [Fact]
    public void Finds_the_file_in_the_recorded_folder()
    {
        var recorded = Write("drive-c/build/shop/Shop.pdb", "recorded");
        Write("drive-c/Root.pdb", "root");

        Find(Program(Recorded), Empty())!.FullName.Should().Be(recorded);
        Find(Program(@"C:\Root.pdb"), Empty())!.Name.Should().Be("Root.pdb");
        DebugFiles.Find(Program(Recorded), Empty(), _ => null).Should().BeNull("the drive is not a fixed one");
    }

    [WindowsFact]
    public void Finds_the_file_in_a_real_recorded_folder()
    {
        var recorded = Write("build/Shop.pdb", "recorded");

        DebugFiles.Find(Program(recorded), Empty())!.FullName.Should().Be(recorded);
    }

    [Theory]
    [InlineData(@"\\server\share\a.pdb")]
    [InlineData(@"//server/share/a.pdb")]
    [InlineData(@"\\?\C:\a.pdb")]
    [InlineData(@"\\.\C:\a.pdb")]
    [InlineData(@"C:\x\..\a.pdb")]
    [InlineData(@"C:\x/../a.pdb")]
    [InlineData(@"C:\x\.. \a.pdb")]
    [InlineData(@"C:\\x\a.pdb")]
    [InlineData(@"C:\x:s\a.pdb")]
    [InlineData(@"C:/x/a.pdb")]
    [InlineData(@"C:x\a.pdb")]
    [InlineData(@"\x\a.pdb")]
    [InlineData("a.pdb")]
    public void Never_looks_at_a_path_that_is_not_a_local_folder(string recorded)
    {
        Write("drive-c/a.pdb", "x");
        Write("drive-c/x/a.pdb", "x");
        var asked = false;

        DebugFiles.Find(Program(recorded), Empty(), _ =>
        {
            asked = true;
            return Drive;
        }).Should().BeNull();

        asked.Should().BeFalse("the text alone rules it out");
        DebugFiles.Find(Program(recorded), Empty()).Should().BeNull();
        var beside = Write("other/a.pdb", "x");
        DebugFiles.Find(Program(recorded), Path.Combine(_dir, "other"))!.FullName.Should().Be(beside, "the name is still good");
    }

    [Theory]
    [InlineData("a&b.pdb")]
    [InlineData("a%b.pdb")]
    [InlineData("a;b.pdb")]
    [InlineData("a.pdb:s.pdb")]
    [InlineData("a.exe")]
    [InlineData("NUL.pdb")]
    [InlineData("com1.x.pdb")]
    public async Task Refuses_a_name_that_a_batch_file_could_misread(string name)
    {
        // The others are no names of ordinary files on Windows.
        if (name is "a&b.pdb" or "a%b.pdb" or "a;b.pdb" or "a.exe")
            Write("app/" + name, "x");
        var program = Program(@"C:\secretfolder\" + name);

        DebugFiles.Find(program, Path.Combine(_dir, "app")).Should().BeNull();

        using var ghidra = new FakeGhidra(succeeds: true);
        var info = await AnalyzeAsync(program, ghidra, null);
        info.DebugFile.Should().Be(new DebugFileInfo(string.Empty, DebugFileState.NotRecorded, null));
        Json(info).Should().NotContain(name).And.NotContain("secretfolder").And.NotContain("debug file");
    }

    [Theory]
    [InlineData("Shop.pdb", true)]
    [InlineData("SHOP.PDB", true)]
    [InlineData("Büro shop_2.0-x+y.pdb", true)]
    [InlineData("", false)]
    [InlineData("a\nb.pdb", false)]
    [InlineData("a\u202Eb.pdb", false)]
    public void Name_holds_only_harmless_characters(string name, bool allowed) =>
        DebugFiles.NameOf(@"C:\x\" + name).Should().Be(allowed ? name : null);

    [Fact]
    public void Very_long_name_is_refused() => DebugFiles.NameOf(new string('a', 300) + ".pdb").Should().BeNull();

    [Fact]
    public void Recorded_path_is_null_for_a_file_without_a_readable_entry()
    {
        DebugFiles.RecordedPath(Program(Recorded)).Should().Be(Recorded);
        DebugFiles.RecordedPath(Program(null)).Should().BeNull();
        DebugFiles.RecordedPath(Write("a.txt", "no program")).Should().BeNull();
        DebugFiles.RecordedPath(Path.Combine(_dir, "gone.exe")).Should().BeNull();
        var damaged = NativePe(Recorded);
        damaged.AsSpan().IndexOf("RSDS"u8).Should().BePositive();
        damaged[damaged.AsSpan().IndexOf("RSDS"u8)] = 0;
        DebugFiles.RecordedPath(Write("damaged.exe", damaged)).Should().BeNull();
        DebugFiles.RecordedPath(Write("cut.exe", NativePe(Recorded)[..0x210])).Should().BeNull();
    }

    [Fact]
    public void Link_in_the_recorded_folder_is_not_followed()
    {
        Write("elsewhere/shop/Shop.pdb", "x");
        Directory.CreateDirectory(Drive);
        var link = Path.Combine(Drive, "build");
        RunDirectoryTests.Link(link, Path.Combine(_dir, "elsewhere"));
        File.Exists(Path.Combine(link, "shop", "Shop.pdb")).Should().BeTrue();

        Find(Program(Recorded), Empty()).Should().BeNull();

        Directory.Delete(link);
    }

    [FileLinkFact]
    public void Link_beside_the_program_is_not_followed()
    {
        var target = Write("elsewhere/Shop.pdb", "x");
        var program = Program(Recorded);
        File.CreateSymbolicLink(Path.Combine(_dir, "app", "Shop.pdb"), target);

        Find(program, Path.Combine(_dir, "app")).Should().BeNull();
    }

    [Theory]
    [InlineData(5, null)]
    [InlineData(4, "The debug file Shop.pdb is larger than 2 GB and was not used.")]
    public async Task File_over_the_limit_is_not_used(long limit, string? note)
    {
        var debug = (await RecordedDebugFile.ReadAsync(NativePe(Recorded), Write("app/Shop.pdb", "12345"), default, limit))!;

        debug.NoteFor(null).Should().Be(note);
        debug.InfoFor(null).State.Should().Be(DebugFileState.NotUsed);
        debug.InfoFor(null).Sha256.Should().Match(s => (s == null) == (note != null));
    }

    [Fact]
    public async Task Copy_replaces_a_read_only_one_and_leaves_nothing_behind()
    {
        var source = new FileInfo(Write("app/Shop.pdb", "one"));
        source.IsReadOnly = true;
        const string sha = "0123456789abcdef";

        var copy = DebugFiles.CopyIntoProject(source, sha, Native)!;

        copy.Should().Be(Path.Combine(Native, "debug-files", "0123456789ab", "Shop.pdb"));
        File.GetAttributes(copy).Should().NotHaveFlag(FileAttributes.ReadOnly);
        source.IsReadOnly = false;
        await File.WriteAllTextAsync(source.FullName, "two");
        File.SetAttributes(copy, FileAttributes.ReadOnly);
        DebugFiles.CopyIntoProject(source, sha, Native).Should().Be(copy);
        (await File.ReadAllTextAsync(copy)).Should().Be("two");
        File.SetAttributes(copy, FileAttributes.Normal);
        Directory.GetFiles(Path.GetDirectoryName(copy)!).Should().Equal(copy);
        Directory.GetFileSystemEntries(Path.Combine(Native, "work")).Should().BeEmpty();
    }

    [Fact]
    public async Task Several_runs_can_copy_at_the_same_time()
    {
        var source = new FileInfo(Write("app/Shop.pdb", new string('x', 100_000)));

        var copies = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => DebugFiles.CopyIntoProject(source, "0123456789abcdef", Native))));

        copies.Should().OnlyContain(c => c != null).And.OnlyContain(c => c == copies[0]);
        new FileInfo(copies[0]!).Length.Should().Be(100_000);
    }

    [Fact]
    public async Task Runner_puts_the_file_beside_the_program_under_its_recorded_name()
    {
        using var ghidra = new FakeGhidra(succeeds: true);
        var debug = Write("app/other name.pdb", "x");
        File.SetAttributes(debug, FileAttributes.ReadOnly);

        var result = await new GhidraHeadlessRunner(ghidra.Launcher).RunAsync(Program(Recorded), Path.Combine(_dir, "work"),
            new GhidraRunOptions { DebugFilePath = debug, DebugFileSha256 = await NativeAnalysisCache.HashFileAsync(debug) });
        File.SetAttributes(debug, FileAttributes.Normal);

        result.Success.Should().BeTrue(result.ErrorMessage);
        ghidra.FilesBesideProgram().Should().Contain("Shop.pdb").And.Contain("program.bin").And.NotContain("other name.pdb");
        ghidra.Arguments().Should().NotContain(a => a.Contains("Shop") || a.Contains(_dir), "only paths that Prybar chose go to the launcher");
        Directory.Exists(Path.GetDirectoryName(ghidra.Arguments()[0])).Should().BeFalse("a read-only copy must not stop the deletion");
    }

    [Fact]
    public async Task Runner_does_not_use_a_file_that_changed_after_it_was_hashed()
    {
        using var ghidra = new FakeGhidra(succeeds: true);

        var result = await new GhidraHeadlessRunner(ghidra.Launcher).RunAsync(Program(Recorded), Path.Combine(_dir, "work"),
            new GhidraRunOptions { DebugFilePath = Write("app/Shop.pdb", "x"), DebugFileSha256 = "other" });

        result.Success.Should().BeFalse();
        result.DebugFileFailed.Should().BeTrue();
        ghidra.WasStarted.Should().BeFalse();
    }

    [Fact]
    public void Cache_key_names_the_debug_file()
    {
        var without = new GhidraRunOptions().ParameterKey();

        without.Should().NotContain("pdb");
        new GhidraRunOptions { DebugFilePath = "a", DebugFileSha256 = "12ab" }.ParameterKey().Should().Be(without + ";pdb=12ab");
        new GhidraRunOptions { DebugFilePath = "a" }.Invoking(o => o.ParameterKey()).Should().Throw<InvalidOperationException>("a key without the content would serve wrong results");
    }

    [Fact]
    public async Task Adding_the_file_later_does_not_serve_the_old_result()
    {
        var program = Program(Recorded);
        using var without = new FakeGhidra(succeeds: true);
        using var with = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        using var again = new FakeGhidra(succeeds: true);

        var first = await AnalyzeAsync(program, without, await ProvideAsync(program));
        Write("app/Shop.pdb", "x");
        var second = await AnalyzeAsync(program, with, await ProvideAsync(program));
        var third = await AnalyzeAsync(program, again, await ProvideAsync(program));

        first.DebugFile.Should().Be(new DebugFileInfo("Shop.pdb", DebugFileState.NotFound, null));
        first.Limitations.Should().ContainSingle(l => l == NotFound);
        first.Evidence.Single(e => e.Provider == "ghidra").Limitations.Should().Contain(NotFound);
        with.WasStarted.Should().BeTrue();
        second.DebugFile!.State.Should().Be(DebugFileState.Used);
        second.DebugFile.Sha256.Should().Be(await NativeAnalysisCache.HashFileAsync(Path.Combine(_dir, "app", "Shop.pdb")));
        second.Limitations.Should().NotContain(l => l.Contains("debug file"));
        again.WasStarted.Should().BeFalse("nothing changed since");
        third.DebugFile.Should().Be(second.DebugFile);
    }

    [Fact]
    public async Task State_is_Refused_when_Ghidra_did_not_load_it()
    {
        var program = Program(Recorded);
        Write("app/Shop.pdb", "of another build");
        using var ghidra = new FakeGhidra(succeeds: true, loadsDebugFile: false);

        var info = await AnalyzeAsync(program, ghidra, await ProvideAsync(program));

        info.DebugFile!.State.Should().Be(DebugFileState.Refused);
        info.DebugFile.Sha256.Should().NotBeNull();
        info.Limitations.Should().ContainSingle(l => l == OtherBuild);
        info.Evidence.Single(e => e.Provider == "ghidra").Limitations.Should().Contain(OtherBuild);
        Json(info).Should().NotContain("build\\\\shop");
    }

    [Fact]
    public async Task Later_run_without_the_original_folder_uses_the_copy_in_the_project()
    {
        var program = Program(Recorded);
        var original = Write("app/Shop.pdb", "x");
        var copy = (await ProvideAsync(program))!;
        File.Delete(original);

        (await ProvideAsync(program)).Should().Be(copy).And.StartWith(Path.Combine(Native, "debug-files"));

        using var ghidra = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        (await AnalyzeAsync(program, ghidra, copy)).DebugFile!.State.Should().Be(DebugFileState.Used);
        (await ProvideAsync(Program(Recorded, "other.exe", Machine.Amd64))).Should().BeNull("it belongs to another program");
    }

    [Fact]
    public async Task Changed_file_beside_the_program_replaces_the_copy()
    {
        var program = Program(Recorded);
        Write("app/Shop.pdb", "one");
        await ProvideAsync(program);
        Write("app/Shop.pdb", "two");

        (await File.ReadAllTextAsync((await ProvideAsync(program))!)).Should().Be("two");
    }

    [WindowsFact]
    public async Task Locked_file_does_not_stop_the_analysis()
    {
        var program = Program(Recorded);
        using var held = new FileStream(Write("app/Shop.pdb", "x"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var ghidra = new FakeGhidra(succeeds: true);

        var info = await AnalyzeAsync(program, ghidra, await ProvideAsync(program));

        info.Functions.Should().ContainSingle();
        info.DebugFile.Should().Be(new DebugFileInfo("Shop.pdb", DebugFileState.NotUsed, null));
        info.Limitations.Should().ContainSingle(l => l == NotReadable).And.NotContain(NotFound);
        ghidra.FilesBesideProgram().Should().NotContain("Shop.pdb");
    }

    [Theory]
    [InlineData(NativeEngine.Zword, true)]
    [InlineData(NativeEngine.Auto, false)]
    [InlineData(NativeEngine.None, true)]
    public async Task State_is_NotUsed_when_no_result_of_Ghidra_was_used(NativeEngine engine, bool ghidraWorks)
    {
        var program = Program(Recorded);
        var debug = Write("app/Shop.pdb", "x");
        using var ghidra = new FakeGhidra(succeeds: ghidraWorks);

        var found = await AnalyzeAsync(program, ghidra, debug, engine);
        var missing = await AnalyzeAsync(program, ghidra, null, engine);

        found.DebugFile!.State.Should().Be(DebugFileState.NotUsed);
        found.DebugFile.Sha256.Should().NotBeNull();
        found.Limitations.Should().NotContain(l => l.Contains("debug file"));
        missing.DebugFile!.State.Should().Be(DebugFileState.NotFound);
        missing.Limitations.Count(l => l == NotFound).Should().Be(engine == NativeEngine.None ? 0 : 1, "it speaks about names of functions");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task State_stays_with_the_functions_of_an_earlier_run(bool wasFoundFirst)
    {
        var program = Program(Recorded);
        var debug = Write("app/Shop.pdb", "x");
        using var works = new FakeGhidra(succeeds: true, loadsDebugFile: wasFoundFirst);
        using var broken = new FakeGhidra(succeeds: false);
        var first = await AnalyzeAsync(program, works, wasFoundFirst ? debug : null, NativeEngine.Auto);
        var failed = await AnalyzeAsync(program, broken, wasFoundFirst ? null : debug, NativeEngine.Auto, useCache: false);
        NativeBinaryAnalyzer.FunctionEngine(failed).Should().Be("zword");

        var kept = EarlierResults.Keep(first, EarlierResults.Keep(first, failed));

        NativeBinaryAnalyzer.FunctionEngine(kept).Should().Be("ghidra");
        kept.DebugFile.Should().Be(first.DebugFile);
        kept.Limitations.Count(l => l == NotFound).Should().Be(wasFoundFirst ? 0 : 1);
        EarlierResults.Keep(first with { DebugFile = null }, failed).DebugFile.Should().Be(failed.DebugFile, "knowledge written before does not say");
    }

    [Fact]
    public async Task Kept_pseudocode_says_that_its_names_can_differ()
    {
        var program = Program(Recorded);
        using var without = new FakeGhidra(succeeds: true);
        using var with = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        var first = await AnalyzeAsync(program, without, null);
        first = first with { Functions = [.. first.Functions.Select(f => f with { Pseudocode = "void FUN_1(void) {}" })] };
        var second = await AnalyzeAsync(program, with, Write("app/Shop.pdb", "x"));

        EarlierResults.Keep(first, second).Limitations.Should().ContainSingle(l => l.StartsWith("The pseudocode of 1 of 1") && l.EndsWith("Names in it can differ, because only one of the two runs used the debug file."));
        EarlierResults.Keep(first with { DebugFile = second.DebugFile }, second).Limitations.Should().ContainSingle(l => l.StartsWith("The pseudocode of 1 of 1") && !l.Contains("Names"));
    }

    [Fact]
    public async Task File_that_is_no_Windows_program_has_no_debug_file()
    {
        using var ghidra = new FakeGhidra(succeeds: true);

        (await AnalyzeAsync(Write("a.bin", "text"), ghidra, null)).DebugFile.Should().BeNull();
        (await AnalyzeAsync(Program(null), ghidra, null)).DebugFile!.State.Should().Be(DebugFileState.NotRecorded);
    }

    [Fact]
    public void Knowledge_keeps_the_debug_file()
    {
        var info = new NativeBinaryInfo { Path = "a.exe", Sha256 = "1", Format = BinaryFormat.Pe, DebugFile = new DebugFileInfo("Shop.pdb", DebugFileState.NotFound, null) };

        JsonSerializer.Deserialize<NativeBinaryInfo>(Json(info), NativeBinaryAnalyzer.JsonOptions)!.DebugFile.Should().Be(info.DebugFile);
        Json(info).Should().Contain("\"notFound\"");
    }

    private FileInfo? Find(string program, string? folder) => DebugFiles.Find(program, folder, letter => letter == 'C' ? Drive : null);

    private Task<string?> ProvideAsync(string program) => DebugFiles.ProvideAsync(program, Path.Combine(_dir, "app"), Native, default);

    private Task<NativeBinaryInfo> AnalyzeAsync(string program, FakeGhidra ghidra, string? debugFile, NativeEngine engine = NativeEngine.Ghidra, bool useCache = true) =>
        NativeBinaryAnalyzer.AnalyzeAsync(program, "native/binaries/shop.exe", null, new NativeAnalysisOptions
        {
            Engine = engine,
            GhidraPath = ghidra.Launcher,
            ZwordRunner = Zword(),
            DebugFilePath = debugFile,
            UseCache = useCache,
            WorkDirectory = Path.Combine(_dir, "analysis"),
        });

    private static FakeZword Zword() => new FakeZword { Tsv = FakeZword.Row(0x1000, "complete", "void Start(void) {\n}\n") }
        .On("--version", "zword 0.2.4")
        .On("functions", """{"status":"complete","functions":[],"next_offset":null}""")
        .On("sweep-export", FakeZword.SweepReply(1));

    private static string Json(NativeBinaryInfo info) => JsonSerializer.Serialize(info, NativeBinaryAnalyzer.JsonOptions);

    private string Empty() => Directory.CreateDirectory(Path.Combine(_dir, "empty")).FullName;

    /// <summary>A program in the folder app, with the path of its debug file as the linker writes it.</summary>
    private string Program(string? recorded, string name = "shop.exe", Machine machine = Machine.I386) => Write("app/" + name, NativePe(recorded, machine));

    /// <summary>A .NET program without the header that makes it one: the rest is an ordinary program with a code section.</summary>
    private static byte[] NativePe(string? recorded, Machine machine = Machine.I386)
    {
        var image = TestAssembly.CreateProgram("Shop", "Shop", "Program", new TestAssembly.Build { Machine = machine, Pdb = recorded });
        using var pe = new PEReader(new MemoryStream(image));
        var headers = pe.PEHeaders;
        var directories = headers.PEHeaderStartOffset + (headers.PEHeader!.Magic == PEMagic.PE32 ? 96 : 112);
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(directories + 14 * 8), 0);
        return image;
    }

    private string Write(string relative, string content) => Write(relative, System.Text.Encoding.UTF8.GetBytes(content));

    private string Write(string relative, byte[] content)
    {
        var path = Path.GetFullPath(Path.Combine(_dir, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
