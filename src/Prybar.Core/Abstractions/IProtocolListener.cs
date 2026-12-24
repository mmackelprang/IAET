using Prybar.Core.Models;

namespace Prybar.Core.Abstractions;

public interface IProtocolListener
{
    string ProtocolName { get; }
    StreamProtocol Protocol { get; }
    bool CanAttach(ICdpSession cdpSession);
    Task AttachAsync(ICdpSession cdpSession, IStreamCatalog catalog, CancellationToken ct = default);
    Task DetachAsync(CancellationToken ct = default);

    /// <summary>The streams seen so far. The capture session replaces their <see cref="CapturedStream.SessionId"/> with its own.</summary>
    IReadOnlyList<CapturedStream> GetPendingStreams();
}
