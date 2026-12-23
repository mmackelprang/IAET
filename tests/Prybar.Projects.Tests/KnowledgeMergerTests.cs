using System.Text.Json.Nodes;
using FluentAssertions;

namespace Prybar.Projects.Tests;

public sealed class KnowledgeMergerTests : IDisposable
{
    private static readonly Dictionary<string, string[]> Identity = new()
    {
        ["services"] = ["uuid"],
        ["characteristics"] = ["uuid"],
        ["pinnedDomains"] = ["domain"],
        ["endpoints"] = ["signature"],
        ["entries"] = ["name", "source"],
    };

    private static readonly Dictionary<string, string[]> Followed = new()
    {
        ["entries"] = ["confidence", "line"],
        ["services"] = ["confidence"],
        ["characteristics"] = ["confidence"],
    };

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("prybar-merge-");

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

    [Theory]
    // Lists without followed fields, and the fields that do not follow, merge as they do without the option
    [InlineData("""{"endpoints":[{"signature":"GET /a","line":1,"confidence":"low"}],"permissions":["A"]}""",
        """{"endpoints":[{"signature":"GET /a","line":2,"confidence":"high"},{"signature":"GET /b"}],"permissions":["A","B"]}""")]
    [InlineData("""{"services":[{"uuid":"AB","name":"Radio","kind":null}],"note":"x"}""", """{"services":[{"uuid":"ab","name":"Unknown","kind":"custom"}]}""")]
    [InlineData("""{"pinnedDomains":[{"domain":"A.com","pins":["1"]}]}""", """{"pinnedDomains":[{"domain":"a.com","pins":["2"]}],"cleartextDefault":false}""")]
    public async Task Followed_fields_change_nothing_else(string existing, string fresh)
    {
        var without = await MergeAsync(existing, fresh);
        await File.WriteAllTextAsync(FilePath, existing);
        await FollowAsync(fresh);

        var with = await ReadAsync();
        (with["analyzedValues"] as JsonObject)?.Remove("services");
        if (with["analyzedValues"] is JsonObject { Count: 0 })
            with.Remove("analyzedValues");
        with.ToJsonString().Should().Be(without);
    }

    private Task<IReadOnlyList<string>> FollowAsync(string fresh) =>
        KnowledgeMerger.MergeFileAsync(FilePath, JsonNode.Parse(fresh)!.AsObject(), Identity, followed: Followed);

    private async Task<JsonObject> ReadAsync() =>
        JsonNode.Parse(await File.ReadAllTextAsync(FilePath).ConfigureAwait(false))!.AsObject();

    private async Task<string> ListAsync(string name) => (await ReadAsync().ConfigureAwait(false))[name]!.ToJsonString();

    private async Task EditAsync(Action<JsonObject> edit)
    {
        var file = await ReadAsync().ConfigureAwait(false);
        edit(file);
        await File.WriteAllTextAsync(FilePath, file.ToJsonString()).ConfigureAwait(false);
    }

    private static string Characteristic(string confidence) => $$"""{"characteristics":[{"uuid":"AB","confidence":"{{confidence}}"}]}""";

    private static string InService(string confidence) => $$"""{"services":[{"uuid":"1","confidence":"high",{{Characteristic(confidence)[1..]}}]}""";

    [Theory]
    [InlineData("low", "medium", "medium")]
    [InlineData("medium", "high", "high")]
    [InlineData("medium", "low", "medium")]
    public async Task A_better_confidence_replaces_the_analyzers_own(string first, string second, string expected)
    {
        await FollowAsync(Characteristic(first));
        await FollowAsync(Characteristic(second));
        (await ListAsync("characteristics")).Should().Be($$"""[{"uuid":"AB","confidence":"{{expected}}"}]""");
    }

    [Fact]
    public async Task A_better_confidence_reaches_entries_inside_entries()
    {
        await FollowAsync(InService("low"));
        await FollowAsync("""{"services":[]}""");
        await FollowAsync(InService("medium"));

        (await ListAsync("services")).Should().Contain("\"medium\"").And.NotContain("low");
    }

    [Fact]
    public async Task A_confidence_that_a_person_changed_stays()
    {
        await FollowAsync(Characteristic("medium"));
        await EditAsync(f => f["characteristics"]![0]!["confidence"] = "low");
        await FollowAsync(Characteristic("medium"));
        await FollowAsync(Characteristic("low"));
        await FollowAsync(Characteristic("high"));

        (await ListAsync("characteristics")).Should().Contain("low").And.NotContain("high");
    }

    [Fact]
    public async Task A_confidence_from_an_unknown_source_stays()
    {
        await File.WriteAllTextAsync(FilePath, Characteristic("low"));
        await FollowAsync(Characteristic("high"));

        (await ListAsync("characteristics")).Should().Contain("low");
    }

    private static string Entries(params int[] lines) =>
        $$"""{"entries":[{{string.Join(",", lines.Select(l => $$"""{"name":"KEY","source":"A.java","line":{{l}}}"""))}}]}""";

    private async Task<string> LinesAsync() => string.Join(",", (await ReadAsync().ConfigureAwait(false))["entries"]!.AsArray()
        .Select(e => e!["line"] + (e["notFound"] is null ? "" : " gone") + e["note"]));

    [Fact]
    public async Task Entries_follow_their_line()
    {
        await FollowAsync(Entries(10, 50));
        (await LinesAsync()).Should().Be("10,50");
        await FollowAsync(Entries(11, 51));
        (await LinesAsync()).Should().Be("11,51");

        // The entry on an unchanged line is that entry, even when an earlier one is gone
        await EditAsync(f => f["entries"]![1]!["note"] = " mine");
        (await FollowAsync(Entries(51))).Should().ContainSingle().Which.Should().Contain("1 of the entries").And.Contain("notFound");
        (await LinesAsync()).Should().Be("11 gone,51 mine");
        (await FollowAsync(Entries(51))).Should().BeEmpty("it was reported before");

        await FollowAsync(Entries(12, 51));
        (await LinesAsync()).Should().Be("12,51 mine");
    }

    [Fact]
    public async Task Lines_still_follow_after_a_person_deletes_an_entry()
    {
        await FollowAsync(Entries(10, 50));
        await EditAsync(f => f["entries"]!.AsArray().RemoveAt(0));
        await FollowAsync(Entries(60));

        (await LinesAsync()).Should().Be("60");
    }

    [Fact]
    public async Task Entries_and_lines_of_a_person_stay()
    {
        await File.WriteAllTextAsync(FilePath, """{"entries":[{"name":"by hand"},{"name":"OTHER","source":"B.java","line":3}]}""");
        await FollowAsync(Entries(10));
        await EditAsync(f => f["entries"]![2]!["line"] = 99);
        await FollowAsync(Entries(11));
        (await LinesAsync()).Should().Be(",3,99");

        await FollowAsync("""{"entries":[]}""");
        (await LinesAsync()).Should().Be(",3,99 gone");
    }

    [Fact]
    public async Task A_followed_run_without_news_leaves_the_file_byte_for_byte()
    {
        await FollowAsync(Entries(10, 50));
        await FollowAsync(InService("low"));
        var before = await File.ReadAllTextAsync(FilePath);
        await FollowAsync(InService("low"));

        (await File.ReadAllTextAsync(FilePath)).Should().Be(before);
    }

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
