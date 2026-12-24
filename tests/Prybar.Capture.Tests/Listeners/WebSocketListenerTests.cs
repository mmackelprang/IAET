using FluentAssertions;
using Prybar.Capture;
using Prybar.Capture.Listeners;
using Prybar.Core.Models;
using NSubstitute;
using Prybar.Core.Abstractions;

namespace Prybar.Capture.Tests.Listeners;

public class WebSocketListenerTests
{
    private static WebSocketListener CreateListener(bool captureSamples = true, int maxFrames = 1000)
    {
        var options = new StreamCaptureOptions
        {
            Enabled = true,
            CaptureSamples = captureSamples,
            MaxFramesPerConnection = maxFrames,
        };
        return new WebSocketListener(options);
    }

    [Fact]
    public void ProtocolName_IsWebSocket()
    {
        var listener = CreateListener();
        listener.ProtocolName.Should().Be("WebSocket");
    }

    [Fact]
    public void CanAttach_ReturnsTrue()
    {
        var listener = CreateListener();
        var session = Substitute.For<ICdpSession>();
        listener.CanAttach(session).Should().BeTrue();
    }

    [Fact]
    public void HandleWebSocketCreated_CreatesStream()
    {
        var listener = CreateListener();
        var sessionId = Guid.NewGuid();
        listener.HandleWebSocketCreated(sessionId, "req-1", "wss://example.com/ws");

        var streams = listener.GetPendingStreams();
        streams.Should().HaveCount(1);
        streams[0].Url.Should().Be("wss://example.com/ws");
        streams[0].Protocol.Should().Be(StreamProtocol.WebSocket);
        streams[0].SessionId.Should().Be(sessionId);
    }

    [Fact]
    public void HandleWebSocketFrameReceived_RecordsFrame_WhenCaptureSamplesEnabled()
    {
        var listener = CreateListener(captureSamples: true);
        var sessionId = Guid.NewGuid();
        listener.HandleWebSocketCreated(sessionId, "req-1", "wss://example.com/ws");
        listener.HandleWebSocketFrameReceived("req-1", "hello", isBinary: false);

        var streams = listener.GetPendingStreams();
        var frames = streams[0].Frames;
        frames.Should().HaveCount(1);
        frames![0].TextPayload.Should().Be("hello");
        frames[0].Direction.Should().Be(StreamFrameDirection.Received);
    }

    [Fact]
    public void HandleWebSocketFrameReceived_RespectsMaxFrames()
    {
        var listener = CreateListener(captureSamples: true, maxFrames: 2);
        var sessionId = Guid.NewGuid();
        listener.HandleWebSocketCreated(sessionId, "req-1", "wss://example.com/ws");
        listener.HandleWebSocketFrameReceived("req-1", "frame1", isBinary: false);
        listener.HandleWebSocketFrameReceived("req-1", "frame2", isBinary: false);
        listener.HandleWebSocketFrameReceived("req-1", "frame3", isBinary: false);

        var streams = listener.GetPendingStreams();
        // Only 2 frames stored, but frameCount should be 3
        streams[0].Frames.Should().NotBeNull().And.HaveCount(2);
        streams[0].Metadata.Properties["frameCount"].Should().Be("3");
    }

    [Fact]
    public void HandleWebSocketFrameReceived_MetadataOnly_WhenCaptureSamplesDisabled()
    {
        var listener = CreateListener(captureSamples: false);
        var sessionId = Guid.NewGuid();
        listener.HandleWebSocketCreated(sessionId, "req-1", "wss://example.com/ws");
        listener.HandleWebSocketFrameReceived("req-1", "hello", isBinary: false);
        listener.HandleWebSocketFrameSent("req-1", "world", isBinary: false);

        var streams = listener.GetPendingStreams();
        streams[0].Frames.Should().BeNull();
        streams[0].Metadata.Properties["frameCount"].Should().Be("2");
    }

    /// <summary>Messages go on arriving while the streams are saved, and a list that changes meanwhile ends the capture.</summary>
    [Fact]
    public void Messages_that_arrive_while_streams_are_saved_do_not_change_them()
    {
        var listener = CreateListener();
        listener.HandleWebSocketCreated(Guid.NewGuid(), "1", "wss://example.com/ws");
        listener.HandleWebSocketFrameReceived("1", "before", isBinary: false);

        var frames = listener.GetPendingStreams()[0].Frames!;
        foreach (var _ in frames)
            listener.HandleWebSocketFrameReceived("1", "after", isBinary: false);

        frames.Select(f => f.TextPayload).Should().Equal("before");
        listener.GetPendingStreams()[0].Frames.Should().HaveCount(2);
    }

    [Fact]
    public async Task No_message_is_lost_when_several_arrive_at_once()
    {
        var listener = CreateListener(maxFrames: 10_000);
        listener.HandleWebSocketCreated(Guid.NewGuid(), "1", "wss://example.com/ws");

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 1000; i++)
                listener.HandleWebSocketFrameSent("1", "x", isBinary: false);
        })));

        var stream = listener.GetPendingStreams()[0];
        stream.Frames.Should().HaveCount(4000);
        stream.Metadata.Properties["frameCount"].Should().Be("4000");
    }

    /// <summary>The browser reports a binary message as Base64.</summary>
    [Fact]
    public void A_binary_message_is_stored_as_its_own_bytes()
    {
        var listener = CreateListener();
        listener.HandleWebSocketCreated(Guid.NewGuid(), "1", "wss://example.com/ws");
        listener.HandleWebSocketFrameReceived("1", "AAH/", isBinary: true);

        var frame = listener.GetPendingStreams()[0].Frames!.Single();
        frame.BinaryPayload.Should().Equal(0, 1, 255);
        frame.SizeBytes.Should().Be(3);
        frame.TextPayload.Should().BeNull();
    }

    [Fact]
    public void HandleWebSocketClosed_SetsEndedAt()
    {
        var listener = CreateListener();
        var sessionId = Guid.NewGuid();
        listener.HandleWebSocketCreated(sessionId, "req-1", "wss://example.com/ws");
        listener.HandleWebSocketClosed("req-1");

        var streams = listener.GetPendingStreams();
        streams[0].EndedAt.Should().NotBeNull();
    }
}
