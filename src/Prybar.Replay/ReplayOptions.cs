namespace Prybar.Replay;

/// <summary>
/// Configuration options for <see cref="HttpReplayEngine"/>.
/// </summary>
public sealed class ReplayOptions
{
    /// <summary>Maximum HTTP replays allowed per minute.</summary>
    public int RequestsPerMinute { get; set; } = 10;

    /// <summary>Maximum HTTP replays allowed per day.</summary>
    public int RequestsPerDay { get; set; } = 100;

    /// <summary>
    /// When <see langword="true"/> a request over the per-minute limit waits for the next minute
    /// instead of failing. The per-day limit always fails.
    /// </summary>
    public bool WaitForRateLimit { get; set; }

    /// <summary>Per-request timeout in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// When <see langword="true"/> the engine skips the actual HTTP call and returns an
    /// empty <see cref="Prybar.Core.Models.ReplayResult"/> with status 0.
    /// </summary>
    public bool DryRun { get; set; }
}
