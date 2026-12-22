using FluentAssertions;
using Iaet.Native.Zword;

namespace Iaet.Native.Tests.Zword;

public sealed class ZwordSweepParserTests
{
    private static string Row(ulong address, string status, string code) => FakeZword.Row(address, status, code).TrimEnd('\n');

    [Fact]
    public void Reads_rows_and_counts_each_status()
    {
        var sweep = ZwordSweepParser.Parse(
        [
            Row(0x401000, "complete", "int a() {}"),
            Row(0x401010, "partial", "// unwind part: code split from the function at 0x401000\nint b() {}"),
            Row(0x401020, "failed", string.Empty),
        ], 100, includePseudocode: true);

        sweep.TotalFunctions.Should().Be(3);
        (sweep.Complete, sweep.Partial, sweep.NotDecompiled, sweep.Fragments).Should().Be((1, 1, 1, 1));
        sweep.Functions[0].Should().BeEquivalentTo(new { Name = "sub_401000", EntryAddress = "0x401000", Status = "complete", Pseudocode = "int a() {}" });
        sweep.Functions[2].Pseudocode.Should().BeNull();
    }

    [Fact]
    public void Counts_malformed_rows_and_keeps_the_good_ones()
    {
        var sweep = ZwordSweepParser.Parse(["0x1\tcomplete\tnot-base64!\t{}", "401000\tcomplete\t\t{}", "only one field", Row(0x401000, "complete", "x")], 100, false);

        sweep.MalformedRows.Should().Be(3);
        sweep.Functions.Should().ContainSingle().Which.Pseudocode.Should().BeNull("pseudocode is only kept on request");
    }

    [Fact]
    public void Limit_caps_the_list_but_not_the_counts()
    {
        var sweep = ZwordSweepParser.Parse([Row(1, "complete", "a"), Row(2, "partial", "b"), Row(3, "complete", "c")], 1, false);

        sweep.Functions.Should().ContainSingle();
        sweep.TotalFunctions.Should().Be(3);
        sweep.Partial.Should().Be(1);
        sweep.Starts.Should().Contain(3);
    }

    [Fact]
    public void Caps_long_pseudocode()
    {
        var sweep = ZwordSweepParser.Parse([Row(1, "complete", new string('x', ZwordSweepParser.MaxPseudocodeChars + 1))], 1, true);

        sweep.Functions[0].Pseudocode!.Length.Should().BeInRange(ZwordSweepParser.MaxPseudocodeChars, ZwordSweepParser.MaxPseudocodeChars + 100);
        sweep.Functions[0].Pseudocode.Should().EndWith("... */");
    }

    [Fact]
    public void Extracts_only_strings_zword_resolved_to_an_address()
    {
        const string code = """
            f("say \"hi\"\n" /* 0x180009800 */, "long text" /* 0x180009a00, truncated, 219 bytes */);
            g('"', "again" /* 0x18000a000 */, "again" /* 0x18000a000 */);
            // comment with "quotes" that is not a string reference
            """;

        ZwordSweepParser.ExtractStrings(code).Should().Equal("say \\\"hi\\\"\\n", "long text...", "again");
    }
}
