using System.Text.Json.Nodes;
using FluentAssertions;

namespace Iaet.Projects.Tests;

public sealed class KnowledgeMergerTests : IDisposable
{
    private static readonly Dictionary<string, string[]> Identity = new()
    {
        ["services"] = ["uuid"],
        ["characteristics"] = ["uuid"],
    };

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("iaet-merge-");

    private string FilePath => Path.Combine(_dir.FullName, "k.json");

    public void Dispose() => _dir.Delete(recursive: true);

    private async Task<string> MergeAsync(string existing, string fresh, bool refreshFacts = true)
    {
        await File.WriteAllTextAsync(FilePath, existing).ConfigureAwait(false);
        await KnowledgeMerger.MergeFileAsync(FilePath, JsonNode.Parse(fresh)!.AsObject(), Identity, refreshFacts).ConfigureAwait(false);
        return JsonNode.Parse(await File.ReadAllTextAsync(FilePath).ConfigureAwait(false))!.ToJsonString();
    }

    [Theory]
    // Entries and fields that only the file has stay; new entries are added.
    [InlineData("""{"services":[{"uuid":"a","note":"mine"}],"extra":1}""", """{"services":[{"uuid":"b"}]}""",
        """{"services":[{"uuid":"a","note":"mine"},{"uuid":"b"}],"extra":1}""")]
    // A corrected value wins, an empty one is filled, and the key ignores case.
    [InlineData("""{"services":[{"uuid":"AB","name":"Radio","kind":null}]}""", """{"services":[{"uuid":"ab","name":"Unknown","kind":"custom"}]}""",
        """{"services":[{"uuid":"AB","name":"Radio","kind":"custom"}]}""")]
    // Lists inside an entry are merged the same way.
    [InlineData("""{"services":[{"uuid":"a","characteristics":[{"uuid":"1","name":"x"}]}]}""",
        """{"services":[{"uuid":"a","characteristics":[{"uuid":"1","name":"y"},{"uuid":"2"}]}]}""",
        """{"services":[{"uuid":"a","characteristics":[{"uuid":"1","name":"x"},{"uuid":"2"}]}]}""")]
    // Plain lists have no duplicates, not even from one run.
    [InlineData("""{"permissions":["A"]}""", """{"permissions":["B","A","B"]}""", """{"permissions":["A","B"]}""")]
    // A run without a HCI log does not remove the results of one with it.
    [InlineData("""{"hciLog":{"packets":3}}""", """{"hciLog":null}""", """{"hciLog":{"packets":3}}""")]
    public async Task Merge_adds_without_losing_anything(string existing, string fresh, string expected) =>
        (await MergeAsync(existing, fresh)).Should().Be(expected);

    [Theory]
    [InlineData(true, """{"versionName":"2"}""")]
    [InlineData(false, """{"versionName":"1"}""")]
    public async Task Single_values_are_replaced_only_when_the_analyzer_had_a_source(bool refreshFacts, string expected) =>
        (await MergeAsync("""{"versionName":"1"}""", """{"versionName":"2"}""", refreshFacts)).Should().Be(expected);

    [Fact]
    public async Task A_run_without_news_leaves_the_file_byte_for_byte()
    {
        const string Hand = """{ "permissions" : [ "A" ] }""";
        await MergeAsync(Hand, """{"permissions":["A"]}""");

        (await File.ReadAllTextAsync(FilePath)).Should().Be(Hand);
    }

    [Theory]
    [InlineData("{ nope")]
    [InlineData("[]")]
    [InlineData("""{"services":"none"}""")]
    public async Task An_unusable_file_is_reported_and_kept(string existing)
    {
        var act = () => MergeAsync(existing, """{"services":[{"uuid":"a"}]}""");

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*k.json*");
        (await File.ReadAllTextAsync(FilePath)).Should().Be(existing);
    }
}
