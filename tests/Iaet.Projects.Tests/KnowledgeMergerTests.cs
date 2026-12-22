using System.Text.Json.Nodes;
using FluentAssertions;

namespace Iaet.Projects.Tests;

public sealed class KnowledgeMergerTests : IDisposable
{
    private static readonly Dictionary<string, string[]> Identity = new()
    {
        ["services"] = ["uuid"],
        ["characteristics"] = ["uuid"],
        ["pinnedDomains"] = ["domain"],
        ["endpoints"] = ["signature"],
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
    // Paths that differ in case are different endpoints, also within one run; domains are not.
    [InlineData("""{"endpoints":[{"signature":"GET /Users"}]}""", """{"endpoints":[{"signature":"GET /users"},{"signature":"GET /USERS"}]}""",
        """{"endpoints":[{"signature":"GET /Users"},{"signature":"GET /users"},{"signature":"GET /USERS"}]}""")]
    [InlineData("""{"pinnedDomains":[{"domain":"A.com"}]}""", """{"pinnedDomains":[{"domain":"a.com"}]}""", """{"pinnedDomains":[{"domain":"A.com"}]}""")]
    // Plain lists have no duplicates, not even from one run.
    [InlineData("""{"permissions":["A"]}""", """{"permissions":["B","A","B"]}""", """{"permissions":["A","B"]}""")]
    // A run without a HCI log does not remove the results of one with it.
    [InlineData("""{"hciLog":{"packets":3}}""", """{"hciLog":null}""", """{"hciLog":{"packets":3}}""")]
    public async Task Merge_adds_without_losing_anything(string existing, string fresh, string expected) =>
        (await MergeAsync(existing, fresh)).Should().Be(expected);

    private Task<IReadOnlyList<string>> AnalyzeAsync(string version, bool refreshFacts = true) =>
        KnowledgeMerger.MergeFileAsync(FilePath, new JsonObject { ["versionName"] = version }, Identity, refreshFacts);

    private async Task<string> VersionAsync() =>
        JsonNode.Parse(await File.ReadAllTextAsync(FilePath).ConfigureAwait(false))!["versionName"]!.GetValue<string>();

    [Fact]
    public async Task A_single_value_follows_the_analysis_until_someone_corrects_it()
    {
        await AnalyzeAsync("1");
        (await AnalyzeAsync("2")).Should().BeEmpty();
        (await VersionAsync()).Should().Be("2");

        var text = await File.ReadAllTextAsync(FilePath);
        await File.WriteAllTextAsync(FilePath, text.Replace("\"versionName\": \"2\",", "\"versionName\": \"corrected\",", StringComparison.Ordinal));
        var kept = await AnalyzeAsync("3");

        (await VersionAsync()).Should().Be("corrected");
        kept.Should().ContainSingle().Which.Should().Contain("corrected").And.Contain("\"3\"");
    }

    [Fact]
    public async Task A_single_value_from_an_unknown_source_is_kept_and_reported()
    {
        await File.WriteAllTextAsync(FilePath, """{"versionName":"1"}""");

        (await AnalyzeAsync("2")).Should().ContainSingle();
        (await VersionAsync()).Should().Be("1");
    }

    [Fact]
    public async Task A_default_does_not_replace_a_value_but_is_replaced_by_one()
    {
        await AnalyzeAsync("unknown", refreshFacts: false);
        await AnalyzeAsync("1");
        (await AnalyzeAsync("unknown", refreshFacts: false)).Should().BeEmpty();

        (await VersionAsync()).Should().Be("1");
    }

    [Fact]
    public async Task Writing_leaves_no_temporary_file()
    {
        await AnalyzeAsync("1");

        _dir.GetFiles().Select(f => f.Name).Should().Equal("k.json");
    }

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
