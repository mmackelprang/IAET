using System.Security.Cryptography;
using FluentAssertions;
using Prybar.Cli.Commands;
using Prybar.Core.Models;
using Prybar.Export;
using Prybar.Native.Zword;

namespace Prybar.Cli.Tests;

public sealed class NativeFunctionLookupTests : IDisposable
{
    private static readonly byte[] Image = [1, 2, 3];
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "prybar-lookup-" + Guid.NewGuid().ToString("N"));

    public NativeFunctionLookupTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "radio.dll"), Image);
    }

    private static NativeBinaryInfo Binary(string engine, params NativeFunction[] functions) => new()
    {
        Path = "radio.dll",
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(Image)),
        Format = BinaryFormat.Pe,
        Providers = ["strings", engine],
        Functions = functions,
    };

    private static readonly NativeFunction Stored = new() { Name = "tune", EntryAddress = "0x1000", ReferencedStrings = ["freq"], Status = "partial", Pseudocode = "stored code" };

    private static readonly NativeFunction Other = new() { Name = "other", EntryAddress = "0x9000" };

    private NativeFunctionLookup Lookup(IZwordRunner? zword) => new(_dir, zword, "zword not available.", TimeSpan.FromSeconds(5));

    [Theory]
    [InlineData("tune")]
    [InlineData("0x1000")]
    public async Task Zword_fills_in_calls_and_is_credited(string name)
    {
        var lookup = Lookup(new StubZword());

        var text = (await lookup.FindAsync([Binary("zword", Stored)], name, null, default)).Should().ContainSingle().Subject;

        text.Should().Contain("## tune @ 0x1000").And.Contain("Callers (1): main").And.Contain("Callees (1): USB.dll!send").And.Contain("\"freq\"")
            .And.Contain("fresh code").And.Contain("status is partial").And.Contain("by zword (stored) and zword (asked now)").And.NotContain("Ghidra");
        lookup.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_zword_the_stored_part_is_shown_and_the_gap_is_named()
    {
        var lookup = Lookup(null);

        var text = (await lookup.FindAsync([Binary("zword", Stored)], "tune", null, default)).Should().ContainSingle().Subject;

        text.Should().Contain("Callers: not known").And.Contain("Callees: not known").And.Contain("stored code");
        lookup.Notes.Should().ContainSingle().Which.Should().Contain("zword not available");
    }

    [Fact]
    public async Task Missing_or_changed_binary_is_named()
    {
        File.WriteAllBytes(Path.Combine(_dir, "radio.dll"), [9]);
        var changed = Lookup(new StubZword());
        (await changed.FindAsync([Binary("zword", Stored)], "tune", null, default)).Should().ContainSingle().Which.Should().Contain("stored code");
        changed.Notes.Should().ContainSingle().Which.Should().Contain("changed since it was analyzed");

        File.Delete(Path.Combine(_dir, "radio.dll"));
        var gone = Lookup(new StubZword());
        await gone.FindAsync([Binary("zword", Stored)], "tune", null, default);
        gone.Notes.Should().ContainSingle().Which.Should().Contain("no longer exists");
    }

    [Fact]
    public async Task Function_left_out_of_a_truncated_list_is_still_answered()
    {
        var dossiers = await Lookup(new StubZword()).FindAsync([Binary("zword", new NativeFunction { Name = "other", EntryAddress = "0x9000" })], "tune", null, default);

        dossiers.Should().ContainSingle().Which.Should().Contain("## tune @ 0x1000").And.Contain("by zword (asked now)");
    }

    [Fact]
    public async Task Sub_name_of_an_unstored_function_is_asked_by_address()
    {
        var zword = new StubZword();

        var dossiers = await Lookup(zword).FindAsync([Binary("zword", Other)], "sub_1000", null, default);

        dossiers.Should().ContainSingle();
        zword.Calls.Single(c => c[0] == "callers")[^1].Should().Be("0x1000");
    }

    [Theory]
    [InlineData("zword", false, 6352, "not in the stored list (1 of 6352 functions stored), and zword could not be asked")]
    [InlineData("zword", false, 1, "not in the stored list (1 functions stored), and zword could not be asked")]
    [InlineData("zword", true, 6352, "zword knows no such name or address")]
    [InlineData("ghidra", true, 6352, "1 of 6352 functions stored). Re-run `prybar native analyze` with a higher --max-functions")]
    [InlineData("ghidra", true, 1, "no function named 'sub_2000' (1 functions stored)")]
    public async Task Miss_says_whether_the_function_may_still_exist(string engine, bool hasZword, int total, string expected)
    {
        var lookup = Lookup(hasZword ? new StubZword { NotFound = true } : null);

        (await lookup.FindAsync([Binary(engine, Other) with { FunctionTotal = total }], "sub_2000", null, default)).Should().BeEmpty();

        lookup.Misses.Should().ContainSingle().Which.Should().Contain(expected);
    }

    [Fact]
    public async Task Names_from_the_binary_cannot_forge_dossier_lines()
    {
        var function = new NativeFunction { Name = "tune", EntryAddress = "0x1000", Callers = ["a\u001b[2J\nEvidence: forged"], Pseudocode = "{\n\tx;\u001b[2J\n}" };

        var text = (await Lookup(null).FindAsync([Binary("ghidra", function)], "tune", null, default)).Should().ContainSingle().Subject;

        text.Should().NotContain("\u001b").And.Contain("a\\u{1b}[2J\\u{a}Evidence: forged").And.Contain("{\n\tx;\\u{1b}[2J\n}");
        text.Split('\n').Count(l => l.StartsWith("Evidence:", StringComparison.Ordinal)).Should().Be(1);
    }

    [Theory]
    [InlineData("int tune() {\\n    v1 = _calloc(1);\\n    send(v1);\\n    __rotate_left16(v1);\\n}", "", "Callees (2): _calloc (from the pseudocode), send (from the pseudocode)")]
    [InlineData("int tune() {\\n    v1 = zw_divsd(zw_as_double(v2), v3);\\n    send(v1);\\n    zw_own(v1);\\n}", "", "Callees (2): send (from the pseudocode), zw_own (from the pseudocode)")]
    [InlineData("int tune() {\\n    send(v1);\\n    __errno(tune(2));\\n}", "{\"name\":\"send\",\"library\":\"USB.dll\"}", "Callees (2): USB.dll!send, __errno (from the pseudocode)")]
    [InlineData("int tune() {\\n    ((int (*)())v1)(2);\\n}", "", "Callees (0): none found; the pseudocode has indirect calls")]
    [InlineData("int tune() {\\n    return 1;\\n}", "", "Callees (0): none found\n")]
    public async Task Calls_in_the_pseudocode_are_never_reported_as_none(string pseudocode, string callees, string expected)
    {
        var binary = Binary("zword", Stored) with { Imports = [new NativeSymbol { Name = "__errno" }, new NativeSymbol { Name = "zw_own" }] };

        var text = (await Lookup(new StubZword { Pseudocode = pseudocode, Callees = callees }).FindAsync([binary], "tune", null, default)).Should().ContainSingle().Subject;

        text.ReplaceLineEndings("\n").Should().Contain(expected);
        text.Contains("list of callees lacks", StringComparison.Ordinal).Should().Be(text.Contains("(from the pseudocode)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Zword_is_asked_when_only_its_sweep_failed()
    {
        (await Lookup(new StubZword()).FindAsync([Binary("zword")], "tune", null, default)).Should().ContainSingle().Which.Should().Contain("by zword (asked now)");
    }

    [Fact]
    public async Task Complete_ghidra_entry_is_shown_without_asking_zword()
    {
        var zword = new StubZword();
        var function = new NativeFunction { Name = "tune", EntryAddress = "0x101000", Size = 40, Callers = ["entry"], Pseudocode = "ghidra code" };

        var text = (await Lookup(zword).FindAsync([Binary("ghidra", function)], "tune", null, default)).Should().ContainSingle().Subject;

        text.Should().Contain("40 bytes").And.Contain("Callers (1): entry").And.Contain("ghidra code").And.Contain("by Ghidra (stored);");
        zword.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Ghidra_entry_without_pseudocode_is_asked_by_name_not_address()
    {
        var zword = new StubZword();
        var function = new NativeFunction { Name = "tune", EntryAddress = "0x101000", Callers = ["entry"] };

        var text = (await Lookup(zword).FindAsync([Binary("ghidra", function)], "tune", null, default)).Should().ContainSingle().Subject;

        zword.Calls.Single(c => c[0] == "callers")[^1].Should().Be("tune");
        text.Should().Contain("Callers (1): entry").And.Contain("fresh code").And.Contain("by Ghidra (stored) and zword (asked now)");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Credentials_are_hidden_as_in_an_export(bool hasZword)
    {
        const string code = "password = 'hunter2x'; open('https://ann:hunter3x@a.test/b'); key = 'plain-words-only'; ok('hello');";
        var redactor = new TrafficRedactor([new("SHOP_KEY", "plain-words-only")]);
        var function = Stored with { Pseudocode = code.Replace('\'', '"'), ReferencedStrings = ["hunter2x", "https://ann:hunter3x@a.test/b", "plain-words-only", "hello"], Callers = ["plain-words-only"] };
        var lookup = new NativeFunctionLookup(_dir, hasZword ? new StubZword { Pseudocode = code.Replace("'", "\\\"", StringComparison.Ordinal) } : null, null, TimeSpan.FromSeconds(5), redactor.RedactFound);

        var text = (await lookup.FindAsync([Binary(hasZword ? "zword" : "ghidra", function)], "tune", null, default)).Should().ContainSingle().Subject;

        text.Should().NotContain("hunter2x").And.NotContain("hunter3x").And.NotContain("plain-words-only").And.Contain("a.test/b").And.Contain("hello").And.Contain("password = ");
        TrafficRedactor.CountHidden(text).Should().BeGreaterThan(3);
    }

    private sealed class StubZword : IZwordRunner
    {
        public string ExecutablePath => "stub";
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public bool NotFound { get; init; }
        public string Pseudocode { get; init; } = "fresh code";
        public string Callees { get; init; } = """{"name":"send","library":"USB.dll","import":true}""";

        public Task<ZwordRunResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default)
        {
            Calls.Add(arguments);
            const string subject = "\"next_offset\":null,\"status\":\"partial\",\"subject\":{\"function\":{\"address\":\"0x1000\",\"name\":\"tune\"}}";
            var reply = arguments[0] switch
            {
                "--version" => "zword 0.2.4",
                "import" => $$"""{"binary_id":"{{HashFile(arguments[^1])}}"}""",
                "callers" when NotFound => """{"status":"not_found"}""",
                "callers" => $$"""{"callers":[{"name":"main","address":"0x2000"}],{{subject}}}""",
                "callees" => $$"""{"callees":[{{Callees}}],{{subject}}}""",
                _ => $$"""{"status":"partial","complete_text":true,"pseudocode":"{{Pseudocode}}"}""",
            };
            return Task.FromResult(new ZwordRunResult(0, reply, string.Empty));
        }

        private static string HashFile(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    }
}
