using System.Text;
using FluentAssertions;
using Prybar.Core.Utilities;

namespace Prybar.Core.Tests.Utilities;

public sealed class CStringEscapesTests
{
    [Theory]
    [InlineData(@"C:\\new folder\\temp\\readme", @"C:\new folder\temp\readme")]
    [InlineData(@"a\r\n\tb\012", "a\r\n\tb\n")]
    [InlineData(@"http:\x2f\x2fhost", "http://host")]
    [InlineData(@"\x2fadmin", "/admin")]
    [InlineData(@"say \""hi\"" \'x\' \?", "say \"hi\" 'x' ?")]
    [InlineData(@"\303\251 \xc3\xa9 \xe9 \u00e9 \U0001F600", "\u00e9 \u00e9 \u00e9 \u00e9 \U0001F600")]
    [InlineData(@"\0", "\0")]
    [InlineData(@"\q \x \u12 \U99999999 end\", @"\q \x \u12 \U99999999 end\")]
    [InlineData(@"\\n", @"\n")]
    [InlineData("plain", "plain")]
    public void Escapes_are_read_as_in_C(string escaped, string text)
    {
        CStringEscapes.Decode(escaped).Should().Be(text);
    }

    [Fact]
    public void Positions_lead_back_to_the_source()
    {
        const string source = @"--a\x2fb\303\251c\U0001F600d";
        var text = new StringBuilder();
        var positions = new List<int>();

        CStringEscapes.Decode(source, 2, source.Length, text, positions);

        text.ToString().Should().Be("a/b\u00e9c\U0001F600d");
        positions.Should().Equal(2, 3, 7, 8, 16, 17, 17, 27);
    }
}
