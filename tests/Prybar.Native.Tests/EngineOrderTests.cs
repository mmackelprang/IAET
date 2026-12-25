using System.Buffers.Binary;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Native.Ghidra;
using Prybar.Native.Tests.Ghidra;
using Prybar.Native.Tests.Zword;

namespace Prybar.Native.Tests;

/// <summary>Which engine <see cref="NativeBinaryAnalyzer"/> asks first, and what it keeps when one of them fails.</summary>
public sealed class EngineOrderTests : IDisposable
{
    private const ushort X86 = 0x14C, X64 = 0x8664;
    private const string NoFunctions = """{"functionCount":0,"functions":[]}""";
    private const string UsedZword = "Used zword for functions because Ghidra failed.";
    private const string GhidraIsBetter = "Ghidra gives better code for 32-bit programs";

    private readonly string _dir = Directory.CreateTempSubdirectory("prybar-engine-order-").FullName;

    [Fact]
    public async Task X86_program_gets_functions_from_Ghidra_and_tables_from_zword()
    {
        using var ghidra = new FakeGhidra(succeeds: true);
        var zword = Zword();

        var info = await AnalyzeAsync(X86, zword, ghidra.Launcher);

        info.Architecture.Should().Be("x86");
        info.Functions.Should().ContainSingle().Which.Name.Should().Be("FUN_1");
        info.Imports.Should().ContainSingle().Which.Name.Should().Be("Sleep");
        info.Exports.Select(e => (e.Name, e.Type)).Should().Equal([("Start", "function"), ("Settings", "unknown")], "only Start is the entry address of a function");
        info.Providers.Should().Equal("format-detector", "strings", "zword", "ghidra");
        NativeBinaryAnalyzer.FunctionEngine(info).Should().Be("ghidra");
        info.Evidence.Where(e => e.Provider is "zword" or "ghidra").Select(e => (e.Provider, e.Kind)).Should().Equal(
            ("zword", EvidenceKind.Observation), ("ghidra", EvidenceKind.Derivation));
        info.Unknowns.Should().BeEmpty();
        info.Limitations.Should().NotContain(l => l.Contains("zword") || l.Contains("failed"));
        Commands(zword).Should().NotContain("sweep-export");
    }

    [Fact]
    public async Task X64_program_still_uses_zword_first()
    {
        using var ghidra = new FakeGhidra(succeeds: true);

        var info = await AnalyzeAsync(X64, Zword(), ghidra.Launcher);

        WasStarted(ghidra).Should().BeFalse();
        NativeBinaryAnalyzer.FunctionEngine(info).Should().Be("zword");
        info.Limitations.Should().NotContain(l => l.Contains(GhidraIsBetter));
    }

