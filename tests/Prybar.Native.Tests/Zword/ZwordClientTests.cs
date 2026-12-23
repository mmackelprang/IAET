using System.Globalization;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Native.Zword;

namespace Prybar.Native.Tests.Zword;

public sealed class ZwordClientTests
{
    private const string NoCalls = """{"callers":[],"callees":[],"next_offset":null,"status":"partial","subject":{"function":{"address":"0x180003720","name":"rtlsdr_open"}}}""";

    private static ZwordClient Client(FakeZword zword) => new(zword, "store", TimeSpan.FromSeconds(5));

    [Theory]
    [InlineData("zword 0.2.4 (commit 69f50a754054, x86_64-pc-windows-msvc)", "0.2.4")]
    [InlineData("zword 1.0.0-rc.1", "1.0.0-rc.1")]
    [InlineData("zword ../../evil", null)]
    [InlineData("something else 9.9", null)]
    public async Task Version_is_only_accepted_when_it_looks_like_one(string output, string? expected)
    {
        var (version, error) = await Client(new FakeZword().On("--version", output)).GetVersionAsync();

        version.Should().Be(expected);
        (error is null).Should().Be(expected is not null);
    }

    [Fact]
    public async Task Tool_provider_reports_missing_broken_and_untested_zword()
    {
        async Task<ToolHealth> Check(FakeZword? zword) => await new ZwordToolProvider(() => zword, _ => null).CheckAsync();

        (await new ZwordToolProvider(() => new FakeZword().On("--version", "zword 0.2.4"), _ => "/no/such/zword").CheckAsync()).Should()
            .Match<ToolHealth>(h => h.Available && h.Message!.Contains("PATH is searched instead"));
        (await Check(null)).Should().Match<ToolHealth>(h => !h.Available && h.Optional && h.Message!.Contains("PRYBAR_ZWORD_PATH"));
        (await Check(new FakeZword().On("--version", "zword 0.2.4", exitCode: 1, stderr: "missing DLL"))).Should()
            .Match<ToolHealth>(h => !h.Available && h.Message!.Contains("code 1: missing DLL"));
        (await Check(new FakeZword().On("--version", "zword 0.9.0"))).Should()
            .Match<ToolHealth>(h => h.Available && h.Version == "0.9.0" && h.Message!.Contains("tested version: 0.2.4"));
        (await Check(new FakeZword().On("--version", "zword 0.2.4"))).Should().Match<ToolHealth>(h => h.Available && h.Message == null);
    }

    [Fact]
    public async Task Tables_are_read_page_by_page()
    {
        static string Page(int first, int count, string next)
        {
            var rows = Enumerable.Range(first, count).Select(i => "{\"library\":{\"text\":\"A.dll\"},\"name\":{\"text\":\"f" + i.ToString(CultureInfo.InvariantCulture) + "\"}}");
            return $$"""{"status":"partial","next_offset":{{next}},"diagnostic":"delay-load imports are outside this page's coverage","records":[{{string.Join(',', rows)}}]}""";
        }

        var zword = new FakeZword().On("pe-imports", Page(0, 256, "256")).On("pe-imports", Page(256, 10, "null"))
            .On("pe-delay-imports", FakeZword.EmptyPage).On("pe-exports", FakeZword.EmptyPage);

        var tables = await Client(zword).ReadTablesAsync(FakeZword.PeId, BinaryFormat.Pe);

        tables.Imports.Should().HaveCount(266);
        tables.Libraries.Should().Equal("A.dll");
        tables.Problems.Should().BeEmpty("the delay-load table is read separately");
        zword.Calls.Where(c => c[0] == "pe-imports").Select(c => c[c.ToList().IndexOf("--offset") + 1]).Should().Equal("0", "256");
    }

    [Theory]
    [InlineData("""{"status":"unsupported","next_offset":null,"records":[],"diagnostic":"expected a PE32 image"}""", 0, "expected a PE32 image")]
    [InlineData("""{"status":"error","message":"store is damaged"}""", 1, "store is damaged")]
    [InlineData("not json", 0, "unreadable JSON")]
    [InlineData("""{"status":"complete"}""", 0, "no 'records' list")]
    [InlineData("""{"status":"complete","records":[],"next_offset":0}""", 0, "repeated page")]
    public async Task A_table_that_cannot_be_read_is_reported(string reply, int exitCode, string expected)
    {
        var zword = new FakeZword().On("pe-imports", reply, exitCode).On("pe-delay-imports", FakeZword.EmptyPage).On("pe-exports", FakeZword.EmptyPage);

        var tables = await Client(zword).ReadTablesAsync(FakeZword.PeId, BinaryFormat.Pe);

        tables.Problems.Should().ContainSingle().Which.Should().StartWith("Import table incomplete").And.Contain(expected);
    }

