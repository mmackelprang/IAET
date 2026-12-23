using FluentAssertions;
using Microsoft.Playwright;
using NSubstitute;

namespace Prybar.Capture.Tests;

public class CdpNetworkListenerTests
{
    private readonly IPage _page = Substitute.For<IPage>();
    private readonly CdpNetworkListener _listener = new(Guid.NewGuid());

    public CdpNetworkListenerTests() => _listener.Attach(_page);

    private IRequest Start(string url)
    {
        var request = Substitute.For<IRequest>();
        request.Method.Returns("GET");
        request.Url.Returns(url);
        request.ResourceType.Returns("fetch");
        request.AllHeadersAsync().Returns(new Dictionary<string, string>());
        _page.Request += Raise.Event<EventHandler<IRequest>>(_page, request);
        return request;
    }

    private static IResponse ResponseTo(IRequest request, int status = 200)
    {
        var response = Substitute.For<IResponse>();
        response.Request.Returns(request);
        response.Status.Returns(status);
        response.TextAsync().Returns("body");
        response.AllHeadersAsync().Returns(new Dictionary<string, string>());
        return response;
    }

    private void Answer(IResponse response) => _page.Response += Raise.Event<EventHandler<IResponse>>(_page, response);

    [Fact]
    public void An_answer_is_not_confused_by_a_pending_url_that_starts_the_same()
    {
        Start("https://x/v1/users:batch");
        Answer(ResponseTo(Start("https://x/v1/users")));

        _listener.DrainCaptured().Should().ContainSingle(r => r.Url == "https://x/v1/users");
        _listener.Failures.Should().BeEmpty();
        _listener.PendingCount.Should().Be(1);
    }

    [Fact]
    public void Equal_requests_answered_in_another_order_are_both_recorded()
    {
        var first = Start("https://x/a");
        var second = Start("https://x/a");

        Answer(ResponseTo(second, 201));
        Answer(ResponseTo(first, 202));

        _listener.DrainCaptured().Select(r => r.ResponseStatus).Should().Equal(201, 202);
        _listener.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task A_response_that_cannot_be_recorded_does_not_cost_the_others()
    {
        var broken = ResponseTo(Start("https://x/broken"));
        broken.AllHeadersAsync().Returns<Dictionary<string, string>>(_ => throw new InvalidOperationException("no headers"));
        Answer(broken);
        Answer(ResponseTo(Start("https://x/good")));

        await _listener.WaitForResponsesAsync(TimeSpan.Zero);

        _listener.DrainCaptured().Should().ContainSingle(r => r.Url == "https://x/good");
        _listener.Failures.Should().ContainSingle().Which.Should().Contain("https://x/broken").And.Contain("no headers");
    }

    [Fact]
    public void A_response_after_the_browser_closed_is_recorded_with_the_headers_of_the_event()
    {
        var response = ResponseTo(Start("https://x/a"));
        response.AllHeadersAsync().Returns<Dictionary<string, string>>(_ => throw new PlaywrightException("closed"));
        response.Headers.Returns(new Dictionary<string, string> { ["x-id"] = "1" });

        Answer(response);

        _listener.DrainCaptured().Should().ContainSingle(r => r.ResponseHeaders["x-id"] == "1");
    }

    [Fact]
    public void A_request_the_browser_gave_up_is_not_pending()
    {
        var request = Start("https://x/a");

        _page.RequestFailed += Raise.Event<EventHandler<IRequest>>(_page, request);

        _listener.PendingCount.Should().Be(0);
    }
}
