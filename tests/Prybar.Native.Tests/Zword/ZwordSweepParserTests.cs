using System.Diagnostics;
using System.Text;
using FluentAssertions;
using Prybar.Native.Extractors;
using Prybar.Native.Zword;

namespace Prybar.Native.Tests.Zword;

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

        ZwordSweepParser.ExtractStrings(code).Should().Equal("say \"hi\"\n", "long text... (cut by zword)", "again");
    }

    [Fact]
    public void Strings_are_returned_as_they_are_in_the_file()
    {
        const string code = """
            puts("Cannot open C:\\new folder\\temp\\readme file" /* 0x1000 */);
            puts("Downloading from https:\x2f\x2f""cdn.example.test/file now please" /* 0x2000 */);
            puts(L"bad\015\012" L"wide \u00e9" /* 0x3000 */);
            puts("not resolved" "either");
            """;

        ZwordSweepParser.ExtractStrings(code).Should().Equal(
            @"Cannot open C:\new folder\temp\readme file", "Downloading from https://cdn.example.test/file now please", "bad\r\nwide \u00e9");
    }

    [Fact]
    public void Text_that_zword_cut_is_completed_from_the_file()
    {
        const string start = "usage: tool [options] file\n";
        var usage = start + "\t-a does this\n\t-b does that\n";
        var other = start + "something else entirely";
        var huge = start + new string('x', 20_000);
        byte[] image = [1, 0, .. Encoding.UTF8.GetBytes(other), 0, 0, .. Encoding.UTF8.GetBytes(usage), 0, .. Encoding.Unicode.GetBytes(usage), 0, 0, .. Encoding.UTF8.GetBytes(huge), 0];
        string Code(string prefix, int length) => $"f({prefix}\"usage: tool [options] file\\n\" /* 0x401000, truncated, {length} bytes */);";
        string Read(string prefix, int length) => ZwordSweepParser.Parse([Row(1, "complete", Code(prefix, length))], 1, false, image).Functions[0].ReferencedStrings.Single();

        Read(string.Empty, usage.Length).Should().Be(usage);
        Read("L", usage.Length * 2).Should().Be(usage);
        Read(string.Empty, huge.Length).Should().StartWith(start + "xxx").And.EndWith($"x... (cut by Prybar, {huge.Length} characters in the file)");
        Read(string.Empty, 99).Should().Be(start + "... (cut by zword)", "no text with this length begins like that");
    }

    [Theory]
    [InlineData("""f("a", "b" /* 0x1f */, L"c" /* 0x2 */)""", "b", "c")]
    [InlineData("""x = '"'; f("text" /* 0x1 */)""", "text")]
    [InlineData("""f("never closed); g("text" /* 0x1 */)""", "text")]
    [InlineData("""f("a\\" /* 0x1 */, "b\"c" /* 0x2 */)""", "a\\", "b\"c")]
    [InlineData("""f("a"    "b" /* 0x1 */)""", "b")]
    [InlineData("""f("a" /* 0x */, "b" /* 0x1, truncated, bytes */)""", "b")]
    [InlineData("\"a\\\nb\" /* 0x1 */")]
    public void Texts_are_found_from_any_quote(string code, params string[] expected) =>
        ZwordSweepParser.ExtractStrings(code).Should().Equal(expected);

    [Theory]
    [InlineData("""/* open(1) */ close(2); // read(3)""", "close")]
    [InlineData("""/* never closed open(1); "a(" 'b(' c(2)""", "open", "c")]
    [InlineData("""open("never closed); read(1);""", "open", "read")]
    [InlineData("""put('"'); get('"');""", "put", "get")]
    [InlineData("""a::b("x\"y(", ns::~T(1));""", "a::b", "ns::~T")]
    public void Calls_are_read_outside_literals_and_comments(string code, params string[] expected) =>
        ZwordSweepParser.ExtractCalls(" " + code).Should().Equal(expected);

    /// <summary>
    /// A literal or comment can begin at every one of these parts and never end. Compares two sizes, because the time
    /// itself depends on the machine and on the coverage tool: eight times the text takes about 8 times as long when
    /// the time is linear, and 64 times when it is quadratic.
    /// </summary>
    [Theory]
    [InlineData("\"\\")]
    [InlineData("'\\")]
    [InlineData("\"\" ")]
    [InlineData("\\\"")]
    [InlineData("/*")]
    [InlineData("\"' ")]
    [InlineData("a::")]
    [InlineData("3.", 50_000)]
    [InlineData("1.2.3 ", 50_000)]
    public void Time_grows_with_the_length_of_hostile_text(string part, int size = 4_000)
    {
        ArgumentNullException.ThrowIfNull(part);
        var ratio = double.MaxValue;
        for (var attempt = 0; attempt < 4 && ratio >= 24; attempt++)
        {
            var small = Math.Max(Measure(size), TimeSpan.FromMilliseconds(1).Ticks);
            ratio = Math.Min(ratio, (double)Measure(size * 8) / small);
        }
        ratio.Should().BeLessThan(24);

        long Measure(int length)
        {
            var text = string.Concat(Enumerable.Repeat(part, length / part.Length));
            var watch = Stopwatch.StartNew();
            ZwordSweepParser.ExtractStrings(text + "\" /* 0x");
            ZwordSweepParser.ExtractCalls(" " + text);
            LibraryFingerprinter.Fingerprint([new ExtractedString("sqlite_master deflate 1. " + text, 0, "ascii")], []);
            return watch.Elapsed.Ticks;
        }
    }

    [Fact]
    public void Version_of_a_library_is_read_from_a_text_that_names_it()
    {
        string? Version(string text) => LibraryFingerprinter.Fingerprint([new ExtractedString(text, 0, "ascii")], []).Single().Version;

        Version("3.45.1 sqlite_master").Should().Be("3.45.1");
        Version("sqlite_master 3.45.1").Should().BeNull();
        Version("SQLite version 3.40.0 sqlite3_").Should().Be("3.40.0");
        Version("1.3.1 deflate 1.").Should().Be("1.3.1");
    }
}