    [Fact]
    public async Task Macho_symbols_keep_library_and_address()
    {
        var zword = new FakeZword()
            .On("symbols", """{"status":"complete","next_offset":null,"symbols":[{"name":"___bzero","address":null,"library":"/usr/lib/libSystem.B.dylib"}]}""")
            .On("symbols", """{"status":"complete","next_offset":null,"symbols":[{"name":"_sqlite3_open","address":71696}]}""");

        var tables = await Client(zword).ReadTablesAsync(FakeZword.PeId, BinaryFormat.MachO);

        tables.Imports.Should().ContainSingle().Which.Library.Should().Be("/usr/lib/libSystem.B.dylib");
        tables.Exports.Should().ContainSingle().Which.Address.Should().Be(71696UL);
    }

    [Fact]
    public async Task Interrupted_sweep_is_an_error()
    {
        var zword = new FakeZword().On("sweep-export", """{"exported":null,"status":"pending"}""");

        var (summary, _, error, foundNothing) = await Client(zword).SweepAsync(FakeZword.PeId, "unused.tsv");

        summary.Should().BeNull();
        foundNothing.Should().BeFalse();
        error.Should().Contain("status pending");
    }

    [Fact]
    public async Task Function_not_found_with_exit_code_zero_is_not_an_empty_answer()
    {
        var byName = new FakeZword().On("callers", """{"status":"not_found","name":"nosuch","similar":[],"message":"No indexed name matches."}""");
        // An unmapped address is answered with status partial and no function.
        var byAddress = new FakeZword().On("callers", """{"callers":[],"status":"partial","next_offset":null,"status":"partial","subject":{"address_match":"none"}}""");

        foreach (var zword in new[] { byName, byAddress })
        {
            var (answer, error) = await Client(zword).DescribeFunctionAsync(FakeZword.PeId, "nosuch");
            answer.Should().BeNull();
            error.Should().Be(ZwordClient.FunctionNotFound);
        }
    }

    [Fact]
    public async Task Ambiguous_name_is_reported_with_its_message()
    {
        var zword = new FakeZword().On("callers", """{"status":"ambiguous","message":"2 functions have this name"}""");

        var (_, error) = await Client(zword).DescribeFunctionAsync(FakeZword.PeId, "init");

        error.Should().Contain("ambiguous").And.Contain("2 functions have this name");
    }

    [Fact]
    public async Task Describe_follows_split_parts_and_drops_jumps_between_them()
    {
        var zword = new FakeZword()
            .On("callers", """{"callers":[{"address":"0x180003643","fragment_of":{"address":"0x1800035f0","name":"set_offset"}},{"address":"0x180009000"}],"next_offset":null,"status":"partial","subject":{"function":{"address":"0x180003720","name":"rtlsdr_open"}}}""")
            .On("callees", """{"callees":[{"address":"0x18000375d","evidence":["unwind_fragment"]},{"import":true,"library":"MSVCR100.dll","name":"malloc"}],"next_offset":null,"status":"partial","subject":{"function":{"address":"0x180003720","end":"0x18000375d"}}}""")
            .On("callees", """{"callees":[{"address":"0x180003730","note":"not an indexed function start"},{"address":"0x180001230"}],"next_offset":null,"status":"partial","subject":{"fragment_of":{"address":"0x180003720"},"function":{"address":"0x18000375d","end":"0x1800038a5"}}}""")
            .On("decompile", """{"status":"complete","analysis_status":"partial","complete_text":true,"pseudocode":"int x;"}""");

        var (answer, error) = await Client(zword).DescribeFunctionAsync(FakeZword.PeId, "rtlsdr_open");

        error.Should().BeNull();
        answer!.Name.Should().Be("rtlsdr_open");
        answer.Callers.Should().Equal("set_offset", "sub_180009000");
        answer.Callees.Should().Equal("MSVCR100.dll!malloc", "sub_180001230");
        answer.PseudocodeStatus.Should().Be("complete");
        answer.Problems.Should().HaveCount(2).And.Contain(p => p.Contains("analysis behind the pseudocode is partial"))
            .And.Contain(p => p.Contains("partial without a reason"), "zword called the lists partial");
    }

    [Fact]
    public async Task Describe_follows_a_part_that_is_entered_by_falling_through()
    {
        // As zword 0.2.4 answers for rtlsdr_get_device_name: the first part has no reference to the second.
        var zword = new FakeZword().On("callers", NoCalls)
            .On("callees", """{"callees":[],"next_offset":null,"status":"partial","subject":{"function":{"address":"0x180003720","end":"0x180003737"}}}""")
            .On("callees", """{"callees":[{"name":"libusb_init","library":"libusb-1.0.dll"}],"next_offset":null,"status":"partial","subject":{"fragment_of":{"address":"0x180003720"},"function":{"address":"0x180003737","end":"0x180003800"}}}""")
            .On("callees", """{"callees":[{"name":"not_ours"}],"next_offset":null,"status":"partial","subject":{"function":{"address":"0x180003800","end":"0x180003900"}}}""")
            .On("decompile", """{"status":"complete","complete_text":true,"pseudocode":"int x;"}""");

        var (answer, _) = await Client(zword).DescribeFunctionAsync(FakeZword.PeId, "rtlsdr_open");

        answer!.Callees.Should().Equal("libusb-1.0.dll!libusb_init");
        zword.Calls.Where(c => c[0] == "callees").Select(c => c[^1]).Should().Equal("0x180003720", "0x180003737", "0x180003800");
    }

