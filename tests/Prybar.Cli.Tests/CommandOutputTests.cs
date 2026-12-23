using System.Globalization;
using FluentAssertions;
using Prybar.Cli.Commands;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using NSubstitute;

namespace Prybar.Cli.Tests;

public class CommandOutputTests
{
    private static readonly DateTimeOffset Time = new(2026, 12, 20, 10, 1, 0, TimeSpan.Zero);

    [Fact]
    public void Catalog_and_stream_rows_show_dates()
    {
        var expected = Time.ToString("g", CultureInfo.CurrentCulture);
        var frame = new StreamFrame { Timestamp = Time, Direction = StreamFrameDirection.Sent, TextPayload = "hi", SizeBytes = 2 };
        var stream = new CapturedStream
        {
            Id = Guid.NewGuid(),
            SessionId = Guid.NewGuid(),
            Protocol = StreamProtocol.WebSocket,
            Url = "wss://example.com",
            StartedAt = Time,
            Metadata = new StreamMetadata(new Dictionary<string, string>()),
        };

        CatalogCommand.FormatRow(new EndpointGroup(EndpointSignature.FromRequest("GET", "/a"), 1, Time, Time))
            .Should().EndWith($" {expected,-22} {expected}");
        StreamsCommand.FormatRow(stream).Should().Contain($" {expected,-22} ");
        StreamsCommand.FormatRow(0, frame).Should().EndWith($" {expected,-22} hi");
    }

    [Theory]
    [InlineData("capture.prybar.json", "T-capture.prybar.json.gz")]
    [InlineData("capture.json", "T-capture.prybar.json.gz")]
    [InlineData("My.Capture.Prybar.JSON", "T-My.Capture.prybar.json.gz")]
    public void Archive_name_has_one_prybar_extension(string file, string expected)
    {
        ImportCommand.GetArchiveName(file, "T").Should().Be(expected);
    }

    [Fact]
    public async Task Replay_batch_continues_after_a_failure_and_reports_it()
    {
        var requests = Enumerable.Range(0, 3).Select(i => MakeRequest($"https://example.com/{i}")).ToList();
        var engine = Substitute.For<IReplayEngine>();
        engine.ReplayAsync(Arg.Any<CapturedRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ReplayResult(200, null, [], 1));
        engine.ReplayAsync(requests[1], Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ReplayResult>(new HttpRequestException("refused")));
        await using var output = new StringWriter();

        var exitCode = await ReplayCommand.ReplayBatchAsync(engine, requests, output);

        exitCode.Should().Be(1);
        output.ToString().Should().Contain("https://example.com/2").And.Contain("[refused]")
            .And.Contain("1 of 3 request(s) could not be replayed.");
        (await ReplayCommand.ReplayBatchAsync(engine, [requests[0]], output)).Should().Be(0);
    }

    [Theory]
    [InlineData(typeof(FormatException))]
    [InlineData(typeof(ArgumentException))]
    [InlineData(typeof(NotSupportedException))]
    public async Task Replay_batch_reports_a_request_that_cannot_be_built(Type exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var requests = Enumerable.Range(0, 2).Select(i => MakeRequest($"https://example.com/{i}")).ToList();
        var engine = Substitute.For<IReplayEngine>();
        engine.ReplayAsync(requests[0], Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ReplayResult>((Exception)Activator.CreateInstance(exception, "bad method")!));
        engine.ReplayAsync(requests[1], Arg.Any<CancellationToken>()).Returns(new ReplayResult(200, null, [], 1));
        await using var output = new StringWriter();

        (await ReplayCommand.ReplayBatchAsync(engine, requests, output)).Should().Be(1);

        output.ToString().Should().Contain("[bad method]").And.Contain("https://example.com/1")
            .And.Contain("1 of 2 request(s) could not be replayed.");
    }

    private static CapturedRequest MakeRequest(string url) => new()
    {
        Id = Guid.NewGuid(),
        SessionId = Guid.NewGuid(),
        Timestamp = Time,
        HttpMethod = "GET",
        Url = url,
        RequestHeaders = [],
        ResponseStatus = 200,
        ResponseHeaders = [],
        DurationMs = 1,
    };

    [Theory]
    [InlineData("https://example.com/a", true)]
    [InlineData("http://example.com/a", true)]
    [InlineData("data:text/plain,hello", false)]
    [InlineData("blob:https://example.com/1", false)]
    [InlineData("chrome-extension://abc/x.js", false)]
    [InlineData("not a url", false)]
    public void Replay_sends_only_http_requests(string address, bool expected) =>
        ReplayCommand.IsHttp(MakeRequest(address)).Should().Be(expected);
}
