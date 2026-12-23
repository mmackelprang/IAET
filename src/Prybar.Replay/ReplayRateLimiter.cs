using System.Threading.RateLimiting;

namespace Prybar.Replay;

/// <summary>
/// The per-minute and per-day budget for replayed requests. Shared by every <see cref="HttpReplayEngine"/>
/// in a process and by the retry policy, so that every request that is sent counts.
/// </summary>
public sealed class ReplayRateLimiter : IDisposable
{
    private readonly FixedWindowRateLimiter _minuteLimiter;
    private readonly FixedWindowRateLimiter _dayLimiter;

    /// <summary>Creates a limiter with the limits in <paramref name="options"/>.</summary>
    public ReplayRateLimiter(ReplayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _minuteLimiter = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit          = options.RequestsPerMinute,
            Window               = TimeSpan.FromMinutes(1),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit           = options.WaitForRateLimit ? int.MaxValue : 0,
        });

        _dayLimiter = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit          = options.RequestsPerDay,
            Window               = TimeSpan.FromDays(1),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit           = 0,
        });
    }

    /// <summary>
    /// Takes one request from both budgets, waiting for the next minute when
    /// <see cref="ReplayOptions.WaitForRateLimit"/> is set.
    /// </summary>
    /// <exception cref="InvalidOperationException">A budget is used up.</exception>
    internal async Task AcquireAsync(CancellationToken ct)
    {
        // Check the day first: there is no point in waiting a minute for a request that cannot be sent
        if (IsDayExhausted)
        {
            throw new InvalidOperationException("Per-day rate limit exceeded.");
        }

        using var minuteLease = await _minuteLimiter.AcquireAsync(1, ct).ConfigureAwait(false);
        if (!minuteLease.IsAcquired)
        {
            throw new InvalidOperationException("Per-minute rate limit exceeded.");
        }

        using var dayLease = await _dayLimiter.AcquireAsync(1, ct).ConfigureAwait(false);
        if (!dayLease.IsAcquired)
        {
            throw new InvalidOperationException("Per-day rate limit exceeded.");
        }
    }

    /// <summary>Takes one request from both budgets if that is possible right now.</summary>
    internal bool TryAcquire()
    {
        if (IsDayExhausted)
        {
            return false;
        }

        using var minuteLease = _minuteLimiter.AttemptAcquire();
        if (!minuteLease.IsAcquired)
        {
            return false;
        }

        using var dayLease = _dayLimiter.AttemptAcquire();
        return dayLease.IsAcquired;
    }

    private bool IsDayExhausted => _dayLimiter.GetStatistics()?.CurrentAvailablePermits == 0;

    /// <inheritdoc />
    public void Dispose()
    {
        _minuteLimiter.Dispose();
        _dayLimiter.Dispose();
    }
}