    [Fact]
    public async Task Named_engine_wins_over_the_rule()
    {
        using var ghidra = new FakeGhidra(succeeds: true);

        var info = await AnalyzeAsync(X86, Zword(), ghidra.Launcher, o => o with { Engine = NativeEngine.Zword });

        WasStarted(ghidra).Should().BeFalse();
        NativeBinaryAnalyzer.FunctionEngine(info).Should().Be("zword");
        info.Limitations.Should().NotContain(l => l.Contains(GhidraIsBetter), "the user chose zword");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Zword_steps_in_when_Ghidra_fails(bool useCache)
    {
        using var ghidra = new FakeGhidra(succeeds: false);
        var zword = Zword();

        var info = await AnalyzeAsync(X86, zword, ghidra.Launcher, o => o with { UseCache = useCache });

        WasStarted(ghidra).Should().BeTrue();
        info.Functions.Should().ContainSingle().Which.Name.Should().Be("Start");
        NativeBinaryAnalyzer.FunctionEngine(info).Should().Be("zword");
        info.Providers.Should().Equal("format-detector", "strings", "zword");
        info.Limitations.Should().ContainSingle(l => l.Contains("Ghidra run failed")).And.ContainSingle(l => l == UsedZword).And.OnlyHaveUniqueItems();
        info.Unknowns.Should().BeEmpty("zword answered the question");
        info.Engine!.Outcome.Should().Be(EngineOutcome.FunctionsFound);

        info.Imports.Should().ContainSingle();
        info.Exports.Select(e => e.Type).Should().Equal("function", "unknown");
        info.Evidence.Should().ContainSingle(e => e.Provider == "zword" && e.Kind == EvidenceKind.Observation);
        Commands(zword).Should().OnlyHaveUniqueItems("nothing is read twice");
        Directory.GetDirectories(Path.Combine(_dir, "work"), "run-*").Should().BeEmpty();
    }

    [Fact]
    public async Task X86_program_without_Ghidra_uses_zword()
    {
        var info = await AnalyzeAsync(X86, Zword(), launcher: null);
        var ruledOut = await AnalyzeAsync(X86, Zword(), launcher: null, o => o with { UseGhidra = false });

        NativeBinaryAnalyzer.FunctionEngine(info).Should().Be("zword");
        info.Limitations.Should().ContainSingle(l => l.Contains(GhidraIsBetter));
        NativeBinaryAnalyzer.FunctionEngine(ruledOut).Should().Be("zword");
        ruledOut.Limitations.Should().NotContain(l => l.Contains("Ghidra"), "--no-ghidra rules it out");
    }

    [Fact]
    public async Task Zword_steps_in_when_Ghidra_finds_no_functions()
    {
        var info = await AnalyzeAsync(X86, Zword(), await SeedGhidraAsync(NoFunctions));

        NativeBinaryAnalyzer.FunctionEngine(info).Should().Be("zword");
        info.Limitations.Should().ContainSingle(l => l.Contains("the export has no functions")).And.Contain(UsedZword);
        info.Unknowns.Should().BeEmpty();
    }

    [Theory]
    [InlineData("version")]
    [InlineData("import")]
    [InlineData("tables")]
    public async Task Problems_of_zword_do_not_hide_the_functions_of_Ghidra(string part)
    {
        var zword = part switch
        {
            "version" => new FakeZword().On("--version", string.Empty, exitCode: 3),
            "import" => new FakeZword().On("--version", "zword 0.2.4").On("import", string.Empty, exitCode: 3),
            _ => new FakeZword().On("--version", "zword 0.2.4"),
        };

        var info = await AnalyzeAsync(X86, zword, await SeedGhidraAsync());

        info.Functions.Should().Contain(f => f.Name == "FUN_1");
        info.Providers.Should().Equal("format-detector", "strings", "ghidra");
        info.Engine!.Outcome.Should().Be(EngineOutcome.FunctionsFound);
        info.Limitations.Should().Contain(l => l.Contains(NativeBinaryAnalyzer.TablesNotRead))
            .And.Contain(l => l.Contains("exited with code"), "the reason is shown").And.NotContain(l => l.StartsWith("zword run failed"));
        info.Unknowns.Should().BeEmpty();
    }

    [Theory]
    [InlineData(NativeEngine.Ghidra, "Pe import and export tables were not read (--engine ghidra does not use zword; run once without --engine to read them), so empty lists do not mean there are none.")]
    [InlineData(NativeEngine.None, "Pe import and export tables were not read (this needs zword), so empty lists do not mean there are none.")]
    public async Task Missing_tables_name_the_reason(NativeEngine engine, string expected) =>
        (await AnalyzeAsync(X64, Zword(), await SeedGhidraAsync(), o => o with { Engine = engine })).Limitations.Should().Contain(expected);

    [Fact]
    public async Task X64_program_has_tables_and_functions_of_Ghidra_when_zword_ran_first()
    {
        var launcher = await SeedGhidraAsync();
        var first = await AnalyzeAsync(X64, Zword(), launcher);

        var info = EarlierResults.Keep(first, await AnalyzeAsync(X64, Zword(), launcher, o => o with { Engine = NativeEngine.Ghidra }));

        NativeBinaryAnalyzer.FunctionEngine(info).Should().Be("ghidra");
        info.Imports.Should().NotBeEmpty();
        info.Exports.Should().NotBeEmpty();
        info.Limitations.Should().NotContain(l => l.Contains("tables were not read"));
    }

    [Fact]
    public async Task Tables_are_kept_when_both_engines_fail()
    {
        using var ghidra = new FakeGhidra(succeeds: false);

        var info = await AnalyzeAsync(X86, Zword(sweeps: false), ghidra.Launcher);

        info.Functions.Should().BeEmpty();
        info.Imports.Should().ContainSingle();
        info.Exports.Should().HaveCount(2).And.OnlyContain(e => e.Type == "unknown");
        info.Limitations.Should().ContainSingle(l => l.StartsWith("Ghidra run failed")).And.ContainSingle(l => l.StartsWith("zword run failed")).And.NotContain(UsedZword);
        info.Unknowns.Should().ContainSingle().Which.Id.Should().Be("ghidra-failed-example.exe");
        info.Engine!.Gaps.Should().HaveCount(2);
        NativeBinaryAnalyzer.FunctionEngine(info).Should().BeNull();
    }

    [Theory]
    [InlineData(BinaryFormat.Pe, "x86", 32, NativeEngine.Auto, true)]
    [InlineData(BinaryFormat.Pe, "x86", 32, NativeEngine.Zword, false)]
    [InlineData(BinaryFormat.Pe, "x86", 32, NativeEngine.Ghidra, false)]
    [InlineData(BinaryFormat.Pe, "x86", 32, NativeEngine.None, false)]
    [InlineData(BinaryFormat.Pe, "x86_64", 64, NativeEngine.Auto, false)]
    [InlineData(BinaryFormat.Pe, "arm", 32, NativeEngine.Auto, false)]
    [InlineData(BinaryFormat.Elf, "x86", 32, NativeEngine.Auto, false)]
    [InlineData(BinaryFormat.MachO, "x86", 32, NativeEngine.Auto, false)]
    public void Ghidra_is_preferred_only_for_32_bit_x86_Windows_programs(BinaryFormat format, string architecture, int bits, NativeEngine engine, bool expected) =>
        EngineRun.PrefersGhidra(new BinaryDetection(format, architecture, bits, LittleEndian: true), engine).Should().Be(expected);

    [Fact]
    public async Task X86_file_without_code_starts_no_Ghidra()
    {
        using var ghidra = new FakeGhidra(succeeds: true);
        var image = CodeCheckTests.Pe(sectionFlags: 0x4000_0040);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x84), X86);

