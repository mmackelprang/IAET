using Prybar.Core.Models;

namespace Prybar.Core.Abstractions;

public interface IStreamCatalog
{
    Task SaveStreamAsync(CapturedStream stream, CancellationToken ct = default);
    Task<IReadOnlyList<CapturedStream>> GetStreamsBySessionAsync(Guid sessionId, CancellationToken ct = default);
    Task<CapturedStream?> GetStreamByIdAsync(Guid streamId, CancellationToken ct = default);
}
