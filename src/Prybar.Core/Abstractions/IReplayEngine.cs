using Prybar.Core.Models;

namespace Prybar.Core.Abstractions;

public interface IReplayEngine
{
    Task<ReplayResult> ReplayAsync(CapturedRequest original, CancellationToken ct = default);
}
