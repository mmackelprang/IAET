using System.Text.Json;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Native.Ghidra;

namespace Prybar.Native.Tests.Zword;

/// <summary>Engine selection, mapping and fallback in <see cref="NativeBinaryAnalyzer"/> with a fake zword.</summary>
public sealed class ZwordAnalysisTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "prybar-zword-run-" + Guid.NewGuid().ToString("N"));
    private readonly string _pe;
    private readonly string _noGhidra;

    public ZwordAnalysisTests()
    {
        Directory.CreateDirectory(_dir);
        _pe = Path.Combine(_dir, "radio.dll");
        _noGhidra = Path.Combine(_dir, "no-ghidra");
        var image = new byte[512];
        "MZ"u8.CopyTo(image);
        image[0x3c] = 0x80;
        "PE\0\0"u8.CopyTo(image.AsSpan(0x80));
        image[0x84] = 0x64; // machine 0x8664
        image[0x85] = 0x86;
        image[0x98] = 0x0b; // PE32+
        image[0x99] = 0x02;
        File.WriteAllBytes(_pe, image);
    }

    private NativeAnalysisOptions Options(FakeZword? zword) => new() { ZwordRunner = zword, GhidraPath = _noGhidra, WorkDirectory = Path.Combine(_dir, "work") };

    private Task<NativeBinaryInfo> AnalyzeAsync(NativeAnalysisOptions options) => NativeBinaryAnalyzer.AnalyzeAsync(_pe, "native/binaries/radio.dll", null, options);

    [Fact]
    public async Task Zword_fills_tables_and_functions_with_evidence()
    {
        var info = await AnalyzeAsync(Options(FakeZword.ForPe()) with { Decompile = true });

        info.Format.Should().Be(BinaryFormat.Pe);
        info.Providers.Should().Equal("format-detector", "strings", "zword");
        info.Imports.Select(i => i.Name).Should().Equal("Sleep", "WS2_32.dll#115", "DecryptFileW");
        info.NeededLibraries.Should().Equal("KERNEL32.dll", "WS2_32.dll", "ADVAPI32.dll");
        info.Exports.Select(e => e.Name).Should().Equal("rtlsdr_open", "HeapAlloc", "#7");
        info.Exports[0].Type.Should().Be("function");
        info.Exports[1].ForwardsTo.Should().Be("NTDLL.RtlAllocateHeap");
        info.Exports[2].Type.Should().Be("unknown", "no function start is known at that address");

        info.Functions.Select(f => f.Name).Should().Equal("rtlsdr_open", "sub_180001100");
        info.Functions[0].ReferencedStrings.Should().Equal("hello %d\n");
        info.Functions[0].Pseudocode.Should().Contain("puts");

        info.Evidence.Where(e => e.Provider == "zword").Select(e => (e.Kind, e.Confidence)).Should().Equal(
            (EvidenceKind.Observation, ConfidenceLevel.High), (EvidenceKind.Derivation, ConfidenceLevel.High), (EvidenceKind.Derivation, ConfidenceLevel.Medium));
        info.Limitations.Should().Contain(l => l.StartsWith("1 of 2 functions were decompiled only partially"))
            .And.Contain(l => l.Contains("935 bytes unexplored"))
            .And.Contain(l => l.StartsWith("1 of 2 entries are split-off parts"));
        info.Unknowns.Should().BeEmpty();
    }

    [Fact]
    public async Task Second_run_reuses_the_exported_sweep_with_other_options()
    {
        var zword = FakeZword.ForPe();
        await AnalyzeAsync(Options(zword));
        var info = await AnalyzeAsync(Options(zword) with { Decompile = true });
        zword.Calls.Count(c => c[0] == "sweep-export").Should().Be(1);
        info.Functions[0].Pseudocode.Should().NotBeNull();

    }

    [Fact]
    public async Task No_cache_analyzes_in_an_empty_store_and_deletes_it()
    {
        var zword = FakeZword.ForPe();
        await AnalyzeAsync(Options(zword));
        zword.OnImport = store =>
        {
            var file = Path.Combine(Directory.CreateDirectory(store).FullName, "input.bin");
            File.WriteAllText(file, "x");
            File.SetAttributes(file, FileAttributes.ReadOnly);
        };

        var info = await AnalyzeAsync(Options(zword) with { UseCache = false });

        var stores = zword.Calls.Where(c => c[0] == "sweep-export").Select(c => c[c.ToList().IndexOf("--store") + 1]).ToList();
        stores.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        Directory.Exists(stores[1]).Should().BeFalse();
        info.Functions.Should().HaveCount(2);
        info.Limitations.Should().NotContain(l => l.Contains("could not be deleted"));
    }

    [Fact]
    public async Task A_run_without_an_engine_keeps_what_an_earlier_run_found_in_the_same_bytes()
    {
        var first = await AnalyzeAsync(Options(FakeZword.ForPe()));
        var bare = await AnalyzeAsync(Options(FakeZword.ForPe()) with { Engine = NativeEngine.None });
        var failed = await AnalyzeAsync(Options(FailingSweep()) with { UseCache = false });
        failed.Unknowns.Should().NotBeEmpty();

        // Twice, because results that were kept once must survive the next run too.
        var kept = EarlierResults.Keep(EarlierResults.Keep(first, bare), failed);

        kept.Functions.Should().BeEquivalentTo(first.Functions);
        kept.Imports.Should().BeEquivalentTo(first.Imports);
        kept.Exports.Should().BeEquivalentTo(first.Exports);
        kept.NeededLibraries.Should().Equal(first.NeededLibraries);
        kept.Unknowns.Should().BeEmpty();
        NativeBinaryAnalyzer.FunctionEngine(kept).Should().Be("zword");
        kept.Evidence.Where(e => e.Provider == "zword").Should().HaveCount(3).And.OnlyContain(e => e.Limitations.Any(l => l.Contains("earlier run", StringComparison.Ordinal)));
        kept.Limitations.Should().OnlyHaveUniqueItems().And.ContainSingle(l => l.StartsWith("Functions (2, by zword) and import and export tables are from an earlier run")
                && l.Contains("did not recover them again: zword run failed")).And.NotContain(l => l.StartsWith("zword run failed")).And.NotContain(l => l.Contains(NativeBinaryAnalyzer.TablesNotRead));

        EarlierResults.Keep(first with { Sha256 = "other" }, bare).Should().BeSameAs(bare, "the bytes changed");
        EarlierResults.Keep(bare, first).Should().BeSameAs(first);
    }

    [Fact]
    public async Task Kept_results_keep_every_limitation_that_applies_to_them()
    {
        var zword = new FakeZword { Tsv = FakeZword.Row(0x1000, "complete", "x") }.On("--version", "zword 0.3.0").On("sweep-export", FakeZword.SweepReply(1));
        var first = await AnalyzeAsync(Options(zword));
        first.Limitations.Should().Contain(l => l.StartsWith("zword function names incomplete")).And.OnlyHaveUniqueItems();
        var bare = await AnalyzeAsync(Options(null) with { Engine = NativeEngine.None });

        // A mark from before the rename must not stay next to the new one.
        first = first with { Evidence = [.. first.Evidence.Select(e => e with { Limitations = [.. e.Limitations, "From an earlier run of IAET on the same bytes"] })] };
        var kept = EarlierResults.Keep(EarlierResults.Keep(first, bare), bare);
        kept.Evidence.SelectMany(e => e.Limitations).Concat(kept.Limitations).Should().NotContain(l => l.Contains("IAET"));

        foreach (var start in new[] { "Callers and callees are not stored", "Pseudocode not exported", "zword 0.3.0 has not been tested", "zword function names incomplete" })
            kept.Limitations.Should().ContainSingle(l => l.StartsWith(start));
    }

    [Fact]
    public async Task Ghidra_without_functions_is_a_failure_and_replaces_nothing()
    {
        var first = await AnalyzeAsync(Options(FakeZword.ForPe()));
        var empty = await AnalyzeAsync(Options(null) with { Engine = NativeEngine.Ghidra, GhidraPath = await SeedGhidraAsync("""{"functionCount":0,"functions":[]}""") });

        empty.Providers.Should().NotContain("ghidra");
        empty.Unknowns.Should().Contain(u => u.Id == "ghidra-failed-radio.dll");
        empty.Limitations.Should().Contain(l => l.StartsWith("Ghidra run failed") && l.Contains("no functions"));

        var kept = EarlierResults.Keep(first, empty);
        kept.Functions.Should().BeEquivalentTo(first.Functions);
        NativeBinaryAnalyzer.FunctionEngine(kept).Should().Be("zword");

        // An entry that an earlier version stored.
        NativeBinaryAnalyzer.FunctionEngine(empty with { Providers = ["ghidra"] }).Should().BeNull();
    }

    [Fact]
    public async Task Ghidra_results_replace_functions_but_keep_the_tables_zword_read()
    {
        var first = await AnalyzeAsync(Options(FakeZword.ForPe()));
        var ghidra = await AnalyzeAsync(Options(null) with { Engine = NativeEngine.Ghidra, GhidraPath = await SeedGhidraAsync() });

        var kept = EarlierResults.Keep(first, ghidra);

        kept.Functions.Should().ContainSingle();
        kept.Imports.Should().HaveCount(3);
        NativeBinaryAnalyzer.FunctionEngine(kept).Should().Be("ghidra");
    }

    [Theory]
    [InlineData("MZ", "zword sweep-export exceeded 1 minutes and was terminated", "--zword-timeout", "")]
    [InlineData("MZ", "damaged", "file is complete", "--zword-timeout")]
    [InlineData("hello", "not a program", "not a PE, ELF or Mach-O file", "--zword-timeout")]
    public async Task Advice_after_a_failure_fits_the_reason(string start, string failure, string expected, string notExpected)
    {
        if (start != "MZ")
            await File.WriteAllTextAsync(_pe, start);
        var zword = new FakeZword().On("--version", "zword 0.2.4").On("sweep-export", string.Empty, failure: failure);

        var action = (await AnalyzeAsync(Options(zword))).Unknowns.Should().ContainSingle().Which.SuggestedAction!;

        action.Should().Contain(expected).And.NotContain("Re-run to resume");
        if (!string.IsNullOrEmpty(notExpected))
            action.Should().NotContain(notExpected);
    }

    [Fact]
    public async Task Sweep_cache_in_use_by_another_run_does_not_lose_the_result()
    {
        var zword = FakeZword.ForPe();
        await AnalyzeAsync(Options(zword));
        var cache = Path.Combine(_dir, "work", "cache");
        var tsv = Directory.GetFiles(cache, "*.tsv").Should().ContainSingle().Subject;
        File.Delete(Path.ChangeExtension(tsv, ".json"));

        NativeBinaryInfo info;
        await using (new FileStream(tsv, FileMode.Open, FileAccess.Read, FileShare.Read))
            info = await AnalyzeAsync(Options(zword));

        zword.Calls.Count(c => c[0] == "sweep-export").Should().Be(2);
        info.Functions.Should().HaveCount(2);
        info.Unknowns.Should().BeEmpty();
        Directory.GetDirectories(Path.Combine(_dir, "work"), "run-*").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ghidra_is_only_suggested_when_it_may_be_used(bool useGhidra)
    {
        var failed = await AnalyzeAsync(Options(FailingSweep()) with { UseGhidra = useGhidra });

        foreach (var action in new[] { failed.Unknowns.Single().SuggestedAction, EngineRun.MissingDecompilerAction(useGhidra) })
            action!.Contains("Ghidra", StringComparison.OrdinalIgnoreCase).Should().Be(useGhidra, action);
    }

    [Fact]
    public async Task Function_total_is_kept_when_the_list_is_truncated()
    {
        var info = await AnalyzeAsync(Options(FakeZword.ForPe()) with { MaxFunctions = 1 });

        info.Functions.Should().ContainSingle();
        info.FunctionTotal.Should().Be(2);
    }

    [Fact]
    public async Task Unfinished_sweep_is_a_limitation_and_is_not_reused()
    {
        var zword = FakeZword.ForPe();
        zword = new FakeZword { Tsv = zword.Tsv }.On("--version", "zword 0.2.4").On("sweep-export", FakeZword.SweepReply(2, pending: 5));

        var info = await AnalyzeAsync(Options(zword));
        await AnalyzeAsync(Options(zword));

        info.Limitations.Should().Contain(l => l.Contains("5 functions not analyzed")).And.Contain(l => l.StartsWith("Import table incomplete"));
        zword.Calls.Count(c => c[0] == "sweep-export").Should().Be(2);
    }

    [Fact]
    public async Task Untested_version_adds_a_limitation_and_has_its_own_store()
    {
        var zword = new FakeZword { Tsv = FakeZword.Row(0x1000, "complete", "x") }.On("--version", "zword 0.3.0").On("sweep-export", FakeZword.SweepReply(1));

        var info = await AnalyzeAsync(Options(zword));

        info.Limitations.Should().Contain(l => l.Contains("zword 0.3.0 has not been tested"));
        zword.Calls.Single(c => c[0] == "import").Should().Contain(Path.Combine(_dir, "work", "zword-store", "0.3.0"));
    }

    [Fact]
    public async Task Failed_zword_raises_an_unknown_and_keeps_the_tables_it_read()
    {
        var info = await AnalyzeAsync(Options(FailingSweep()));

        info.Functions.Should().BeEmpty();
        info.Imports.Should().NotBeEmpty();
        info.Limitations.Should().Contain(l => l.Contains("zword run failed") && l.Contains("discovery unsupported"));
        info.Unknowns.Should().ContainSingle().Which.Id.Should().Be("zword-failed-radio.dll");
        NativeBinaryAnalyzer.FunctionEngine(info).Should().BeNull();
    }

    [Fact]
    public async Task File_without_code_is_no_failure_and_starts_no_ghidra()
    {
        await File.WriteAllBytesAsync(_pe, CodeCheckTests.Pe(sectionFlags: 0x4000_0040));

        var info = await AnalyzeAsync(Options(FailingSweep(foundNothing: true)) with { GhidraPath = await SeedGhidraAsync() });

        info.Engine!.Outcome.Should().Be(EngineOutcome.NoCode);
        info.Functions.Should().BeEmpty();
        info.Imports.Should().NotBeEmpty("zword still reads the tables");
        info.Unknowns.Should().BeEmpty();
        info.Limitations.Should().Contain(NativeBinaryAnalyzer.NoCode).And.NotContain(l => l.Contains("failed"));
    }

    [Theory]
    [InlineData("sweep")]
    [InlineData("import")]
    [InlineData("version")]
    public async Task Engine_that_breaks_down_on_a_file_without_code_is_reported(string part)
    {
        await File.WriteAllBytesAsync(_pe, CodeCheckTests.Pe(sectionFlags: 0x4000_0040));
        var zword = part switch
        {
            "version" => new FakeZword().On("--version", string.Empty, exitCode: 3),
            "import" => new FakeZword().On("--version", "zword 0.2.4").On("import", string.Empty, exitCode: 3),
            _ => FailingSweep(),
        };

        var info = await AnalyzeAsync(Options(zword));

        info.Engine!.Outcome.Should().Be(EngineOutcome.Failed);
        info.Limitations.Should().Contain(NativeBinaryAnalyzer.NoCode).And.Contain(l => l.StartsWith("zword run failed"));
    }

    [Fact]
    public async Task Functions_kept_from_before_are_not_contradicted()
    {
        var first = await AnalyzeAsync(Options(FakeZword.ForPe()));
        await File.WriteAllBytesAsync(_pe, CodeCheckTests.Pe(sectionFlags: 0x4000_0040));
        var now = await AnalyzeAsync(Options(FailingSweep(foundNothing: true)));

        var kept = EarlierResults.Keep(first with { Sha256 = now.Sha256 }, now);

        kept.Functions.Should().HaveCount(2);
        kept.Limitations.Should().ContainSingle(l => l.Contains("did not recover them again.")).And.NotContain(l => l.Contains("marked as code"));
    }

    [Fact]
    public async Task Pseudocode_survives_a_run_that_did_not_ask_for_it()
    {
        var first = await AnalyzeAsync(Options(FakeZword.ForPe()) with { Decompile = true });
        var names = await AnalyzeAsync(Options(FakeZword.ForPe()));
        names.Functions.Should().OnlyContain(f => f.Pseudocode == null);

        // Twice, because it must survive the next run too.
        var kept = EarlierResults.Keep(EarlierResults.Keep(first, names), names);

        kept.Functions.Should().BeEquivalentTo(first.Functions);
        kept.Limitations.Should().ContainSingle(l => l.Contains("pseudocode of 2 of 2 functions is from an earlier run")).And.NotContain(l => l.Contains("not exported"));
        EarlierResults.Keep(first with { Sha256 = "other" }, names).Should().BeSameAs(names);
    }

    [Fact]
    public async Task Paths_of_this_computer_are_only_in_the_messages_for_the_console()
    {
        const string folder = "C:/Users/jane.doe/secret folder";
        var missing = await AnalyzeAsync(Options(null) with { Engine = NativeEngine.Zword, ZwordPath = folder + "/zword" });
        var ghidra = await AnalyzeAsync(Options(null) with { Engine = NativeEngine.Ghidra, GhidraPath = folder + "/ghidra" });
        var broken = await AnalyzeAsync(Options(new FakeZword().On("--version", "zword 0.2.4").On("import", string.Empty, exitCode: 2, stderr: $"cannot open {folder}/a.dll: denied")));

        foreach (var info in new[] { missing, ghidra, broken })
        {
            JsonSerializer.Serialize(info, NativeBinaryAnalyzer.JsonOptions).Should().NotContain("jane").And.NotContain("secret").And.Contain("local path");
            info.Engine!.FullMessages.Values.Should().Contain(m => m.Contains(folder));
            info.Engine.Gaps.Should().OnlyContain(g => info.Limitations.Contains(g.Limitation));
        }
    }

    [Fact]
    public async Task Engine_outcome_tells_an_empty_result_from_a_breakdown()
    {
        (await AnalyzeAsync(Options(FakeZword.ForPe()))).Engine!.Outcome.Should().Be(EngineOutcome.FunctionsFound);
        (await AnalyzeAsync(Options(FailingSweep()) with { UseCache = false })).Engine!.Outcome.Should().Be(EngineOutcome.Failed);
        (await AnalyzeAsync(Options(FailingSweep(foundNothing: true)) with { UseCache = false })).Engine!.Outcome.Should().Be(EngineOutcome.NothingFound);
        (await AnalyzeAsync(Options(null) with { Engine = NativeEngine.Ghidra, GhidraPath = await SeedGhidraAsync("""{"functionCount":0,"functions":[]}""") }))
            .Engine!.Outcome.Should().Be(EngineOutcome.NothingFound);
    }

    [Fact]
    public async Task Failed_zword_falls_back_to_ghidra_under_auto_but_not_when_named()
    {
        var options = Options(FailingSweep()) with { GhidraPath = await SeedGhidraAsync() };

        var auto = await AnalyzeAsync(options);
        auto.Functions.Should().ContainSingle().Which.Name.Should().Be("FUN_1");
        NativeBinaryAnalyzer.FunctionEngine(auto).Should().Be("ghidra");
        auto.Limitations.Should().Contain(l => l.StartsWith("zword run failed")).And.Contain(l => l.StartsWith("Fell back to Ghidra"));
        auto.Unknowns.Should().BeEmpty();

        var named = await AnalyzeAsync(options with { Engine = NativeEngine.Zword });
        named.Functions.Should().BeEmpty();
        named.Unknowns.Should().ContainSingle().Which.Id.Should().Be("zword-failed-radio.dll");

        (await AnalyzeAsync(options with { UseGhidra = false })).Functions.Should().BeEmpty("--no-ghidra also rules out the fallback");
    }

    [Fact]
    public async Task Ghidra_when_named_never_calls_zword()
    {
        var zword = FakeZword.ForPe();

        var info = await AnalyzeAsync(Options(zword) with { Engine = NativeEngine.Ghidra, GhidraPath = await SeedGhidraAsync() });

        zword.Calls.Should().BeEmpty();
        info.Providers.Should().Equal("format-detector", "strings", "ghidra");
        info.Functions.Should().ContainSingle();
        info.Limitations.Should().Contain(l => l.Contains("tables were not read"));
    }

    [Theory]
    [InlineData(NativeEngine.Zword, "zword")]
    [InlineData(NativeEngine.Auto, "zword")]
    [InlineData(NativeEngine.Ghidra, "ghidra")]
    public async Task Named_engine_that_is_missing_is_an_error_without_fallback(NativeEngine engine, string expected)
    {
        var options = new NativeAnalysisOptions
        {
            Engine = engine,
            ZwordPath = Path.Combine(_dir, "no-zword"),
            GhidraPath = engine == NativeEngine.Ghidra ? _noGhidra : await SeedGhidraAsync(),
            WorkDirectory = Path.Combine(_dir, "work"),
        };

        NativeEngineSelection.Select(options).Should().Match<NativeEngineSelection>(s => s.MissingEngine == expected && s.Error != null && s.GhidraLauncher == null);
        var info = await AnalyzeAsync(options);
        info.Functions.Should().BeEmpty();
        info.Unknowns.Should().ContainSingle().Which.Id.Should().Be($"{expected}-missing-radio.dll");
    }

    [Fact]
    public async Task Engine_none_runs_nothing_and_raises_nothing()
    {
        var zword = FakeZword.ForPe();

        var info = await AnalyzeAsync(Options(zword) with { Engine = NativeEngine.None });

        zword.Calls.Should().BeEmpty();
        info.Unknowns.Should().BeEmpty();
        info.Limitations.Should().Contain(l => l.Contains("not looked for (--engine none)"));
    }

    [Fact]
    public async Task Sweep_file_without_readable_rows_is_a_failure()
    {
        var zword = FakeZword.ForPe();
        zword.Tsv = "garbage\n";

        var info = await AnalyzeAsync(Options(zword));

        info.Limitations.Should().Contain(l => l.Contains("no readable function rows (1 malformed)"));
        info.Unknowns.Should().Contain(u => u.Id == "zword-failed-radio.dll");
    }

    private static FakeZword FailingSweep(bool foundNothing = false) => new FakeZword()
        .On("--version", "zword 0.2.4")
        .On("sweep-export", foundNothing
            ? """{"candidate_count":0,"exported":null,"message":"discovery unsupported and found no function candidates","status":"unsupported"}"""
            : """{"exported":null,"message":"discovery unsupported","status":"unsupported"}""", exitCode: 1)
        .On("pe-imports", """{"status":"complete","next_offset":null,"records":[{"library":{"text":"KERNEL32.dll"},"name":{"text":"Sleep"}}]}""")
        .On("pe-delay-imports", FakeZword.EmptyPage)
        .On("pe-exports", FakeZword.EmptyPage);

    /// <summary>Puts a Ghidra export in the cache, so the Ghidra path runs without Ghidra or Java.</summary>
    private async Task<string> SeedGhidraAsync(string export = """{"functionCount":1,"functions":[{"name":"FUN_1","entry":"0x1000","callers":["main"]}]}""")
    {
        var launcher = Path.Combine(_dir, "analyzeHeadless");
        await File.WriteAllTextAsync(launcher, string.Empty);
        var sha = await NativeAnalysisCache.HashFileAsync(_pe);
        var key = NativeAnalysisCache.ComputeKey(sha, "ghidra-export", GhidraHeadlessRunner.ScriptVersion, new GhidraRunOptions().ParameterKey());
        await new NativeAnalysisCache(Path.Combine(_dir, "work", "cache")).PutAsync(key, export);
        return launcher;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
