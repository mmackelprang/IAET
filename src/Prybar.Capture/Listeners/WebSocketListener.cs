using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;

namespace Prybar.Capture.Listeners;

public sealed class WebSocketListener : IProtocolListener
{
    private readonly StreamCaptureOptions _options;
    /// <summary>Playwright raises events on its own threads, also while the streams are being saved.</summary>
    private readonly Lock _gate = new();
    private readonly Dictionary<string, WebSocketState> _connections = [];
    private readonly List<IDisposable> _subscriptions = [];
    private Guid _sessionId;

    public WebSocketListener(StreamCaptureOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    public string ProtocolName => "WebSocket";

    public StreamProtocol Protocol => StreamProtocol.WebSocket;

    public bool CanAttach(ICdpSession cdpSession) => true;

    public async Task AttachAsync(ICdpSession cdpSession, IStreamCatalog catalog, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cdpSession);
        ArgumentNullException.ThrowIfNull(catalog);
        _sessionId = Guid.NewGuid();
        await cdpSession.SubscribeToDomainAsync("Network", ct).ConfigureAwait(false);

        _subscriptions.Add(cdpSession.OnEvent("Network.webSocketCreated", data =>
        {
            if (!data.TryGetProperty("requestId", out var reqIdEl)) return;
            var requestId = reqIdEl.GetString();
            if (requestId is null) return;
            var url = data.TryGetProperty("url", out var urlEl) ? urlEl.GetString() ?? string.Empty : string.Empty;
            HandleWebSocketCreated(_sessionId, requestId, url);
        }));

        _subscriptions.Add(cdpSession.OnEvent("Network.webSocketFrameReceived", data =>
        {
            string? requestId = null;
            string? payloadData = null;
            var opcode = 1;

            if (data.TryGetProperty("response", out var resp))
            {
                if (resp.TryGetProperty("requestId", out var rId)) requestId = rId.GetString();
                if (resp.TryGetProperty("payloadData", out var pd)) payloadData = pd.GetString();
                if (resp.TryGetProperty("opcode", out var op)) opcode = op.GetInt32();
            }

            if (requestId is null && data.TryGetProperty("requestId", out var rIdFallback))
                requestId = rIdFallback.GetString();
            if (payloadData is null && data.TryGetProperty("payloadData", out var pdFallback))
                payloadData = pdFallback.GetString();

            if (requestId is null || payloadData is null) return;
            HandleWebSocketFrameReceived(requestId, payloadData, opcode == 2);
        }));

        _subscriptions.Add(cdpSession.OnEvent("Network.webSocketFrameSent", data =>
        {
            string? requestId = null;
            string? payloadData = null;
            var opcode = 1;

            if (data.TryGetProperty("response", out var resp))
            {
                if (resp.TryGetProperty("requestId", out var rId)) requestId = rId.GetString();
                if (resp.TryGetProperty("payloadData", out var pd)) payloadData = pd.GetString();
                if (resp.TryGetProperty("opcode", out var op)) opcode = op.GetInt32();
            }

            if (requestId is null && data.TryGetProperty("requestId", out var rIdFallback))
                requestId = rIdFallback.GetString();
            if (payloadData is null && data.TryGetProperty("payloadData", out var pdFallback))
                payloadData = pdFallback.GetString();

            if (requestId is null || payloadData is null) return;
            HandleWebSocketFrameSent(requestId, payloadData, opcode == 2);
        }));

        _subscriptions.Add(cdpSession.OnEvent("Network.webSocketClosed", data =>
        {
            if (!data.TryGetProperty("requestId", out var reqIdEl)) return;
            var requestId = reqIdEl.GetString();
            if (requestId is null) return;
            HandleWebSocketClosed(requestId);
        }));
    }

    public Task DetachAsync(CancellationToken ct = default)
    {
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
        return Task.CompletedTask;
    }

    [SuppressMessage("Design", "CA1054:URI-like parameters should not be strings", Justification = "CDP delivers URLs as strings; callers should not need to construct Uri objects")]
    public void HandleWebSocketCreated(Guid sessionId, string requestId, string url)
    {
        var state = new WebSocketState(
            Id: Guid.NewGuid(),
            SessionId: sessionId,
            Url: url,
            StartedAt: DateTimeOffset.UtcNow,
            Frames: _options.CaptureSamples ? [] : null);
        lock (_gate)
            _connections[requestId] = state;
    }

    public void HandleWebSocketFrameReceived(string requestId, string payloadData, bool isBinary)
    {
        ArgumentNullException.ThrowIfNull(payloadData);
        RecordFrame(requestId, payloadData, isBinary, StreamFrameDirection.Received);
    }

    public void HandleWebSocketFrameSent(string requestId, string payloadData, bool isBinary)
    {
        ArgumentNullException.ThrowIfNull(payloadData);
        RecordFrame(requestId, payloadData, isBinary, StreamFrameDirection.Sent);
    }

    public void HandleWebSocketClosed(string requestId)
    {
        lock (_gate)
        {
            if (_connections.TryGetValue(requestId, out var state))
                _connections[requestId] = state with { EndedAt = DateTimeOffset.UtcNow };
        }
    }

    public IReadOnlyList<CapturedStream> GetPendingStreams()
    {
        lock (_gate)
            return _connections.Values.Select(Describe).ToList();
    }

    private static CapturedStream Describe(WebSocketState s) => new()
    {
        Id = s.Id,
        SessionId = s.SessionId,
        Protocol = StreamProtocol.WebSocket,
        Url = s.Url,
        StartedAt = s.StartedAt,
        EndedAt = s.EndedAt,
        Metadata = new StreamMetadata(new Dictionary<string, string>
        {
            ["frameCount"] = s.FrameCount.ToString(CultureInfo.InvariantCulture),
        }),
        // A copy, because messages go on arriving.
        Frames = s.Frames?.ToList(),
    };

    private void RecordFrame(string requestId, string payloadData, bool isBinary, StreamFrameDirection direction)
    {
        lock (_gate)
        {
            if (!_connections.TryGetValue(requestId, out var state))
                return;

            if (state.Frames is not null && state.FrameCount < _options.MaxFramesPerConnection)
            {
                var binary = isBinary ? Decode(payloadData) : null;
                state.Frames.Add(new StreamFrame
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    Direction = direction,
                    TextPayload = isBinary ? null : payloadData,
                    BinaryPayload = binary,
                    SizeBytes = binary?.Length ?? Encoding.UTF8.GetByteCount(payloadData),
                });
            }

            _connections[requestId] = state with { FrameCount = state.FrameCount + 1 };
        }
    }

    /// <summary>The browser reports a binary message as Base64. Anything else is kept as it came.</summary>
    private static byte[] Decode(string payload)
    {
        var bytes = new byte[payload.Length];
        return Convert.TryFromBase64String(payload, bytes, out var length) ? bytes[..length] : Encoding.UTF8.GetBytes(payload);
    }

    private sealed record WebSocketState(
        Guid Id,
        Guid SessionId,
        string Url,
        DateTimeOffset StartedAt,
        List<StreamFrame>? Frames)
    {
        public DateTimeOffset? EndedAt { get; init; }
        public int FrameCount { get; init; }
    }
}