    [Fact]
    public async Task Arm_mapping_symbols_are_not_function_names()
    {
        var zword = new FakeZword()
            .On("functions", """{"functions":[{"address":508,"name":"$a"},{"address":600,"name":"$t.3"},{"address":700,"name":"$adjust"}],"next_offset":null}""")
            .On("callers", """{"callers":[{"address":"0x10","name":"$d"}],"next_offset":null,"status":"partial","subject":{"function":{"address":"0x1fc","name":"$a"}}}""")
            .On("callees", """{"callees":[{"address":"0x20","name":"$x.1"}],"next_offset":null,"status":"partial","subject":{"function":{"address":"0x1fc"}}}""")
            .On("decompile", """{"status":"complete","complete_text":true,"pseudocode":"int x;"}""");

        var (names, _) = await Client(zword).ReadFunctionNamesAsync(FakeZword.PeId, 10);
        var (answer, _) = await Client(zword).DescribeFunctionAsync(FakeZword.PeId, "0x1fc");

        names.Should().ContainSingle().Which.Value.Should().Be("$adjust");
        (answer!.Name, answer.Callers![0], answer.Callees![0]).Should().Be(("sub_1fc", "sub_10", "sub_20"));
    }

    [Theory]
    [InlineData(false, "false", "false", 0, "function_index_partial", "Some code was not decoded, so a caller or callee can be missing.")]
    [InlineData(true, "true", "false", 0, "function_index_partial", "INCOMPLETE: zword hit its decoding limit")]
    [InlineData(true, "false", "true", 0, "function_index_partial", "INCOMPLETE: zword hit its reference limit")]
    [InlineData(true, "false", "false", 3, "unreadable_functions", "INCOMPLETE: zword could not read 3 functions")]
    [InlineData(true, "false", "false", 0, "symbol_tables_partial", "INCOMPLETE: symbol_tables_partial")]
    public async Task Describe_says_when_calls_can_be_missing(bool strong, string decodeLimit, string rowLimit, int unreadable, string reason, string expected)
    {
        var index = $$$"""
            "status":"partial","next_offset":null,"subject":{"function":{"address":"0x1000","name":"f"}},"reference_index":{"status":"partial","completeness":{"state":"incomplete","reasons":[{"reason":"{{{reason}}}"}]},"decode_limit_reached":{{{decodeLimit}}},"row_limit_reached":{{{rowLimit}}},"unreadable_functions":{{{unreadable}}}}
            """;
        var zword = new FakeZword().On("callers", $$"""{"callers":[],{{index}}}""").On("callees", $$"""{"callees":[],{{index}}}""")
            .On("decompile", """{"status":"complete","complete_text":true,"pseudocode":"int x;"}""");

        var (answer, _) = await Client(zword).DescribeFunctionAsync(FakeZword.PeId, "f");

        answer!.Problems.Should().OnlyHaveUniqueItems().And.ContainSingle(p => p.Contains(expected));
        answer.Problems.Any(p => p.Contains("INCOMPLETE", StringComparison.Ordinal)).Should().Be(strong);
    }

    [Fact]
    public async Task Describe_repeats_a_preparing_answer_and_keeps_partial_failures()
    {
        var zword = new FakeZword().On("callers", """{"status":"preparing"}""").On("callers", NoCalls)
            .On("callees", string.Empty, failure: "zword callees exceeded 10 minutes and was terminated")
            .On("decompile", """{"status":"unsupported","message":"not code"}""", exitCode: 1);

        var (answer, _) = await Client(zword).DescribeFunctionAsync(FakeZword.PeId, "rtlsdr_open");

        answer!.Callers.Should().BeEmpty();
        answer.Callees.Should().BeNull("a failed question is not the same as no callees");
        answer.Pseudocode.Should().BeNull();
        answer.Problems.Should().Contain(p => p.Contains("terminated")).And.Contain(p => p.Contains("not code"));
    }

    [Fact]
    public async Task Describe_gives_up_on_an_index_that_never_gets_ready()
    {
        var (answer, error) = await Client(new FakeZword().On("callers", """{"status":"preparing"}""")).DescribeFunctionAsync(FakeZword.PeId, "x");

        answer.Should().BeNull();
        error.Should().Contain("still preparing");
    }
}
