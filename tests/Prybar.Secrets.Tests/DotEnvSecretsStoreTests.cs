using FluentAssertions;
using Prybar.Secrets;

namespace Prybar.Secrets.Tests;

public sealed class DotEnvSecretsStoreTests : IDisposable
{
    private readonly string _rootDir;
    private readonly DotEnvSecretsStore _store;

    public DotEnvSecretsStoreTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "prybar-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(_rootDir, "proj"));
        _store = new DotEnvSecretsStore(_rootDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
            Directory.Delete(_rootDir, recursive: true);
    }

    [Fact]
    public async Task Get_returns_null_when_no_env_file()
    {
        var result = await _store.GetAsync("proj", "MY_KEY");
        result.Should().BeNull();
    }

    [Fact]
    public async Task Set_and_Get_round_trip()
    {
        await _store.SetAsync("proj", "MY_TOKEN", "secret123");
        var result = await _store.GetAsync("proj", "MY_TOKEN");
        result.Should().Be("secret123");
    }

    [Fact]
    public async Task Set_overwrites_existing_key()
    {
        await _store.SetAsync("proj", "KEY", "old");
        await _store.SetAsync("proj", "KEY", "new");
        var result = await _store.GetAsync("proj", "KEY");
        result.Should().Be("new");
    }

    [Fact]
    public async Task List_returns_all_keys()
    {
        await _store.SetAsync("proj", "A", "1");
        await _store.SetAsync("proj", "B", "2");
        var all = await _store.ListAsync("proj");
        all.Should().HaveCount(2);
        all["A"].Should().Be("1");
        all["B"].Should().Be("2");
    }

    [Fact]
    public async Task Remove_deletes_key()
    {
        await _store.SetAsync("proj", "REMOVE_ME", "val");
        await _store.RemoveAsync("proj", "REMOVE_ME");
        var result = await _store.GetAsync("proj", "REMOVE_ME");
        result.Should().BeNull();
    }

    [Fact]
    public async Task Handles_values_containing_equals_signs()
    {
        await _store.SetAsync("proj", "TOKEN", "abc==def=ghi");
        var result = await _store.GetAsync("proj", "TOKEN");
        result.Should().Be("abc==def=ghi");
    }

    [Fact]
    public async Task Ignores_comments_and_blank_lines()
    {
        var envPath = Path.Combine(_rootDir, "proj", ".env.prybar");
        await File.WriteAllTextAsync(envPath, "# comment\n\nKEY=value\n");
        var result = await _store.GetAsync("proj", "KEY");
        result.Should().Be("value");
    }

    [Theory]
    [InlineData("line1\nOTHER=line2\r\nend")]
    [InlineData(" spaces around ")]
    [InlineData("json:\"x\"")]
    [InlineData("\"quoted\" and = and # and \\n")]
    [InlineData("")]
    public async Task A_value_is_read_back_as_it_was_set(string value)
    {
        await _store.SetAsync("proj", "A", value);
        await _store.SetAsync("proj", "B", "other"); // Writes the file again.

        (await _store.ListAsync("proj")).Should().Equal(new Dictionary<string, string> { ["A"] = value, ["B"] = "other" });
    }

    [Theory]
    [InlineData("A=B")]
    [InlineData("A\nB")]
    [InlineData("#A")]
    [InlineData(" A")]
    [InlineData("")]
    public async Task A_name_that_a_line_cannot_hold_is_refused(string key)
    {
        var act = () => _store.SetAsync("proj", key, "value");

        await act.Should().ThrowAsync<ArgumentException>();
        File.Exists(Path.Combine(_rootDir, "proj", ".env.prybar")).Should().BeFalse();
    }

    [Fact]
    public async Task Files_of_earlier_versions_and_edited_ones_still_load()
    {
        var lines = "# Prybar secrets\n\nQUOTED=\"abc\"\nBASE64=YWJj==\n  SPACED = x y \nESCAPES=a\\nb\nHAND=json:\"open\n";
        await File.WriteAllTextAsync(Path.Combine(_rootDir, "proj", ".env.prybar"), lines);

        (await _store.ListAsync("proj")).Should().Equal(new Dictionary<string, string>
        {
            ["QUOTED"] = "\"abc\"", ["BASE64"] = "YWJj==", ["SPACED"] = " x y", ["ESCAPES"] = "a\\nb", ["HAND"] = "json:\"open",
        });
    }
}
