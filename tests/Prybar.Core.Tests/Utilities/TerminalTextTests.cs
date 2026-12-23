using FluentAssertions;
using Prybar.Core.Utilities;

namespace Prybar.Core.Tests.Utilities;

public class TerminalTextTests
{
    [Theory]
    [InlineData("rtl\u001b[2J\u001b]0;PWN\u0007", "rtl\\u{1b}[2J\\u{1b}]0;PWN\\u{7}")]
    [InlineData("a\nEvidence: x\r\tb", "a\\u{a}Evidence: x\\u{d}\\u{9}b")]
    [InlineData("a\u202eb\u2066c\u200bd", "a\\u{202e}b\\u{2066}c\\u{200b}d")]
    [InlineData("a\u009bb\u2028c", "a\\u{9b}b\\u{2028}c")]
    [InlineData("größe_日本😀 \\n", "größe_日本😀 \\n")]
    [InlineData(null, "")]
    public void Escape_shows_characters_that_drive_or_reorder_the_terminal(string? text, string expected) =>
        TerminalText.Escape(text).Should().Be(expected);

    [Fact]
    public void Escape_keeps_only_newline_and_tab_in_pseudocode() =>
        TerminalText.Escape("{\r\n\tx;\u001b[2J\r}\n", keepLines: true).Should().Be("{\n\tx;\\u{1b}[2J\\u{d}}\n");
}
