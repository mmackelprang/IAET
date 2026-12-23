using Prybar.Core.Models;

namespace Prybar.Core.Abstractions;

public interface ICookieCollector
{
    Task<IReadOnlyList<CapturedCookie>> CollectAllAsync(CancellationToken ct = default);
    Task<CookieSnapshotInfo> TakeSnapshotAsync(string projectName, string source, CancellationToken ct = default);
}