        var info = await AnalyzeAsync(image, Zword(sweeps: false), ghidra.Launcher);

        WasStarted(ghidra).Should().BeFalse();
        info.Limitations.Should().Contain(NativeBinaryAnalyzer.NoCode);
        info.Imports.Should().ContainSingle();
    }

    [Fact]
    public async Task Exports_are_functions_when_Ghidra_steps_in_for_zword()
    {
        var info = await AnalyzeAsync(X64, Zword(sweeps: false), await SeedGhidraAsync());

        NativeBinaryAnalyzer.FunctionEngine(info).Should().Be("ghidra");
        info.Exports.Select(e => e.Type).Should().Equal("function", "unknown");
    }

    [Fact]
    public async Task Functions_of_an_earlier_run_keep_the_name_of_their_engine()
    {
        using var ghidra = new FakeGhidra(succeeds: false);
        var byGhidra = await AnalyzeAsync(X86, Zword(), await SeedGhidraAsync());
        var byZword = await AnalyzeAsync(X86, Zword(), ghidra.Launcher, o => o with { UseCache = false });
        var byNone = await AnalyzeAsync(X86, Zword(sweeps: false), ghidra.Launcher, o => o with { UseCache = false });

        Engine(byGhidra, byNone).Should().Be("ghidra");
        Engine(byZword, byNone).Should().Be("zword");
        Engine(byZword, byGhidra).Should().Be("ghidra");
        Engine(byGhidra, byZword).Should().Be("ghidra", "a failure of Ghidra must not cost its better functions");

        static string? Engine(NativeBinaryInfo earlier, NativeBinaryInfo fresh) => NativeBinaryAnalyzer.FunctionEngine(EarlierResults.Keep(earlier, fresh));
    }

    [Theory]
    [InlineData(false, "produced no export file")]
    [InlineData(true, "the export has no functions")]
    public async Task Functions_of_Ghidra_stay_when_it_fails_later(bool foundNothing, string reason)
    {
        using var broken = new FakeGhidra(succeeds: false);
        const string withCode = """{"functionCount":1,"functions":[{"name":"FUN_2","entry":"0x00002000","callers":["main"],"callees":["Sleep"],"pseudocode":"void FUN_2(void) {}"}]}""";
        var first = await AnalyzeAsync(X86, Zword(), await SeedGhidraAsync(withCode, decompile: true), o => o with { Decompile = true });
        first.Functions.Should().ContainSingle().Which.Pseudocode.Should().NotBeNull();
        var failed = foundNothing
            ? await AnalyzeAsync(X86, Zword(), await SeedGhidraAsync(NoFunctions))
            : await AnalyzeAsync(X86, Zword(), broken.Launcher);
        failed.Functions.Should().ContainSingle().Which.Name.Should().Be("Start");
        // Only the tables that were read now have this import.
        failed = failed with { Imports = [.. failed.Imports, new NativeSymbol { Name = "Beep" }] };

        // Results are compared with the stored ones twice in a run, and they must survive the next failure too.
        var kept = EarlierResults.Keep(first, EarlierResults.Keep(first, failed));
        foreach (var info in new[] { kept, EarlierResults.Keep(kept, failed) })
        {
            info.Functions.Should().BeEquivalentTo(first.Functions);
            info.FunctionTotal.Should().Be(1);
            NativeBinaryAnalyzer.FunctionEngine(info).Should().Be("ghidra");
            info.Providers.Should().Equal("format-detector", "strings", "zword", "ghidra");
            info.Evidence.Where(e => e.Kind == EvidenceKind.Derivation && e.Provider is "zword" or "ghidra").Should().ContainSingle(e => e.Provider == "ghidra");
            info.Imports.Select(i => i.Name).Should().Equal("Sleep", "Beep");
            info.Exports.Select(e => (e.Name, e.Type)).Should().Equal([("Start", "unknown"), ("Settings", "function")], "types follow the functions that are listed");
            info.Limitations.Should().ContainSingle(l => l.StartsWith("Functions (1, by ghidra) are from an earlier run") && l.Contains("Ghidra run failed") && l.Contains(reason))
                .And.NotContain(l => l.Contains("zword") || l.Contains("--decompile")).And.OnlyHaveUniqueItems();
            info.Unknowns.Should().BeEmpty();
        }

        EarlierResults.Keep(first with { Sha256 = "other" }, failed).Should().BeSameAs(failed, "the bytes changed");
        var again = await AnalyzeAsync(X86, Zword(), await SeedGhidraAsync());
        EarlierResults.Keep(kept, again).Functions.Select(f => f.Name).Should().Equal(["FUN_1", "Outside"], "Ghidra works again");
    }

    [Fact]
    public async Task Functions_of_Ghidra_stay_when_it_is_not_found_later()
    {
        var first = await AnalyzeAsync(X86, Zword(), await SeedGhidraAsync());
        var notFound = await AnalyzeAsync(X86, Zword(), launcher: null);

        var kept = EarlierResults.Keep(first, EarlierResults.Keep(first, notFound));
        foreach (var info in new[] { kept, EarlierResults.Keep(kept, notFound) })
        {
            info.Functions.Should().BeEquivalentTo(first.Functions);
            NativeBinaryAnalyzer.FunctionEngine(info).Should().Be("ghidra");
            info.Imports.Should().ContainSingle();
            info.Limitations.Should().ContainSingle(l => l.StartsWith("Functions (2, by ghidra) are from an earlier run") && l.Contains("Ghidra was not found"))
                .And.NotContain(l => l.Contains(GhidraIsBetter) || l.Contains("zword"));
        }
        EarlierResults.Keep(first with { Sha256 = "other" }, notFound).Should().BeSameAs(notFound, "the bytes changed");
    }

    [Theory]
    [InlineData(NativeEngine.Zword, true)]
    [InlineData(NativeEngine.Auto, false)]
    public async Task Functions_of_Ghidra_are_replaced_when_the_user_chose_zword(NativeEngine engine, bool useGhidra)
    {
        var first = await AnalyzeAsync(X86, Zword(), await SeedGhidraAsync());
        var chosen = await AnalyzeAsync(X86, Zword(), launcher: null, o => o with { Engine = engine, UseGhidra = useGhidra });

        NativeBinaryAnalyzer.FunctionEngine(EarlierResults.Keep(first, chosen)).Should().Be("zword");
    }

    [Theory]
    [InlineData(true, UsedZword)]
    [InlineData(false, GhidraIsBetter)]
    public async Task Code_from_zword_is_used_when_it_was_asked_for_and_Ghidra_left_none(bool ghidraFails, string reason)
    {
        using var broken = new FakeGhidra(succeeds: false);
        var first = await AnalyzeAsync(X86, Zword(), await SeedGhidraAsync());
        var withCode = await AnalyzeAsync(X86, Zword(), ghidraFails ? broken.Launcher : null, o => o with { Decompile = true });

        var info = EarlierResults.Keep(first, EarlierResults.Keep(first, withCode));

        NativeBinaryAnalyzer.FunctionEngine(info).Should().Be("zword");
        info.Functions.Should().ContainSingle().Which.Pseudocode.Should().Contain("Start");
        info.Limitations.Should().ContainSingle(l => l.Contains(reason)).And.NotContain(l => l.Contains("earlier run"));
    }

    [Fact]
    public async Task Nothing_of_a_sweep_without_code_stays_next_to_the_functions_of_Ghidra()
    {
        using var broken = new FakeGhidra(succeeds: false);
        var zword = Zword();
        zword.Tsv = FakeZword.Row(0x1000, "failed", string.Empty);
        var first = await AnalyzeAsync(X86, Zword(), await SeedGhidraAsync());
        var failed = await AnalyzeAsync(X86, zword, broken.Launcher, o => o with { UseCache = false });
        failed.Limitations.Should().Contain(l => l.Contains("could not be decompiled"));

        EarlierResults.Keep(first, failed).Limitations.Should().NotContain(l => l.Contains("could not be decompiled") || l.Contains("zword"));
    }

    [Fact]
    public async Task Pseudocode_that_is_lost_with_a_change_of_engine_is_mentioned()
    {
        const string lost = "The pseudocode of an earlier run by zword was removed";
        var byZword = await AnalyzeAsync(X86, Zword(), launcher: null, o => o with { Decompile = true });
        var byGhidra = await AnalyzeAsync(X86, Zword(), await SeedGhidraAsync());

        var changed = EarlierResults.Keep(byZword, EarlierResults.Keep(byZword, byGhidra));

        NativeBinaryAnalyzer.FunctionEngine(changed).Should().Be("ghidra");
        changed.Limitations.Should().ContainSingle(l => l.StartsWith(lost) && l.Contains("--decompile"));
        var withoutCode = byZword with { Functions = byZword.Functions.Select(f => f with { Pseudocode = null }).ToList() };
        EarlierResults.Keep(withoutCode, byGhidra).Limitations.Should().NotContain(l => l.StartsWith(lost), "there was none");
        EarlierResults.Keep(changed, byGhidra).Limitations.Should().NotContain(l => l.StartsWith(lost), "that was one run ago");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Functions_of_Ghidra_stay_when_the_new_run_read_no_tables(bool ghidraFails)
    {
        using var broken = new FakeGhidra(succeeds: false);
        var first = await AnalyzeAsync(X86, Zword(), await SeedGhidraAsync());
        var later = await AnalyzeAsync(X86, ZwordWithoutTables(), ghidraFails ? broken.Launcher : null, o => o with { UseCache = false });
        NativeBinaryAnalyzer.FunctionEngine(later).Should().Be("zword");
        later.Imports.Should().BeEmpty();

        var info = EarlierResults.Keep(first, EarlierResults.Keep(first, later));

        NativeBinaryAnalyzer.FunctionEngine(info).Should().Be("ghidra");
        info.Functions.Should().BeEquivalentTo(first.Functions);
        info.Imports.Should().BeEquivalentTo(first.Imports).And.NotBeEmpty();
        info.Exports.Should().BeEquivalentTo(first.Exports).And.NotBeEmpty();
        info.Evidence.Where(e => e.Provider is "zword" or "ghidra").Select(e => (e.Provider, e.Kind)).Should().BeEquivalentTo(
            [("zword", EvidenceKind.Observation), ("ghidra", EvidenceKind.Derivation)]);
        info.Limitations.Should().ContainSingle(l => l.StartsWith("Functions (2, by ghidra) and import and export tables are from an earlier run"))
            .And.NotContain(l => l.Contains(NativeBinaryAnalyzer.TablesNotRead));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Kept_tables_get_their_types_from_the_functions_of_the_new_run(bool byGhidra)
    {
        const string past = """{"functionCount":2,"truncated":true,"starts":["0x00003000","0x00002000"],"functions":[{"name":"FUN_3","entry":"0x00003000"}]}""";
        var zword = ZwordWithoutTables();
        zword.Tsv = FakeZword.Row(0x2000, "complete", "void Settings(void) {\n}\n");
        var first = await AnalyzeAsync(X86, Zword(), launcher: null);
        first.Exports.Select(e => e.Type).Should().Equal("function", "unknown");
        var later = await AnalyzeAsync(X86, zword, byGhidra ? await SeedGhidraAsync(past) : null, byGhidra ? null : o => o with { UseCache = false });

        var info = EarlierResults.Keep(first, EarlierResults.Keep(first, later));

        NativeBinaryAnalyzer.FunctionEngine(info).Should().Be(byGhidra ? "ghidra" : "zword");
        info.Exports.Select(e => (e.Name, e.Type)).Should().Equal(("Start", "unknown"), ("Settings", "function"));
    }

    [Fact]
    public async Task Export_past_the_limit_is_still_a_function()
    {
        const string cut = """{"functionCount":2,"truncated":true,"starts":["0x00001000","0x00002000"],"functions":[{"name":"FUN_1","entry":"0x00001000"}]}""";
        var first = await AnalyzeAsync(X86, Zword(), await SeedGhidraAsync(cut));
        var notFound = await AnalyzeAsync(X86, Zword(), launcher: null);

        first.Functions.Should().ContainSingle();
        first.Limitations.Should().ContainSingle(l => l.Contains("truncated") && l.Contains("Library code and stubs are left out first"));
        first.Exports.Should().HaveCount(2).And.OnlyContain(e => e.Type == "function");
        EarlierResults.Keep(first, notFound).Exports.Should().HaveCount(2).And.OnlyContain(e => e.Type == "function", "the kept functions are the same");
    }

    [Fact]
    public async Task Only_names_that_zword_made_up_are_marked()
    {
        var zword = Zword();
        zword.Tsv = FakeZword.Row(0x1000, "complete", "void Start(void) {\n}\n") + FakeZword.Row(0x3000, "complete", "void sub_3000(void) {\n}\n");

        var info = await AnalyzeAsync(X64, zword, launcher: null);

        info.Functions.Select(f => (f.Name, f.IsGeneratedName)).Should().Equal(("Start", false), ("sub_3000", true));
        info.Functions.Should().OnlyContain(f => f.Origin == CodeOrigin.Unknown && f.FullName == null && f.Signature == null);
    }

    [Fact]
    public async Task DotNet_file_is_not_a_32_bit_program_for_Ghidra()
    {
        using var ghidra = new FakeGhidra(succeeds: true);
        var image = AppInventoryTests.Pe(cli: true, pe32: true);
        image[0x80 + 40] = 1; // entry point, so that the file counts as code

        var info = await AnalyzeAsync(image, Zword(), ghidra.Launcher);
        var withoutGhidra = await AnalyzeAsync(image, Zword(), launcher: null);

        info.Architecture.Should().Be("x86");
        WasStarted(ghidra).Should().BeFalse();
        NativeBinaryAnalyzer.FunctionEngine(info).Should().Be("zword");
        withoutGhidra.Limitations.Should().NotContain(l => l.Contains(GhidraIsBetter));
    }

    private Task<NativeBinaryInfo> AnalyzeAsync(ushort machine, FakeZword zword, string? launcher, Func<NativeAnalysisOptions, NativeAnalysisOptions>? change = null) =>
        AnalyzeAsync(Program(machine), zword, launcher, change);

    private async Task<NativeBinaryInfo> AnalyzeAsync(byte[] image, FakeZword zword, string? launcher, Func<NativeAnalysisOptions, NativeAnalysisOptions>? change = null)
    {
        var path = Path.Combine(_dir, "example.exe");
        await File.WriteAllBytesAsync(path, image);
        var options = new NativeAnalysisOptions { ZwordRunner = zword, GhidraPath = launcher ?? Path.Combine(_dir, "no-ghidra"), WorkDirectory = Path.Combine(_dir, "work") };
        return await NativeBinaryAnalyzer.AnalyzeAsync(path, "native/binaries/example.exe", null, change?.Invoke(options) ?? options);
    }

    private static byte[] Program(ushort machine)
    {
        var image = CodeCheckTests.Pe(sectionFlags: 0x6000_0020, entryPoint: 0x1000);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x84), machine);
        return image;
    }

    /// <summary>One import and two exports; the first is at the address of the only function, which <see cref="FakeGhidra"/> also reports.</summary>
    private static FakeZword Zword(bool sweeps = true)
    {
        var zword = new FakeZword { Tsv = sweeps ? FakeZword.Row(0x1000, "complete", "void Start(void) {\n}\n") : null }
            .On("--version", "zword 0.2.4")
            .On("functions", """{"status":"complete","functions":[],"next_offset":null}""")
            .On("pe-imports", """{"status":"complete","next_offset":null,"records":[{"library":{"text":"KERNEL32.dll"},"name":{"text":"Sleep"}}]}""")
            .On("pe-delay-imports", FakeZword.EmptyPage)
            .On("pe-exports", """{"status":"complete","next_offset":null,"records":[{"ordinal":1,"name":{"text":"Start"},"target_address":4096},{"ordinal":2,"name":{"text":"Settings"},"target_address":8192}]}""");
        return sweeps
            ? zword.On("sweep-export", FakeZword.SweepReply(1))
            : zword.On("sweep-export", """{"exported":null,"message":"discovery unsupported","status":"unsupported"}""", exitCode: 1);
    }

    private static FakeZword ZwordWithoutTables() => new FakeZword { Tsv = FakeZword.Row(0x1000, "complete", "void Start(void) {\n}\n") }
        .On("--version", "zword 0.2.4")
        .On("functions", """{"status":"complete","functions":[],"next_offset":null}""")
        .On("sweep-export", FakeZword.SweepReply(1));

    private static IEnumerable<string> Commands(FakeZword zword) => zword.Calls.Select(c => c[0]);

    private static bool WasStarted(FakeGhidra ghidra) => File.Exists(Path.Combine(ghidra.Root, "args.txt"));

    /// <summary>Puts an export for the 32-bit and the 64-bit program in the cache, so that no process is needed.</summary>
    private async Task<string> SeedGhidraAsync(string export = """{"functionCount":1,"functions":[{"name":"FUN_1","entry":"0x00001000"},{"name":"Outside","entry":"0x00002000","isExternal":true}]}""", bool decompile = false)
    {
        var launcher = Path.Combine(_dir, "analyzeHeadless");
        await File.WriteAllTextAsync(launcher, string.Empty);
        foreach (var machine in new[] { X86, X64 })
        {
            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Program(machine)));
            var key = NativeAnalysisCache.ComputeKey(sha, "ghidra-export", GhidraHeadlessRunner.ScriptVersion, new GhidraRunOptions { Decompile = decompile }.ParameterKey());
            await new NativeAnalysisCache(Path.Combine(_dir, "work", "cache")).PutAsync(key, export);
        }
        return launcher;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
