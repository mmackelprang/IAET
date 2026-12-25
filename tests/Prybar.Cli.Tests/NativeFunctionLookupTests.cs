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
    public async Task Miss_counts_the_names_that_the_engine_made_up()
    {
        var lookup = Lookup(null);

        await lookup.FindAsync([Binary("ghidra", Other, new NativeFunction { Name = "FUN_1000", EntryAddress = "0x1000", IsGeneratedName = true })], "main", null, default);

        lookup.Misses.Should().ContainSingle().Which.Should().Contain("no function named 'main' (2 functions stored). 1 of 2 stored functions has a name made up by the engine, so it can still be there");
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

    private static NativeFunction Named(string fullName, string address, CodeOrigin origin = CodeOrigin.Own) => new()
    {
        Name = fullName[(fullName.LastIndexOf(':') + 1)..],
        FullName = fullName,
        Signature = $"int {fullName}(int id)",
        SourceFile = "orders.cpp",
        Origin = origin,
        EntryAddress = address,
        Pseudocode = "code at " + address,
    };

    private Task<IReadOnlyList<string>> FindAsync(string name, params NativeFunction[] functions) => Lookup(null).FindAsync([Binary("ghidra", functions)], name, null, default);

    [Fact]
    public async Task Function_prints_full_name_signature_and_source_file()
    {
        var generated = new NativeFunction { Name = "FUN_00402000", EntryAddress = "0x402000", IsGeneratedName = true };
        var known = Named("std::sort", "0x403000", CodeOrigin.Library);

        var own = (await FindAsync("apply", Named("Shop::Orders::apply", "0x401000"), generated, known)).Should().ContainSingle().Subject;
        var made = (await FindAsync("FUN_00402000", generated, known)).Should().ContainSingle().Subject;
        var library = (await FindAsync("sort", generated, known)).Should().ContainSingle().Subject;

        own.Should().Contain("## apply @ 0x401000").And.Contain("Full name: Shop::Orders::apply").And.Contain("Signature: int Shop::Orders::apply(int id)")
            .And.Contain("Source file: orders.cpp").And.Contain("Origin: own code").And.NotContain("made up");
        made.Should().Contain("name made up by the engine").And.Contain("Origin: unknown").And.NotContain("Full name").And.NotContain("Signature").And.NotContain("Source file");
        library.Should().Contain("Origin: library code");
    }

    [Fact]
    public async Task Origin_that_was_never_determined_is_not_mentioned() =>
        (await FindAsync("tune", Stored)).Should().ContainSingle().Which.Should().NotContain("Origin").And.NotContain("made up").And.NotContain("Source file");

    [Fact]
    public async Task Function_is_found_by_its_full_name_and_by_its_short_name()
    {
        NativeFunction[] functions = [Named("Shop::Orders::apply", "0x401000"), Named("Shop::Prices::apply", "0x402000"), Named("Shop::Prices::apply", "0x403000"), Stored];

        (await FindAsync("shop::orders::apply", functions)).Should().ContainSingle().Which.Should().Contain("code at 0x401000");
        (await FindAsync("tune", functions)).Should().ContainSingle().Which.Should().Contain("stored code");

        var several = (await FindAsync("apply", functions)).Should().ContainSingle().Subject;
        several.Should().Contain("3 functions in radio.dll").And.Contain("0x401000  Shop::Orders::apply  int Shop::Orders::apply(int id)  (orders.cpp)").And.Contain("0x402000").And.Contain("0x403000")
            .And.Contain("--name 0x401000 --binary radio.dll").And.NotContain("code at");
        (await FindAsync("Shop::Prices::apply", functions)).Should().ContainSingle().Which.Should().Contain("2 functions").And.NotContain("0x401000");
        (await FindAsync("0x00403000", functions)).Should().ContainSingle("the zeros in front do not count").Which.Should().Contain("code at 0x403000");
        (await FindAsync("0x403000", functions)).Should().ContainSingle().Which.Should().Contain("code at 0x403000");
    }

    [Fact]
    public async Task Long_list_of_matches_is_cut_and_counted()
    {
        var functions = Enumerable.Range(0, 60).Select(i => Named("Shop::apply", $"0x{i + 0x1000:x}")).ToArray();

        var text = (await FindAsync("apply", functions)).Should().ContainSingle().Subject;

        text.Should().Contain("60 functions").And.Contain("0x1000  ").And.Contain("and 10 more").And.NotContain("0x103b");
    }

    [Fact]
    public async Task Stub_with_the_same_name_does_not_hide_the_function()
    {
        var main = Named("main", "0x401000") with { FullName = null };
        var stub = Stub(main, "0x401005", "start");

        (await FindAsync("main", main, stub)).Should().ContainSingle().Which.Should().Contain("code at 0x401000").And.Contain("Stubs of this name, which only jump to another function: 0x401005")
            .And.Contain("Callers of these stubs (1): start");
        (await FindAsync("0x401000", main, stub)).Should().ContainSingle().Which.Should().Contain("Callers of these stubs (1): start", "an address leads to the same function");
        (await FindAsync("0x401005", main, stub)).Should().ContainSingle().Which.Should().Contain("## main @ 0x401005").And.Contain("thunk").And.Contain("only jumps to another function").And.NotContain("--decompile");
        (await FindAsync("main", stub)).Should().ContainSingle().Which.Should().Contain("## main @ 0x401005");
    }

    private static NativeFunction Stub(NativeFunction of, string address, string caller) => of with { EntryAddress = address, IsThunk = true, Pseudocode = null, Callers = [caller], Origin = CodeOrigin.Unknown };

    [Fact]
    public async Task Overloads_do_not_share_the_callers_of_their_stubs()
    {
        var number = Named("Shop::add", "0x401000") with { Signature = "int add(int id)" };
        var text = Named("Shop::add", "0x402000") with { Signature = "int add(char * name)" };
        NativeFunction[] functions = [number, text, Stub(number, "0x400001", "count"), Stub(text, "0x400002", "read")];

        (await FindAsync("0x401000", functions)).Single().Should().Contain("another function: 0x400001").And.Contain("Callers of these stubs (1): count").And.NotContain("read").And.NotContain("0x400002");
        (await FindAsync("0x402000", functions)).Single().Should().Contain("another function: 0x400002").And.Contain("Callers of these stubs (1): read").And.NotContain("count").And.NotContain("0x400001");
        (await FindAsync("add", functions)).Single().Should().Contain("2 functions in radio.dll").And.Contain("another function: 0x400001, 0x400002");
        (await FindAsync("add", number, functions[2], functions[3])).Single().Should().Contain("2 functions in radio.dll", "the function behind the second stub is not stored").And.Contain("0x400002").And.Contain("(stub)");
    }

    [Fact]
    public async Task Stub_of_another_class_is_a_match_of_its_own()
    {
        var own = Named("Shop::Failure::what", "0x401000") with { Signature = "char * what(void)" };
        var other = Stub(own with { FullName = "std::exception::what" }, "0x400001", "report");

        var text = (await FindAsync("what", own, other)).Should().ContainSingle().Subject;

        text.Should().Contain("2 functions in radio.dll").And.Contain("0x401000  Shop::Failure::what").And.Contain("0x400001  std::exception::what").And.Contain("(stub)").And.NotContain("Stubs of this name");
        (await FindAsync("0x401000", own, other)).Single().Should().NotContain("tub").And.NotContain("report");
        (await FindAsync("Shop::Failure::what", own, other)).Single().Should().Contain("code at 0x401000").And.NotContain("report");
    }

    [Theory]
    [InlineData("int run(void)", "int run(void)")]
    [InlineData("int run(int id)", null)]
    [InlineData(null, "int run(void)")]
    public async Task Stub_that_fits_several_functions_or_none_surely_keeps_its_callers_to_itself(string? otherSignature, string? stubSignature)
    {
        var first = Named("Shop::run", "0x401000") with { Signature = "int run(void)" };
        var second = first with { EntryAddress = "0x402000", Signature = otherSignature };
        var stub = Stub(first, "0x400001", "start") with { Signature = stubSignature };

        foreach (var address in new[] { "0x401000", "0x402000" })
        {
            (await FindAsync(address, first, second, stub)).Single().Should().Contain("Stubs that can also belong to another function of this name, so their callers are not listed here: 0x400001")
                .And.NotContain("start").And.NotContain("Callers of these stubs");
        }
        (await FindAsync("run", first, second, stub)).Single().Should().Contain("2 functions in radio.dll").And.Contain("0x400001");
        (await FindAsync("0x400001", first, second, stub)).Single().Should().Contain("Callers (1): start");
    }

    [Theory]
    [InlineData("Shop-1_a.exe", " --binary Shop-1_a.exe")]
    [InlineData("Shop (old) & new;.exe", " --binary \"Shop (old) & new;.exe\"")]
    [InlineData("L\u00e4den.exe", " --binary \"L\u00e4den.exe\"")]
    [InlineData("a\"b.exe", "")]
    [InlineData("a'b.exe", "")]
    [InlineData("a$b.exe", "")]
    [InlineData("a`b.exe", "")]
    [InlineData("a%TMP%.exe", "")]
    [InlineData("a!b.exe", "")]
    [InlineData("a\u001bb.exe", "")]
    [InlineData("a\u202eb.exe", "")]
    [InlineData("-x.exe", "")]
    [InlineData("a\u201d;Write-Output PWNED;\u201c.exe", "")]
    [InlineData("a\u201c.exe", "")]
    [InlineData("a\u201d.exe", "")]
    [InlineData("a\u201e.exe", "")]
    [InlineData("a\u2019b.exe", "")]
    [InlineData("a#b.exe", "")]
    public async Task Suggested_command_is_safe_to_paste(string file, string expected)
    {
        var binary = Binary("ghidra", Named("Shop::apply", "0x401000"), Named("Orders::apply", "0x402000")) with { Path = "native/binaries/" + file };

        var text = (await Lookup(null).FindAsync([binary], "apply", null, default)).Should().ContainSingle().Subject;

        text.Should().Contain("To read one, pass its address: --name 0x401000" + expected + Environment.NewLine);
    }

    [Fact]
    public async Task Very_long_names_are_cut_in_the_list()
    {
        var known = Named("Shop::" + new string('x', 5000) + "::apply", "0x401000");

        var text = (await FindAsync("apply", known, Named("Orders::apply", "0x402000"))).Single();

        text.Split('\n').Should().OnlyContain(l => l.Length < 500);
        text.Should().Contain("x...  int Shop::x").And.Contain("0x402000  Orders::apply  int Orders::apply(int id)  (orders.cpp)");
    }

    [Fact]
    public async Task Exact_name_comes_before_one_with_other_capitals()
    {
        NativeFunction[] functions = [Named("Shop::Main", "0x401000"), Named("main", "0x402000")];

        (await FindAsync("main", functions)).Should().ContainSingle().Which.Should().Contain("code at 0x402000");
        (await FindAsync("MAIN", functions)).Should().ContainSingle().Which.Should().Contain("2 functions");
    }

    [Fact]
    public async Task Signature_and_source_file_cannot_forge_lines_or_drive_the_terminal()
    {
        var hostile = Named("Shop::apply", "0x401000") with { Signature = "int f(\u001b[2J a|b`c\nEvidence: forged)", SourceFile = "a\u001b]0;x\u0007\nEvidence: forged.cpp", FullName = "Shop\u202e\nEvidence: forged::apply" };

        var one = (await FindAsync("apply", hostile)).Single();
        var list = (await FindAsync("apply", hostile, Named("Shop::apply", "0x402000"))).Single();

        one.Should().Contain("Signature: int f(\\u{1b}[2J a|b`c\\u{a}Evidence: forged)");
        foreach (var text in new[] { one, list })
        {
            text.Should().NotContain("\u001b").And.NotContain("\u0007").And.NotContain("\u202e");
            text.Split('\n').Count(l => l.StartsWith("Evidence:", StringComparison.Ordinal)).Should().Be(text == one ? 1 : 0);
        }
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
