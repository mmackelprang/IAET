using Prybar.Core.Abstractions;
using Prybar.Core.Models;

namespace Prybar.Explorer;

/// <summary>Stands in for the capture database when there is none, so that nothing creates a database file.</summary>
internal sealed class EmptyCatalog : IEndpointCatalog, IStreamCatalog
{
    private const string ReadOnlyMessage = "No capture database is open.";

    public Task SaveSessionAsync(CaptureSessionInfo session, CancellationToken ct = default) => throw new InvalidOperationException(ReadOnlyMessage);

    public Task SaveRequestAsync(CapturedRequest request, CancellationToken ct = default) => throw new InvalidOperationException(ReadOnlyMessage);

    public Task SaveStreamAsync(CapturedStream stream, CancellationToken ct = default) => throw new InvalidOperationException(ReadOnlyMessage);

    public Task<IReadOnlyList<CaptureSessionInfo>> ListSessionsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CaptureSessionInfo>>([]);

    public Task<IReadOnlyList<CapturedRequest>> GetRequestsBySessionAsync(Guid sessionId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CapturedRequest>>([]);

    public Task<IReadOnlyList<EndpointGroup>> GetEndpointGroupsAsync(Guid sessionId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<EndpointGroup>>([]);

    public Task<IReadOnlyList<string>> GetResponseBodiesAsync(Guid sessionId, string normalizedSignature, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);

    public Task<CapturedRequest?> GetRequestByIdAsync(Guid requestId, CancellationToken ct = default) => Task.FromResult<CapturedRequest?>(null);

    public Task<IReadOnlyList<CapturedStream>> GetStreamsBySessionAsync(Guid sessionId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CapturedStream>>([]);

    public Task<CapturedStream?> GetStreamByIdAsync(Guid streamId, CancellationToken ct = default) => Task.FromResult<CapturedStream?>(null);
}
