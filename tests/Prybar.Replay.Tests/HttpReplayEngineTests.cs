using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Replay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using NSubstitute;

namespace Prybar.Replay.Tests;

public class HttpReplayEngineTests
{
    // ------------------------------------------------------------------ helpers

    private static CapturedRequest MakeCapturedRequest(
        string method = "GET",
        string url = "https://example.com/api/data",
        string? requestBody = null,
        int responseStatus = 200,
        string? responseBody = null,
        Dictionary<string, string>? requestHeaders = null,
        Dictionary<string, string>? responseHeaders = null)
    {
        return new CapturedRequest
        {
            Id              = Guid.NewGuid(),
            SessionId       = Guid.NewGuid(),
            Timestamp       = DateTimeOffset.UtcNow,
            HttpMethod      = method,
            Url             = url,
            RequestHeaders  = requestHeaders  ?? [],
            RequestBody     = requestBody,
            ResponseStatus  = responseStatus,
            ResponseHeaders = responseHeaders ?? [],
            ResponseBody    = responseBody,
            DurationMs      = 100,
        };
    }

    private static (HttpReplayEngine engine, FakeHttpHandler handler) CreateEngine(
        ReplayOptions? options = null,
        IReplayAuthProvider? authProvider = null,
        HttpStatusCode responseStatusCode = HttpStatusCode.OK,
        string? responseContent = null)
    {
        var handler = new FakeHttpHandler(responseStatusCode, responseContent);
        // HttpClient ownership transfers to HttpReplayEngine which is IDisposable;
        // tests dispose the engine, which covers the client lifetime.
        var client = new HttpClient(handler);
        try
        {
            var engine = new HttpReplayEngine(client, options ?? new ReplayOptions(), authProvider);
            return (engine, handler);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    // ------------------------------------------------------------------ tests

    [Fact]
    public async Task ReplayAsync_MatchingResponse_ReturnsNoDiffs()
    {
        var body = """{"id":1,"name":"Alice"}""";
        var original = MakeCapturedRequest(responseStatus: 200, responseBody: body);
        var (engine, _) = CreateEngine(responseStatusCode: HttpStatusCode.OK, responseContent: body);

        var result = await engine.ReplayAsync(original);

        result.ResponseStatus.Should().Be(200);
        result.Diffs.Should().BeEmpty();
        result.DurationMs.Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task ReplayAsync_DifferentResponse_ReportsDiffs()
    {
        var original = MakeCapturedRequest(
            responseStatus: 200,
            responseBody: """{"name":"Alice"}""");
        var (engine, _) = CreateEngine(
            responseStatusCode: HttpStatusCode.OK,
            responseContent: """{"name":"Bob"}""");

        var result = await engine.ReplayAsync(original);

        result.Diffs.Should().ContainSingle()
            .Which.Path.Should().Be("$.name");
    }

    [Fact]
    public async Task ReplayAsync_DryRun_DoesNotSendRequest()
    {
        var original = MakeCapturedRequest();
        var options  = new ReplayOptions { DryRun = true };
        var (engine, handler) = CreateEngine(options);

        var result = await engine.ReplayAsync(original);

        handler.CallCount.Should().Be(0);
        result.ResponseStatus.Should().Be(0);
        result.ResponseBody.Should().BeNull();
        result.Diffs.Should().BeEmpty();
        result.DurationMs.Should().Be(0);
    }

    [Fact]
    public async Task ReplayAsync_WithAuthProvider_CallsApplyAuthAsync()
    {
        var original     = MakeCapturedRequest();
        var authProvider = Substitute.For<IReplayAuthProvider>();
        var (engine, _)  = CreateEngine(authProvider: authProvider);

        await engine.ReplayAsync(original);

        await authProvider.Received(1)
            .ApplyAuthAsync(Arg.Any<HttpRequestMessage>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("POST", "{}", "application/json")]
    [InlineData("POST", "a=1", "application/x-www-form-urlencoded; charset=UTF-8")]
    [InlineData("GET", null, "application/json")]
    public async Task ReplayAsync_SendsTheCapturedContentTypeOnce(string method, string? body, string contentType)
    {
        var (engine, handler) = CreateEngine();

        await engine.ReplayAsync(MakeCapturedRequest(method, requestBody: body, requestHeaders: new()
        {
            ["content-type"] = contentType,
            ["content-length"] = "999",
            ["X-Custom"] = "kept",
        }));

        handler.LastHeaders["Content-Type"].Should().Equal(contentType);
        handler.LastHeaders["X-Custom"].Should().Equal("kept");
        handler.LastHeaders.Should().NotContain(h => h.Value.Contains("999"));
        handler.LastBody.Should().Be(body ?? string.Empty);
    }

    [Fact]
    public async Task ReplayAsync_WithoutCapturedContentType_SendsJsonForABodyAndNoContentOtherwise()
    {
        var (engine, handler) = CreateEngine();

        await engine.ReplayAsync(MakeCapturedRequest("POST", requestBody: "{}"));
        handler.LastHeaders["Content-Type"].Should().Equal("application/json; charset=utf-8");

        await engine.ReplayAsync(MakeCapturedRequest(requestHeaders: new() { [":authority"] = "example.com" }));
        handler.LastBody.Should().BeNull();
    }

    [Theory]
    [InlineData("GET", 10, 4)]     // First attempt and three retries
    [InlineData("GET", 2, 2)]      // Retries stop when the budget is used up
    [InlineData("POST", 10, 1)]
    [InlineData("PATCH", 10, 1)]
    public async Task RegisteredEngine_RetriesOnlySafeMethods_WithinTheRateLimit(string method, int perMinute, int expectedCalls)
    {
        using var handler = new FakeHttpHandler(HttpStatusCode.InternalServerError);
        using var services = BuildServices(handler, o => o.RequestsPerMinute = perMinute);

        var result = await services.GetRequiredService<IReplayEngine>().ReplayAsync(MakeCapturedRequest(method));

        result.ResponseStatus.Should().Be(500);
        handler.CallCount.Should().Be(expectedCalls);
    }

    [Fact]
    public async Task RegisteredEngine_CountsRetriesAndSharesTheBudgetBetweenEngines()
    {
        using var handler = new FakeHttpHandler(HttpStatusCode.InternalServerError);
        using var services = BuildServices(handler, o => o.RequestsPerMinute = 4);
        await services.GetRequiredService<IReplayEngine>().ReplayAsync(MakeCapturedRequest());

        var next = () => services.GetRequiredService<IReplayEngine>().ReplayAsync(MakeCapturedRequest());

        await next.Should().ThrowAsync<InvalidOperationException>().WithMessage("Per-minute*");
        handler.CallCount.Should().Be(4);
    }

    [Fact]
    public async Task ReplayAsync_WaitForRateLimit_WaitsForTheMinuteButNotForTheDay()
    {
        var options = new ReplayOptions { RequestsPerMinute = 1, RequestsPerDay = 2, WaitForRateLimit = true };
        using var limiter = new ReplayRateLimiter(options);
        using var client = new HttpClient(new FakeHttpHandler());
        using var engine = new HttpReplayEngine(client, options, rateLimiter: limiter);
        await engine.ReplayAsync(MakeCapturedRequest());

        using var cts = new CancellationTokenSource();
        var waiting = engine.ReplayAsync(MakeCapturedRequest(), cts.Token);
        waiting.IsCompleted.Should().BeFalse();
        await cts.CancelAsync();
        await waiting.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();

        options.RequestsPerDay = 1;
        using var dayLimited = new HttpReplayEngine(new HttpClient(new FakeHttpHandler()), options);
        await dayLimited.ReplayAsync(MakeCapturedRequest());
        await dayLimited.Invoking(e => e.ReplayAsync(MakeCapturedRequest()))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("Per-day*");
    }

    private static ServiceProvider BuildServices(FakeHttpHandler handler, Action<ReplayOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddPrybarReplay(configure);
        services.AddHttpClient(nameof(IReplayEngine)).ConfigurePrimaryHttpMessageHandler(() => handler);
        services.ConfigureAll<HttpStandardResilienceOptions>(o => o.Retry.Delay = TimeSpan.Zero);
        return services.BuildServiceProvider();
    }
}

// ---------------------------------------------------------------------------

/// <summary>A simple <see cref="HttpMessageHandler"/> that returns a canned response.</summary>
internal sealed class FakeHttpHandler : HttpMessageHandler
{
    private readonly HttpStatusCode _statusCode;
    private readonly string?        _content;

    public int CallCount { get; private set; }

    /// <summary>Request and content headers of the last request.</summary>
    public Dictionary<string, string[]> LastHeaders { get; private set; } = [];

    public string? LastBody { get; private set; }

    public FakeHttpHandler(HttpStatusCode statusCode = HttpStatusCode.OK, string? content = null)
    {
        _statusCode = statusCode;
        _content    = content;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        CallCount++;
        LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        LastHeaders = request.Headers.NonValidated
            .Concat(request.Content?.Headers.NonValidated ?? default)
            .ToDictionary(h => h.Key, h => h.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
        var response = new HttpResponseMessage(_statusCode);
        if (_content is not null)
        {
            response.Content = new StringContent(_content, System.Text.Encoding.UTF8, "application/json");
        }

        return response;
    }
}
