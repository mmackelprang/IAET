using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace Prybar.Specification.Tests;

/// <summary>The instructions for the agent that writes a specification have an example, which an agent copies. It has to work.</summary>
public sealed partial class AgentFileTests
{
    private static string Writer { get; } = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Docs", "spec-writer.md")).ReplaceLineEndings("\n");

    [Fact]
    public async Task The_example_of_a_draft_can_be_applied_and_checked()
    {
        using var shop = new ShopFillProject();

        (await shop.CreateAsync(Draft().Match(Writer).Groups[1].Value)).Should().BeEmpty();

        var spec = (await shop.Store.LoadAsync())!;
        (await SpecCheck.RunAsync(spec, new OwnerAnswers(), shop.Store.Folder)).Where(p => p.IsError).Should().BeEmpty();
        spec.Entries.Select(e => e.Kind).Distinct().Should().BeEquivalentTo(Enum.GetValues<EntryKind>(), "the example shows each kind");
        spec.Entries.Should().Contain(e => e.LooksLikeDefect).And.Contain(e => e.Topic == QuestionTopic.Users).And.Contain(e => e.Certainty == Certainty.Observed);
    }

    [Fact]
    public async Task The_code_of_the_example_is_that_of_the_sample()
    {
        var sample = (await File.ReadAllTextAsync(Path.Combine(ShopFillProject.Samples, "Program.cs"))).ReplaceLineEndings("\n").Split('\n');

        var lines = NumberedLine().Matches(Writer);

        lines.Should().NotBeEmpty();
        foreach (var line in lines.Select(m => m.Groups))
            line[2].Value.Trim().Should().Be(sample[int.Parse(line[1].Value, CultureInfo.InvariantCulture) - 1].Trim());
    }

    [Fact]
    public void Every_property_and_value_of_a_draft_is_explained()
    {
        var values = Enum.GetNames<EntryKind>().Concat(Enum.GetNames<DesignKind>()).Concat(Enum.GetNames<QuestionTopic>()).Concat(Enum.GetNames<Certainty>().Except([nameof(Certainty.Confirmed)]))
            .Select(JsonNamingPolicy.CamelCase.ConvertName);

        DraftFile.FactProperties.Concat(DraftFile.EntryProperties.Select(p => p.Name)).Concat(values).Where(n => !Writer.Contains($"`{n}`", StringComparison.Ordinal)).Should().BeEmpty();
    }

    [GeneratedRegex("^```json\n(.*?)^```", RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex Draft();

    [GeneratedRegex("^ *([0-9]+) \\| (.*)$", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex NumberedLine();
}
