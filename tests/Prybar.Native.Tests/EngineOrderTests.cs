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
        var info = await AnalyzeAsync(X86, Zword(), await SeedGhidraAsync("""{"functionCount":0,"functions":[]}"""));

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
        Engine(byGhidra, byZword).Should().Be("zword");

        static string? Engine(NativeBinaryInfo earlier, NativeBinaryInfo fresh) => NativeBinaryAnalyzer.FunctionEngine(EarlierResults.Keep(earlier, fresh));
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

    private static IEnumerable<string> Commands(FakeZword zword) => zword.Calls.Select(c => c[0]);

    private static bool WasStarted(FakeGhidra ghidra) => File.Exists(Path.Combine(ghidra.Root, "args.txt"));

    /// <summary>Puts an export for the 32-bit and the 64-bit program in the cache, so that no process is needed.</summary>
    private async Task<string> SeedGhidraAsync(string export = """{"functionCount":1,"functions":[{"name":"FUN_1","entry":"0x00001000"},{"name":"Outside","entry":"0x00002000","isExternal":true}]}""")
    {
        var launcher = Path.Combine(_dir, "analyzeHeadless");
        await File.WriteAllTextAsync(launcher, string.Empty);
        foreach (var machine in new[] { X86, X64 })
        {
            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Program(machine)));
            var key = NativeAnalysisCache.ComputeKey(sha, "ghidra-export", GhidraHeadlessRunner.ScriptVersion, new GhidraRunOptions().ParameterKey());
            await new NativeAnalysisCache(Path.Combine(_dir, "work", "cache")).PutAsync(key, export);
        }
        return launcher;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
