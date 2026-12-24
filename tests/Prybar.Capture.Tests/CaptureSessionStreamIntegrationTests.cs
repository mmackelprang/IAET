using FluentAssertions;
using Prybar.Capture;
using Prybar.Capture.Listeners;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using NSubstitute;

namespace Prybar.Capture.Tests;

public sealed class CaptureSessionStreamIntegrationTests
{
    [Fact]
    public void Factory_Create_WithoutListeners_CreatesSession()
    {
        var factory = new PlaywrightCaptureSessionFactory();
        var options = new CaptureOptions
        {
            TargetApplication = "TestApp",
            Headless = true
        };

        var session = factory.Create(options);

        session.Should().NotBeNull();
        session.TargetApplication.Should().Be("TestApp");
    }

    [Fact]
    public void Factory_Create_WithNullListeners_CreatesSession()
    {
        var factory = new PlaywrightCaptureSessionFactory();
        var options = new CaptureOptions
        {
            TargetApplication = "TestApp",
            Headless = true
        };
        var catalog = Substitute.For<IStreamCatalog>();

        var session = factory.Create(options, catalog, null);

        session.Should().NotBeNull();
        session.TargetApplication.Should().Be("TestApp");
    }

    [Fact]
    public void Factory_Create_WithListeners_CreatesSession()
    {
        var factory = new PlaywrightCaptureSessionFactory();
        var options = new CaptureOptions
        {
            TargetApplication = "TestApp",
            Headless = true,
            Streams = new StreamCaptureOptions { Enabled = true }
        };
        var catalog = Substitute.For<IStreamCatalog>();
        var listener = Substitute.For<IProtocolListener>();

        var session = factory.Create(options, catalog, [listener]);

        session.Should().NotBeNull();
        session.TargetApplication.Should().Be("TestApp");
    }

    [Fact]
    public void Factory_Create_BackwardCompat_NoStreamArgs()
    {
        // The original 1-arg overload still works without any stream wiring.
        var factory = new PlaywrightCaptureSessionFactory();
        var options = new CaptureOptions
        {
            TargetApplication = "LegacyApp",
            Headless = true
        };

        var session = factory.Create(options);

        session.Should().BeOfType<PlaywrightCaptureSession>();
        session.IsRecording.Should().BeFalse();
    }

    /// <summary>The catalog refuses a stream of a session that it does not know, and a listener does not know its session.</summary>
    [Fact]
    public async Task Streams_of_all_listeners_are_saved_under_the_session_that_captured_them()
    {
        var streams = new StreamCaptureOptions { Enabled = true };
        var sse = new SseListener(streams);
        sse.HandleSseDetected(Guid.NewGuid(), "https://example.com/events", "text/event-stream");
        var webSocket = new WebSocketListener(streams);
        webSocket.HandleWebSocketCreated(Guid.NewGuid(), "1", "wss://example.com/ws");
        var saved = new List<CapturedStream>();
        var catalog = Substitute.For<IStreamCatalog>();
        await catalog.SaveStreamAsync(Arg.Do<CapturedStream>(saved.Add), Arg.Any<CancellationToken>());

        var session = new PlaywrightCaptureSession(new CaptureOptions { TargetApplication = "TestApp", Streams = streams }, catalog, [sse, webSocket]);
        await using (session.ConfigureAwait(true))
        {
            await session.StopAsync();
            await session.StopAsync();
        }

        saved.Select(s => s.Url).Should().Equal("https://example.com/events", "wss://example.com/ws");
        saved.Should().OnlyContain(s => s.SessionId == session.SessionId);
    }
}
