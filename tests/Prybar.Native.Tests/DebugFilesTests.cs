using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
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
    private const string OtherBuild = "The debug file Shop.pdb could not be loaded by Ghidra, because it belongs to another build or is damaged, and was not used.";
    private const string GhidraFailed = "The debug file Shop.pdb made Ghidra fail and was not used.";
    private const string NotReadable = "The debug file Shop.pdb could not be read and was not used.";

    private const string TimedOut = "Ghidra stopped its analysis at the time limit; functions, calls and names can be missing. " + MoreTime;
    private const string MoreTime = "Raise --ghidra-timeout (in minutes; the analysis only gets more time with a value above 30) and run the analysis again.";
    private static readonly DateTime LongAgo = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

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
    public async Task Refuses_a_name_that_a_batch_file_could_misread(string name)
    {
        // On Windows, the colon does not make a file of that name.
        if (name is not "a.pdb:s.pdb")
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

    [WindowsFact]
    public void Names_of_devices_are_refused()
    {
        DebugFiles.NameOf(@"C:\x\NUL.pdb").Should().BeNull();
        DebugFiles.NameOf(@"C:\x\com1.x.pdb").Should().BeNull();
        var asked = false;
        DebugFiles.Find(Program(@"C:\NUL\a.pdb"), Empty(), _ =>
        {
            asked = true;
            return Drive;
        }).Should().BeNull();
        asked.Should().BeFalse("a folder can be a device too");
    }

    [UnixFact]
    public async Task Pipe_is_not_opened()
    {
        var program = Program(Recorded);
        var pipe = Path.Combine(_dir, "app", "Shop.pdb");
        using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", [pipe]))
            await mkfifo.WaitForExitAsync();

        (await ProvideAsync(program)).Should().BeNull();
        (await DebugFiles.CopyIntoProjectAsync(new FileInfo(pipe), "0123456789abcdef", Native)).Should().BeNull();
        (await RecordedDebugFile.ReadAsync(NativePe(Recorded), pipe, default))!.InfoFor(null).State.Should().Be(DebugFileState.NotFound);
    }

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
    public void Old_entry_of_Visual_Cpp_6_names_a_debug_file()
    {
        var recorded = Write("drive-c/build/shop/Shop.pdb", "x");
        var program = WithEntries((DebugDirectoryEntryType.CodeView, Nb10(Recorded + "\0rest")));

        DebugFiles.RecordedPath(program).Should().Be(Recorded);
        Find(program, Empty())!.FullName.Should().Be(recorded);
        DebugFiles.RecordedPath(WithEntries((DebugDirectoryEntryType.CodeView, Nb10("a.pdb")))).Should().Be("a.pdb", "the entry can end without a terminator");
    }

    [Fact]
    public void Old_path_with_other_characters_is_only_used_for_its_name()
    {
        // The code page of the computer that built the program is not known.
        Write("drive-c/b\u00FCro/Shop.pdb", "x");
        var program = WithEntries((DebugDirectoryEntryType.CodeView, Nb10("C:\\b\u00FCro\\Shop.pdb\0")));
        var beside = Write("other/Shop.pdb", "x");

        Find(program, Empty()).Should().BeNull();
        Find(program, Path.Combine(_dir, "other"))!.FullName.Should().Be(beside);
        DebugFiles.NameOf(DebugFiles.RecordedPath(WithEntries((DebugDirectoryEntryType.CodeView, Nb10("C:\\x\\B\u00FCro.pdb\0"))))).Should().BeNull();
    }

    [Theory]
    [InlineData("NB09")]
    [InlineData("NB11")]
    [InlineData("XXXX")]
    public async Task Entry_that_names_no_debug_file_counts_as_none(string signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var entry = Nb10("C:\\x\\Shop.pdb\0");
        System.Text.Encoding.ASCII.GetBytes(signature).CopyTo(entry, 0);
        using var ghidra = new FakeGhidra(succeeds: true);

        (await AnalyzeAsync(WithEntries((DebugDirectoryEntryType.CodeView, entry)), ghidra, null)).DebugFile!.State.Should().Be(DebugFileState.NotRecorded);
    }

    [Fact]
    public void Entries_that_cannot_be_used_are_skipped()
    {
        byte[][] unusable = [[1], Nb10(string.Empty), Nb10("\0x"), [.. "NB09"u8, .. new byte[20]], [.. "RSDS"u8, 1], new byte[5000]];
        var good = Nb10(Recorded + "\0");

        foreach (var bad in unusable)
        {
            DebugFiles.RecordedPath(WithEntries((DebugDirectoryEntryType.CodeView, bad))).Should().BeNull();
            DebugFiles.RecordedPath(WithEntries((DebugDirectoryEntryType.CodeView, bad), (DebugDirectoryEntryType.CodeView, good))).Should().Be(Recorded);
        }
        const DebugDirectoryEntryType misc = (DebugDirectoryEntryType)4;
        DebugFiles.RecordedPath(WithEntries((misc, good), (DebugDirectoryEntryType.CodeView, good))).Should().Be(Recorded);
        DebugFiles.RecordedPath(WithEntries((misc, good))).Should().BeNull();
    }

    [Theory]
    [InlineData(uint.MaxValue, null)]
    [InlineData(0x7FFF_FFF0u, null)]
    [InlineData(null, uint.MaxValue)]
    [InlineData(null, 0x7FFF_FFF0u)]
    [InlineData(null, 0u)]
    [InlineData(uint.MaxValue, 40u)]
    public void Old_entry_outside_the_file_is_not_read(uint? position, uint? size)
    {
        var program = WithEntries((DebugDirectoryEntryType.CodeView, Nb10(Recorded + "\0")));
        var image = File.ReadAllBytes(program);
        int entry;
        using (var pe = new PEReader(new MemoryStream(image)))
            pe.PEHeaders.TryGetDirectoryOffset(pe.PEHeaders.PEHeader!.DebugTableDirectory, out entry).Should().BeTrue();
        if (size is { } s)
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(entry + 16), s);
        if (position is { } p)
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(entry + 24), p);

        DebugFiles.RecordedPath(Write("app/changed.exe", image)).Should().BeNull();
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
    public async Task Copies_with_other_content_stand_side_by_side()
    {
        var source = new FileInfo(Write("app/Shop.pdb", "one")) { IsReadOnly = true };
        const string sha = "0123456789abcdef";

        var one = (await DebugFiles.CopyIntoProjectAsync(source, sha, Native))!;

        one.Should().Be(Path.Combine(Native, "debug-files", "0123456789ab", (await NativeAnalysisCache.HashFileAsync(source.FullName))[..12], "Shop.pdb"));
        File.GetAttributes(one).Should().NotHaveFlag(FileAttributes.ReadOnly);
        (await DebugFiles.CopyIntoProjectAsync(source, sha, Native)).Should().Be(one);
        source.IsReadOnly = false;
        var two = (await DebugFiles.CopyIntoProjectAsync(new FileInfo(Write("app/Shop.pdb", "two")), sha, Native))!;
        (await File.ReadAllTextAsync(one)).Should().Be("one");
        (await File.ReadAllTextAsync(two)).Should().Be("two");
        Directory.GetFiles(Path.Combine(Native, "debug-files"), "*", SearchOption.AllDirectories).Should().BeEquivalentTo(one, two);
        Directory.GetFileSystemEntries(Path.Combine(Native, "work")).Should().BeEmpty();

        await File.WriteAllTextAsync(one, "damaged");
        File.SetAttributes(one, FileAttributes.ReadOnly);
        (await DebugFiles.CopyIntoProjectAsync(new FileInfo(Write("app/Shop.pdb", "one")), sha, Native)).Should().Be(one);
        (await File.ReadAllTextAsync(one)).Should().Be("one", "the content did not fit the folder any more");
    }

    [Fact]
    public async Task Copying_stops_at_the_limit_and_when_it_is_cancelled()
    {
        var source = Write("app/Shop.pdb", "12345");

        (await DebugFiles.CopyAsync(source, Path.Combine(_dir, "at"), 5, default)).Should().Be(await NativeAnalysisCache.HashFileAsync(source));
        (await DebugFiles.CopyAsync(source, Path.Combine(_dir, "over"), 4, default)).Should().BeNull();
        await FluentActions.Awaiting(() => DebugFiles.CopyIntoProjectAsync(new FileInfo(source), "0123456789abcdef", Native, new CancellationToken(canceled: true)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Several_runs_can_copy_at_the_same_time()
    {
        var source = new FileInfo(Write("app/Shop.pdb", new string('x', 100_000)));

        var copies = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => DebugFiles.CopyIntoProjectAsync(source, "0123456789abcdef", Native))));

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
        copy.Path.Should().StartWith(Path.Combine(Native, "debug-files"));
        File.Delete(original);

        (await ProvideAsync(program)).Should().Be(copy);

        using var ghidra = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        (await AnalyzeAsync(program, ghidra, copy)).DebugFile!.State.Should().Be(DebugFileState.Used);
        (await ProvideAsync(Program(Recorded, "other.exe", Machine.Amd64))).Should().BeNull("it belongs to another program");
    }

    [Fact]
    public async Task Relative_project_folder_gives_a_full_path()
    {
        var program = Program(Recorded);
        Write("app/Shop.pdb", "x");
        var project = "prybar-relative-" + Guid.NewGuid().ToString("N");
        try
        {
            var provided = (await DebugFiles.ProvideAsync(program, [], Path.Combine(project, "native"), new NativeAnalysisOptions { Engine = NativeEngine.Ghidra, GhidraPath = Write("analyzeHeadless", "x") }))!;

            provided.Path.Should().StartWith(Path.GetFullPath(project));
            provided.NativeDirectory.Should().Be(Path.GetFullPath(Path.Combine(project, "native")));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
        }
    }

    [Fact]
    public async Task Copy_that_Ghidra_loaded_comes_before_a_newer_file()
    {
        var program = Program(Recorded);
        Write("app/Shop.pdb", "good");
        using var loads = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        using var refuses = new FakeGhidra(succeeds: true);
        var good = (await ProvideAsync(program))!;
        await AnalyzeAsync(program, loads, good);
        Write("app/Shop.pdb", "of the next build");

        (await ProvideAsync(program)).Should().Be(good);
        await AnalyzeAsync(program, loads, good, NativeEngine.Zword);
        (await ProvideAsync(program)).Should().Be(good, "zword does not use it, which says nothing about it");
        var other = Program(Recorded, "other.exe", Machine.Amd64);
        (await ProvideAsync(other)).Should().NotBe(good, "that is another program");

        // It was loaded once, but not any more: the new file comes first, and both stay.
        await AnalyzeAsync(program, refuses, good, useCache: false);
        var rebuilt = (await ProvideAsync(program))!;
        (await File.ReadAllTextAsync(rebuilt.Path)).Should().Be("of the next build");
        (await File.ReadAllTextAsync(good.Path)).Should().Be("good");
        File.Delete(Path.Combine(_dir, "app", "Shop.pdb"));
        File.SetLastWriteTimeUtc(good.Path, DateTime.UtcNow.AddHours(-1));
        (await ProvideAsync(program)).Should().Be(rebuilt, "it is the newest copy");
        File.SetLastWriteTimeUtc(rebuilt.Path, DateTime.UtcNow.AddHours(-2));
        (await ProvideAsync(program)).Should().Be(good);

        await AnalyzeAsync(program, loads, good);
        await File.WriteAllTextAsync(good.Path, "changed by hand");
        Write("app/Shop.pdb", "good");
        (await File.ReadAllTextAsync((await ProvideAsync(program))!.Path)).Should().Be("good", "a copy with another hash is not the one that was loaded");
    }

    [Fact]
    public async Task Of_two_loaded_copies_the_last_one_comes_first()
    {
        var program = Program(Recorded);
        using var loads = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        Write("app/Shop.pdb", "one");
        var one = (await ProvideAsync(program))!;
        Write("app/Shop.pdb", "two");
        var two = (await ProvideAsync(program))!;
        await AnalyzeAsync(program, loads, two);
        await AnalyzeAsync(program, loads, one);
        File.SetLastWriteTimeUtc(Path.Combine(Path.GetDirectoryName(two.Path)!, "loaded"), DateTime.UtcNow.AddHours(-1));

        (await ProvideAsync(program)).Should().Be(one);
        Directory.GetFiles(Path.Combine(_dir, "app")).Should().BeEquivalentTo(program, Path.Combine(_dir, "app", "Shop.pdb"));
    }

    [Theory]
    [InlineData("fail", true, false)]
    [InlineData("time out", true, false)]
    [InlineData(null, false, true)]
    public async Task Copy_that_makes_Ghidra_fail_is_not_preferred_any_more(string? how, bool worksWithoutIt, bool stays)
    {
        var program = Program(Recorded);
        Write("app/Shop.pdb", "x");
        using var loads = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        using var fails = new FakeGhidra(succeeds: worksWithoutIt, withDebugFile: how);
        var copy = (await ProvideAsync(program))!;
        await AnalyzeAsync(program, loads, copy);
        Write("app/Shop.pdb", "of the next build");

        await AnalyzeAsync(program, fails, copy, useCache: false);

        (await ProvideAsync(program) == copy).Should().Be(stays, "it is not to blame when Ghidra fails without it too");
    }

    [Theory]
    [InlineData("given", true)]
    [InlineData("given", false)]
    [InlineData("not copied", true)]
    [InlineData("not copied", false)]
    [InlineData("zword first", true)]
    [InlineData("zword first", false)]
    public async Task File_of_the_user_named_like_the_marker_is_not_touched(string how, bool loadsIt)
    {
        var program = Program(Recorded, machine: how == "zword first" ? Machine.Amd64 : Machine.I386);
        using var ghidra = new FakeGhidra(succeeds: true, loadsDebugFile: loadsIt);
        var (folder, theirs) = await LikeInTheProjectAsync(program, "vendor");
        if (how == "not copied")
            Write("project/native", "no folder can be made here");
        var debug = how == "given" ? new ProvidedDebugFile(Path.Combine(folder, "Shop.pdb"))
            : (await DebugFiles.ProvideAsync(program, [folder], Native, new NativeAnalysisOptions { Engine = how == "zword first" ? NativeEngine.Auto : NativeEngine.Ghidra, ZwordRunner = Zword(), GhidraPath = ghidra.Launcher }))!;
        debug.Path.Should().Be(Path.Combine(folder, "Shop.pdb"));

        (await AnalyzeAsync(program, ghidra, debug)).DebugFile!.State.Should().Be(loadsIt ? DebugFileState.Used : DebugFileState.Refused);

        await ShouldBeUntouchedAsync(theirs);
    }

    [Theory]
    [InlineData("debug-files", true)]
    [InlineData("debug-files", false)]
    [InlineData("program", true)]
    [InlineData("content", false)]
    public async Task Marker_is_not_written_or_deleted_through_a_linked_folder(string level, bool loadsIt)
    {
        var program = Program(Recorded);
        using var ghidra = new FakeGhidra(succeeds: true, loadsDebugFile: loadsIt);
        var (folder, theirs) = await LikeInTheProjectAsync(program, "vendor");
        var copy = Path.Combine(Native, Path.GetRelativePath(Path.Combine(_dir, "vendor"), folder));
        var (link, target) = level switch
        {
            "debug-files" => (Path.GetDirectoryName(Path.GetDirectoryName(copy))!, Path.GetDirectoryName(Path.GetDirectoryName(folder))!),
            "program" => (Path.GetDirectoryName(copy)!, Path.GetDirectoryName(folder)!),
            _ => (copy, folder),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        RunDirectoryTests.Link(link, target);
        Write("app/Shop.pdb", "x");

        (await ProvideAsync(program))!.Path.Should().Be(Path.Combine(_dir, "app", "Shop.pdb"), "nothing is copied through a link either");
        await AnalyzeAsync(program, ghidra, new ProvidedDebugFile(Path.Combine(copy, "Shop.pdb")) { NativeDirectory = Native });

        await ShouldBeUntouchedAsync(theirs);
        Directory.Delete(link);
    }

    [FileLinkFact]
    public async Task Marker_that_is_a_link_is_not_followed()
    {
        var program = Program(Recorded);
        Write("app/Shop.pdb", "x");
        using var loads = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        using var refuses = new FakeGhidra(succeeds: true);
        var copy = (await ProvideAsync(program))!;
        var (_, theirs) = await LikeInTheProjectAsync(program, "vendor");
        var marker = Path.Combine(Path.GetDirectoryName(copy.Path)!, "loaded");
        File.CreateSymbolicLink(marker, theirs);

        await AnalyzeAsync(program, loads, copy);
        await AnalyzeAsync(program, refuses, copy, useCache: false);

        new FileInfo(marker).LinkTarget.Should().Be(theirs);
        await ShouldBeUntouchedAsync(theirs);
        Write("app/Shop.pdb", "of the next build");
        (await ProvideAsync(program)).Should().NotBe(copy, "a link is not a marker");
    }

    [Fact]
    public async Task Marker_that_exists_only_gets_a_new_time_and_can_be_read_only()
    {
        var program = Program(Recorded);
        Write("app/Shop.pdb", "x");
        using var loads = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        using var refuses = new FakeGhidra(succeeds: true);
        var copy = (await ProvideAsync(program))!;
        var marker = Path.Combine(Path.GetDirectoryName(copy.Path)!, "loaded");
        await File.WriteAllTextAsync(marker, "content");
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddDays(-1));

        await AnalyzeAsync(program, loads, copy);
        (await File.ReadAllTextAsync(marker)).Should().Be("content");
        File.GetLastWriteTimeUtc(marker).Should().BeAfter(DateTime.UtcNow.AddHours(-1));

        File.SetAttributes(marker, FileAttributes.ReadOnly);
        await AnalyzeAsync(program, refuses, copy, useCache: false);
        File.Exists(marker).Should().BeFalse();
    }

    /// <summary>A folder of the user with the same names as one in the project, and with a file named like the marker.</summary>
    private async Task<(string Folder, string Theirs)> LikeInTheProjectAsync(string program, string root)
    {
        var sha = await NativeAnalysisCache.HashFileAsync(program);
        var debugSha = await NativeAnalysisCache.HashFileAsync(Write("x", "x"));
        var folder = $"{root}/debug-files/{sha[..12]}/{debugSha[..12]}";
        var debug = Write(folder + "/Shop.pdb", "x");
        var theirs = Write(folder + "/loaded", "theirs");
        File.SetLastWriteTimeUtc(theirs, LongAgo);
        return (Path.GetDirectoryName(debug)!, theirs);
    }

    private static async Task ShouldBeUntouchedAsync(string theirs)
    {
        (await File.ReadAllTextAsync(theirs)).Should().Be("theirs");
        File.GetLastWriteTimeUtc(theirs).Should().Be(LongAgo);
        Directory.GetFileSystemEntries(Path.GetDirectoryName(theirs)!).Should().HaveCount(2);
    }

    [Fact]
    public async Task File_outside_the_project_gets_no_marker()
    {
        var program = Program(Recorded);
        using var loads = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        var beside = Write("app/Shop.pdb", "x");

        (await AnalyzeAsync(program, loads, beside)).DebugFile!.State.Should().Be(DebugFileState.Used);

        Directory.GetFiles(Path.Combine(_dir, "app")).Should().BeEquivalentTo(program, beside);
    }

    [Fact]
    public async Task Same_program_in_two_folders_is_looked_up_beside_each()
    {
        var program = Program(Recorded);
        Write("second/Shop.pdb", "x");

        (await DebugFiles.ProvideAsync(program, [Path.Combine(_dir, "app"), Path.Combine(_dir, "second")], Native, new NativeAnalysisOptions { Engine = NativeEngine.None }))!
            .Path.Should().Be(Path.Combine(_dir, "second", "Shop.pdb"));
    }

    [Theory]
    [InlineData(NativeEngine.Ghidra, Machine.Amd64, true, true)]
    [InlineData(NativeEngine.Auto, Machine.I386, true, true)]
    [InlineData(NativeEngine.Auto, Machine.Amd64, true, false)]
    [InlineData(NativeEngine.Auto, Machine.I386, false, false)]
    [InlineData(NativeEngine.Zword, Machine.I386, true, false)]
    [InlineData(NativeEngine.None, Machine.I386, true, false)]
    public async Task File_is_only_copied_when_Ghidra_is_the_engine(NativeEngine engine, Machine machine, bool hasGhidra, bool copied)
    {
        var program = Program(Recorded, machine: machine);
        var original = Write("app/Shop.pdb", "x");
        using var ghidra = new FakeGhidra(succeeds: true);

        var path = await DebugFiles.ProvideAsync(program, [], Native,
            new NativeAnalysisOptions { Engine = engine, ZwordRunner = Zword(), GhidraPath = hasGhidra ? ghidra.Launcher : Path.Combine(_dir, "none"), UseGhidra = hasGhidra });

        path!.Path.Should().Match(p => copied ? p.StartsWith(Native, StringComparison.Ordinal) : p == original);
        Directory.Exists(Path.Combine(Native, "debug-files")).Should().Be(copied);
    }

    [Theory]
    [InlineData("fail")]
    [InlineData("time out")]
    public async Task Debug_file_that_stops_Ghidra_does_not_cost_the_functions(string how)
    {
        var program = Program(Recorded);
        var damaged = Write("app/Shop.pdb", "damaged");
        using var ghidra = new FakeGhidra(succeeds: true, withDebugFile: how);

        var info = await AnalyzeAsync(program, ghidra, damaged);

        ghidra.Runs.Should().Be(2);
        ghidra.FilesBesideProgram().Should().NotContain("Shop.pdb");
        info.Functions.Should().ContainSingle();
        info.DebugFile.Should().Be(new DebugFileInfo("Shop.pdb", DebugFileState.NotUsed, await NativeAnalysisCache.HashFileAsync(damaged)));
        info.Limitations.Should().ContainSingle(l => l == GhidraFailed).And.NotContain(l => l.Contains("run failed"));
        info.Evidence.Single(e => e.Provider == "ghidra").Limitations.Should().Contain(GhidraFailed);

        (await AnalyzeAsync(program, ghidra, damaged)).DebugFile!.State.Should().Be(DebugFileState.NotUsed);
        ghidra.Runs.Should().Be(3, "the result with the debug file was not stored, the one without it was");
        using var repaired = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        (await AnalyzeAsync(program, repaired, damaged)).DebugFile!.State.Should().Be(DebugFileState.Used, "nothing stops a later run from trying again");
    }

    [Fact]
    public async Task Result_with_a_loaded_debug_file_is_kept_when_the_analysis_timed_out()
    {
        using var ghidra = new FakeGhidra(succeeds: true, loadsDebugFile: true, withDebugFile: "time out");

        var info = await AnalyzeAsync(Program(Recorded), ghidra, Write("app/Shop.pdb", "x"));

        ghidra.Runs.Should().Be(1);
        info.DebugFile!.State.Should().Be(DebugFileState.Used);
    }

    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 2)]
    [InlineData(false, false, 1)]
    public async Task Result_of_an_analysis_that_timed_out_says_so_and_is_not_stored(bool hasDebugFile, bool loadsIt, int runs)
    {
        var program = Program(Recorded);
        var debug = hasDebugFile ? Write("app/Shop.pdb", "x") : null;
        using var slow = new FakeGhidra(succeeds: true, loadsDebugFile: loadsIt, timesOut: true);
        using var complete = new FakeGhidra(succeeds: true, loadsDebugFile: loadsIt);

        var first = await AnalyzeAsync(program, slow, debug);
        var later = await AnalyzeAsync(program, complete, debug);

        slow.Runs.Should().Be(runs);
        first.Functions.Should().ContainSingle();
        first.Limitations.Should().ContainSingle(l => l == TimedOut);
        first.Evidence.Single(e => e.Provider == "ghidra").Limitations.Should().Contain(TimedOut);
        complete.Runs.Should().Be(1, "an incomplete result must not stand in for one with more time");
        later.Limitations.Should().NotContain(TimedOut);
        later.Evidence.Single(e => e.Provider == "ghidra").Limitations.Should().NotContain(TimedOut);
    }

    [Fact]
    public async Task Analysis_that_timed_out_without_functions_is_no_proof_that_there_are_none()
    {
        using var ghidra = new FakeGhidra(succeeds: true, timesOut: true, findsFunction: false);

        var info = await AnalyzeAsync(Program(null), ghidra, null);

        info.Engine!.Outcome.Should().Be(EngineOutcome.Failed);
        info.Limitations.Should().ContainSingle(l => l == "Ghidra run failed: it stopped its analysis at the time limit and had found no functions");
    }

    [Theory]
    [InlineData(null, NativeEngine.Ghidra)]
    [InlineData("other", NativeEngine.Ghidra)]
    [InlineData(null, NativeEngine.Auto)]
    public async Task Complete_functions_replace_those_of_an_analysis_that_timed_out(string? debugFile, NativeEngine engine)
    {
        var program = Program(Recorded, machine: engine == NativeEngine.Auto ? Machine.Amd64 : Machine.I386);
        using var slow = new FakeGhidra(succeeds: true, loadsDebugFile: true, timesOut: true);
        using var complete = new FakeGhidra(succeeds: true);
        var first = await AnalyzeAsync(program, slow, Write("app/Shop.pdb", "x"));
        var second = await AnalyzeAsync(program, complete, debugFile is null ? null : Write("app/Shop.pdb", debugFile), engine);

        var once = EarlierResults.Keep(first, EarlierResults.Keep(first, second));

        foreach (var info in new[] { once, EarlierResults.Keep(once, once) })
        {
            info.Functions.Should().BeSameAs(second.Functions);
            info.DebugFile.Should().Be(second.DebugFile);
            info.Limitations.Should().NotContain(TimedOut).And.NotContain(l => l.Contains("earlier run"));
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Complete_functions_are_not_replaced_by_an_analysis_that_timed_out(bool usedDebugFile, bool usesDebugFile)
    {
        var program = Program(Recorded);
        var debug = Write("app/Shop.pdb", "x");
        using var complete = new FakeGhidra(succeeds: true, loadsDebugFile: usedDebugFile);
        using var slow = new FakeGhidra(succeeds: true, loadsDebugFile: usesDebugFile, timesOut: true);
        var first = await AnalyzeAsync(program, complete, usedDebugFile ? debug : null);
        var second = await AnalyzeAsync(program, slow, usesDebugFile ? debug : null, useCache: false);
        var secondWithCode = second with
        {
            Functions = [.. second.Functions.Select(f => f with { Pseudocode = "new" })],
            Limitations = [.. second.Limitations.Where(l => l != EngineRun.NoPseudocode)],
        };
        var firstWithCode = first with { Functions = [.. first.Functions.Select(f => f with { Pseudocode = "old" })] };

        var once = EarlierResults.Keep(first, EarlierResults.Keep(first, second));

        foreach (var kept in new[] { once, EarlierResults.Keep(once, second) })
        {
            kept.Functions.Should().BeSameAs(first.Functions);
            kept.DebugFile.Should().Be(!usedDebugFile && usesDebugFile ? second.DebugFile! with { State = DebugFileState.NotUsed } : first.DebugFile);
            kept.Evidence.Count(e => e.Provider == "ghidra").Should().Be(1);
            kept.Limitations.Should().NotContain(TimedOut, "it is not true for the functions that stay").And.OnlyHaveUniqueItems();
            kept.Limitations.Should().ContainSingle(l => l.Contains(MoreTime)).Which.Should().StartWith("Functions (1, by ghidra) are from an earlier run").And.Contain("time limit");
        }

        EarlierResults.Keep(firstWithCode, secondWithCode).Functions.Should().BeSameAs(firstWithCode.Functions);
        var withCode = EarlierResults.Keep(first, EarlierResults.Keep(first, secondWithCode));
        withCode.Functions.Should().BeSameAs(secondWithCode.Functions, "code was asked for and there was none");
        withCode.Limitations.Should().ContainSingle(l => l == TimedOut);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Functions_of_an_analysis_that_timed_out_replace_others_that_did(bool usedDebugFile, bool usesDebugFile)
    {
        var program = Program(Recorded);
        var debug = Write("app/Shop.pdb", "x");
        using var before = new FakeGhidra(succeeds: true, loadsDebugFile: usedDebugFile, timesOut: true);
        using var after = new FakeGhidra(succeeds: true, loadsDebugFile: usesDebugFile, timesOut: true);
        var first = await AnalyzeAsync(program, before, usedDebugFile ? debug : null);
        var second = await AnalyzeAsync(program, after, usesDebugFile ? debug : null);

        var info = EarlierResults.Keep(first, EarlierResults.Keep(first, second));

        info.Functions.Should().BeSameAs(second.Functions);
        info.Limitations.Should().ContainSingle(l => l == TimedOut);
    }

    [Fact]
    public async Task Ghidra_is_used_for_a_32_bit_program_after_zword_also_when_it_timed_out()
    {
        var program = Program(Recorded);
        using var slow = new FakeGhidra(succeeds: true, timesOut: true);
        var first = await AnalyzeAsync(program, slow, null, NativeEngine.Zword);
        NativeBinaryAnalyzer.FunctionEngine(first).Should().Be("zword");
        var second = await AnalyzeAsync(program, slow, null, NativeEngine.Auto);

        var info = EarlierResults.Keep(first, EarlierResults.Keep(first, second));

        NativeBinaryAnalyzer.FunctionEngine(info).Should().Be("ghidra");
        info.Limitations.Should().ContainSingle(l => l == TimedOut);
    }

    [Fact]
    public async Task Functions_with_names_stay_when_the_later_analysis_timed_out_too()
    {
        var program = Program(Recorded);
        using var slow = new FakeGhidra(succeeds: true, loadsDebugFile: true, timesOut: true);
        using var slowWithout = new FakeGhidra(succeeds: true, timesOut: true);
        var first = await AnalyzeAsync(program, slow, Write("app/Shop.pdb", "x"));
        var second = await AnalyzeAsync(program, slowWithout, null);

        var kept = EarlierResults.Keep(first, EarlierResults.Keep(first, second));

        kept.DebugFile!.State.Should().Be(DebugFileState.Used);
        kept.Limitations.Should().ContainSingle(l => l == TimedOut, "it is also true for the functions that stay");
        EarlierResults.Keep(kept, second with { Functions = [], Evidence = [], Limitations = [] }).Limitations.Should().Contain(TimedOut);
    }

    [Theory]
    [InlineData("ERROR: Failed to find a supported JDK.")]
    [InlineData("ERROR: The 'java' command could not be found in your PATH or with JAVA_HOME.")]
    [InlineData("ERROR: Unable to prompt user for JDK path, no TTY detected.")]
    [InlineData("PrybarGhidraExport.java:3: error: package ghidra.program.model.sourcemap does not exist")]
    public async Task Run_is_not_repeated_when_the_debug_file_cannot_be_the_reason(string error)
    {
        using var ghidra = new FakeGhidra(succeeds: false, error: error);

        var info = await AnalyzeAsync(Program(Recorded), ghidra, Write("app/Shop.pdb", "x"));

        ghidra.Runs.Should().Be(1);
        info.DebugFile!.State.Should().Be(DebugFileState.NotUsed);
        info.Limitations.Should().NotContain(GhidraFailed).And.ContainSingle(l => l.StartsWith("Ghidra run failed"));
    }

    [Theory]
    [InlineData("fail", "the project folder is not permitted")]
    [InlineData("time out", "Analysis timed out at")]
    public async Task Output_of_the_run_with_the_debug_file_is_kept(string how, string reason)
    {
        ArgumentNullException.ThrowIfNull(how);
        var program = Program(Recorded);
        var debug = Write("app/Shop.pdb", "damaged");
        using var ghidra = new FakeGhidra(succeeds: true, withDebugFile: how);
        await AnalyzeAsync(program, ghidra, debug);
        var log = Directory.GetFiles(Path.Combine(_dir, "analysis"), "ghidra-with-debug-file.log", SearchOption.AllDirectories).Should().ContainSingle().Subject;
        Path.GetDirectoryName(log).Should().EndWith((await NativeAnalysisCache.HashFileAsync(program))[..12]);
        (await File.ReadAllTextAsync(log)).Should().Contain(reason);

        await File.WriteAllTextAsync(log, "leftover");
        using var failsAlways = new FakeGhidra(succeeds: false);
        await AnalyzeAsync(program, failsAlways, debug, useCache: false);

        (await File.ReadAllTextAsync(log)).Should().NotContain("leftover").And.Contain("not permitted");
        File.Exists(Path.Combine(Path.GetDirectoryName(log)!, "ghidra.log")).Should().BeTrue("it is the log of the second run");
    }

    [Theory]
    [InlineData(1, 600)]
    [InlineData(30, 600)]
    [InlineData(60, 1200)]
    [InlineData(10080, 201600)]
    public async Task Raising_the_time_limit_gives_the_analysis_more_time(int minutes, int seconds)
    {
        using var ghidra = new FakeGhidra(succeeds: true);

        await NativeBinaryAnalyzer.AnalyzeAsync(Program(null), "native/binaries/shop.exe", null, new NativeAnalysisOptions
        {
            Engine = NativeEngine.Ghidra,
            GhidraPath = ghidra.Launcher,
            GhidraTimeout = TimeSpan.FromMinutes(minutes),
            WorkDirectory = Path.Combine(_dir, "analysis"),
        });

        ghidra.Arguments().Should().ContainInConsecutiveOrder("-analysisTimeoutPerFile", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Debug_file_is_not_blamed_when_Ghidra_fails_without_it_too()
    {
        using var ghidra = new FakeGhidra(succeeds: false);

        var info = await AnalyzeAsync(Program(Recorded), ghidra, Write("app/Shop.pdb", "x"), NativeEngine.Auto);

        ghidra.Runs.Should().Be(2);
        info.DebugFile!.State.Should().Be(DebugFileState.NotUsed);
        info.Limitations.Should().NotContain(GhidraFailed).And.ContainSingle(l => l.StartsWith("Ghidra run failed"));
    }

    [Fact]
    public async Task Cancelled_run_is_not_repeated()
    {
        using var ghidra = new FakeGhidra(succeeds: true, withDebugFile: "hang");
        using var stop = new CancellationTokenSource();

        var stopping = Task.Run(async () =>
        {
            while (ghidra.Runs == 0)
                await Task.Delay(20);
            await stop.CancelAsync();
        });
        await FluentActions.Awaiting(() => AnalyzeAsync(Program(Recorded), ghidra, Write("app/Shop.pdb", "x"), ct: stop.Token)).Should().ThrowAsync<OperationCanceledException>();
        await stopping;

        ghidra.Runs.Should().Be(1);
    }

    [Theory]
    [InlineData("refused", "Ghidra, because it belongs to another build or is damaged, and was not used.")]
    [InlineData("fail", GhidraFailed)]
    [InlineData("x64", "were not taken.")]
    [InlineData("missing", "A later run did not find the debug file")]
    public async Task Functions_with_names_of_the_debug_file_are_not_replaced_by_poorer_ones(string why, string reason)
    {
        ArgumentNullException.ThrowIfNull(why);
        var program = Program(Recorded, machine: why == "x64" ? Machine.Amd64 : Machine.I386);
        var debug = Write("app/Shop.pdb", "x");
        using var loads = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        using var later = new FakeGhidra(succeeds: true, withDebugFile: why);
        var first = await AnalyzeAsync(program, loads, debug);
        await File.WriteAllTextAsync(debug, "other");
        var second = await AnalyzeAsync(program, later, why == "missing" ? null : debug, why == "x64" ? NativeEngine.Auto : NativeEngine.Ghidra);
        second.DebugFile!.State.Should().NotBe(DebugFileState.Used);

        var once = EarlierResults.Keep(first, EarlierResults.Keep(first, second));

        foreach (var kept in new[] { once, EarlierResults.Keep(once, second) })
        {
            kept.Functions.Should().BeSameAs(first.Functions);
            kept.DebugFile.Should().Be(first.DebugFile);
            kept.Providers.Should().Contain("ghidra").And.NotContain("zword").And.OnlyHaveUniqueItems();
            kept.Evidence.Count(e => e.Kind == EvidenceKind.Derivation && e.Provider is "zword" or "ghidra").Should().Be(1);
            kept.Limitations.Should().ContainSingle(l => l.Contains(reason)).Which.Should().StartWith("Functions (1, by ghidra) are from an earlier run");
            kept.Limitations.Should().NotContain(l => l == NotFound).And.OnlyHaveUniqueItems();
        }

        var chosen = await AnalyzeAsync(program, later, debug, NativeEngine.Zword);
        NativeBinaryAnalyzer.FunctionEngine(EarlierResults.Keep(first, chosen)).Should().Be("zword", "the user chose it");
    }

    [Fact]
    public async Task Code_that_was_asked_for_is_worth_more_than_names()
    {
        var program = Program(Recorded);
        using var ghidra = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        using var refuses = new FakeGhidra(succeeds: true);
        var first = await AnalyzeAsync(program, ghidra, Write("app/Shop.pdb", "x"));
        var second = await AnalyzeAsync(program, refuses, Write("app/Shop.pdb", "y"));
        second = second with { Functions = [.. second.Functions.Select(f => f with { Pseudocode = "code" })] };

        var info = EarlierResults.Keep(first, second);

        info.Functions.Should().ContainSingle().Which.Pseudocode.Should().Be("code");
        info.DebugFile!.State.Should().Be(DebugFileState.Refused);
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

    [Fact]
    public async Task Debug_file_of_DotNet_is_not_given_to_Ghidra()
    {
        const string note = "The debug file Shop.pdb is a debug file of .NET, which Ghidra cannot read, and was not used.";
        var program = Program(Recorded);
        var debug = Write("app/Shop.pdb", "BSJB and more");
        using var ghidra = new FakeGhidra(succeeds: true);

        var info = await AnalyzeAsync(program, ghidra, debug);
        var byZword = await AnalyzeAsync(program, ghidra, debug, NativeEngine.Zword);

        ghidra.FilesBesideProgram().Should().NotContain("Shop.pdb");
        foreach (var one in new[] { info, byZword })
        {
            one.DebugFile!.State.Should().Be(DebugFileState.NotUsed);
            one.Limitations.Should().ContainSingle(l => l == note);
            NativeBinaryAnalyzer.OnlyGhidraCouldUseDebugFile(one).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData(@"D:\a\_work\1\s\apphost.pdb")]
    [InlineData(@"D:\a\_work\1\s\singlefilehost.pdb")]
    [InlineData("AppHost.PDB")]
    public async Task Starter_of_a_DotNet_program_names_no_debug_file(string recorded)
    {
        var program = Program(recorded);
        using var ghidra = new FakeGhidra(succeeds: true);

        var info = await AnalyzeAsync(program, ghidra, await ProvideAsync(program));

        info.DebugFile.Should().Be(new DebugFileInfo(string.Empty, DebugFileState.NotRecorded, null));
        info.Limitations.Should().NotContain(l => l.Contains("debug file"));
    }

    [Theory]
    [InlineData("fail", null)]
    [InlineData("time", null)]
    [InlineData("dotnet", "The debug file Shop.pdb is a debug file of .NET, which Ghidra cannot read, and was not used.")]
    public async Task Debug_file_that_was_found_later_is_not_called_missing(string how, string? note)
    {
        var program = Program(Recorded);
        using var works = new FakeGhidra(succeeds: true);
        using var broken = new FakeGhidra(succeeds: false);
        using var stopped = new FakeGhidra(succeeds: true, loadsDebugFile: true, timesOut: true);
        var first = await AnalyzeAsync(program, works, (string?)null, NativeEngine.Auto);
        var debug = Write("app/Shop.pdb", how == "dotnet" ? "BSJB" : "x");
        var second = await AnalyzeAsync(program, how == "time" ? stopped : broken, debug, NativeEngine.Auto, useCache: false);
        first.Limitations.Should().Contain(NotFound);

        var once = EarlierResults.Keep(first, EarlierResults.Keep(first, second));

        foreach (var kept in new[] { once, EarlierResults.Keep(once, second) })
        {
            kept.Functions.Should().BeSameAs(first.Functions);
            kept.DebugFile!.State.Should().Be(DebugFileState.NotUsed);
            kept.DebugFile.Sha256.Should().NotBeNull();
            kept.Limitations.Should().NotContain(NotFound).And.OnlyHaveUniqueItems()
                .And.ContainSingle(l => l == "The debug file Shop.pdb was found since. These functions were made without it.");
            kept.Evidence.SelectMany(e => e.Limitations).Should().NotContain(NotFound);
            if (note is not null)
                kept.Limitations.Should().ContainSingle(l => l == note);
        }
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
        kept.DebugFile.Should().Be(wasFoundFirst ? first.DebugFile : failed.DebugFile);
        kept.Limitations.Should().NotContain(NotFound);
        EarlierResults.Keep(first with { DebugFile = null }, failed).DebugFile.Should().Be(failed.DebugFile, "knowledge written before does not say");
    }

    [Fact]
    public async Task Kept_pseudocode_says_that_its_names_can_differ()
    {
        var program = Program(Recorded);
        using var without = new FakeGhidra(succeeds: true);
        using var with = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        var debug = Write("app/Shop.pdb", "x");
        var code = await AnalyzeAsync(program, without, null);
        code = code with { Functions = [.. code.Functions.Select(f => f with { Pseudocode = "void FUN_1(void) {}" })] };
        var named = await AnalyzeAsync(program, with, debug);
        var codeWithNames = code with { DebugFile = named.DebugFile, Limitations = [] };
        var nameless = await AnalyzeAsync(program, without, null, NativeEngine.Ghidra) with { Engine = new EngineReport(EngineOutcome.FunctionsFound, []) { GhidraRuledOut = true } };

        var second = EarlierResults.Keep(code, named);
        var third = EarlierResults.Keep(second, named);
        Differs(second).Should().BeTrue();
        Differs(third).Should().BeTrue("the code is still that of the first run");
        Differs(EarlierResults.Keep(third, nameless)).Should().BeFalse("the first run used no debug file either");
        Differs(EarlierResults.Keep(codeWithNames, named)).Should().BeFalse();
        Differs(EarlierResults.Keep(EarlierResults.Keep(codeWithNames, nameless), named)).Should().BeFalse("code and names are from the same debug file again");

        static bool Differs(NativeBinaryInfo info) => info.Limitations.Should().ContainSingle(l => l.StartsWith("The pseudocode of 1 of 1")).Subject.Contains("Names in it can differ", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Kept_pseudocode_of_an_analysis_that_timed_out_says_so()
    {
        const string stopped = "Ghidra had stopped that analysis at the time limit.";
        var program = Program(Recorded);
        using var slow = new FakeGhidra(succeeds: true, timesOut: true);
        using var complete = new FakeGhidra(succeeds: true);
        using var named = new FakeGhidra(succeeds: true, loadsDebugFile: true);
        var code = await AnalyzeAsync(program, slow, null);
        code = code with { Functions = [.. code.Functions.Select(f => f with { Pseudocode = "void FUN_1(void) {}" })] };
        var later = await AnalyzeAsync(program, complete, null);
        var withNames = await AnalyzeAsync(program, named, Write("app/Shop.pdb", "x"));

        var second = EarlierResults.Keep(code, EarlierResults.Keep(code, later));
        var third = EarlierResults.Keep(second, later);
        var fourth = EarlierResults.Keep(third, withNames);

        foreach (var info in new[] { second, third, fourth, EarlierResults.Keep(fourth, withNames) })
        {
            info.Limitations.Should().ContainSingle(l => l.StartsWith("The pseudocode of 1 of 1")).Which.Should().Contain(stopped);
            info.Evidence.Single(e => e.Provider == "ghidra").Limitations.Should().Contain(l => l.Contains(stopped));
            info.Limitations.Should().NotContain(TimedOut, "the functions are complete");
        }
        fourth.Limitations.Should().ContainSingle(l => l.Contains("Names in it can differ"));
        EarlierResults.Keep(later with { Functions = code.Functions }, later).Limitations.Should().NotContain(l => l.Contains(stopped));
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

    /// <summary>With a launcher that is only looked for, not started.</summary>
    private Task<ProvidedDebugFile?> ProvideAsync(string program) => DebugFiles.ProvideAsync(program, [Path.Combine(_dir, "app")], Native,
        new NativeAnalysisOptions { Engine = NativeEngine.Ghidra, GhidraPath = Write("analyzeHeadless", "x") });

    /// <summary>With a file that is not a copy in the project.</summary>
    [OverloadResolutionPriority(1)]
    private Task<NativeBinaryInfo> AnalyzeAsync(string program, FakeGhidra ghidra, string? debugFile, NativeEngine engine = NativeEngine.Ghidra, bool useCache = true, CancellationToken ct = default) =>
        AnalyzeAsync(program, ghidra, debugFile is null ? null : new ProvidedDebugFile(debugFile), engine, useCache, ct);

    private Task<NativeBinaryInfo> AnalyzeAsync(string program, FakeGhidra ghidra, ProvidedDebugFile? debugFile, NativeEngine engine = NativeEngine.Ghidra, bool useCache = true, CancellationToken ct = default) =>
        NativeBinaryAnalyzer.AnalyzeAsync(program, "native/binaries/shop.exe", null, new NativeAnalysisOptions
        {
            Engine = engine,
            GhidraPath = ghidra.Launcher,
            ZwordRunner = Zword(),
            DebugFile = debugFile,
            UseCache = useCache,
            WorkDirectory = Path.Combine(_dir, "analysis"),
        }, ct);

    private static FakeZword Zword() => new FakeZword { Tsv = FakeZword.Row(0x1000, "complete", "void Start(void) {\n}\n") }
        .On("--version", "zword 0.2.4")
        .On("functions", """{"status":"complete","functions":[],"next_offset":null}""")
        .On("sweep-export", FakeZword.SweepReply(1));

    private static string Json(NativeBinaryInfo info) => JsonSerializer.Serialize(info, NativeBinaryAnalyzer.JsonOptions);

    private string Empty() => Directory.CreateDirectory(Path.Combine(_dir, "empty")).FullName;

    /// <summary>A program in the folder app, with the path of its debug file as the linker writes it.</summary>
    private string Program(string? recorded, string name = "shop.exe", Machine machine = Machine.I386) => Write("app/" + name, NativePe(recorded, machine));

    private string WithEntries(params (DebugDirectoryEntryType Type, byte[] Data)[] entries) =>
        Write("app/shop.exe", NativePe(new TestAssembly.Build { DebugEntries = entries }));

    /// <summary>The entry that linkers wrote before Visual C++ 7: signature, offset, time stamp, age and the path in the code page of the computer.</summary>
    private static byte[] Nb10(string path) => [.. "NB10"u8, 0, 0, 0, 0, 1, 2, 3, 4, 1, 0, 0, 0, .. System.Text.Encoding.Latin1.GetBytes(path)];

    private static byte[] NativePe(string? recorded, Machine machine = Machine.I386) => NativePe(new TestAssembly.Build { Machine = machine, Pdb = recorded });

    /// <summary>A .NET program without the header that makes it one: the rest is an ordinary program with a code section.</summary>
    private static byte[] NativePe(TestAssembly.Build build)
    {
        var image = TestAssembly.CreateProgram("Shop", "Shop", "Program", build);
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
