using System.Collections.Concurrent;
using System.Diagnostics;
using Iaet.Core.Models;
using Microsoft.Playwright;

namespace Iaet.Capture;

public sealed class CdpNetworkListener
{
    private readonly ConcurrentDictionary<string, PendingRequest> _pending = new();
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
    private readonly ConcurrentQueue<CapturedRequest> _completed = new();
    private readonly Guid _sessionId;
    private long _nextRequestId;

    public CdpNetworkListener(Guid sessionId)
    {
        _sessionId = sessionId;
    }

    public void Attach(IPage page)
    {
        ArgumentNullException.ThrowIfNull(page);

        page.Request += (_, request) =>
        {
            if (!IsXhrOrFetch(request)) return;
            var id = Interlocked.Increment(ref _nextRequestId);
            var key = $"{request.Method}:{request.Url}:{id}";
            _pending[key] = new PendingRequest(Stopwatch.StartNew(), request, key);
        };

        page.Response += (_, response) =>
        {
            var work = HandleResponseAsync(response);
            _inFlight.TryAdd(work, 0);
            // A failed one stays, so that WaitForResponsesAsync can report it.
            _ = work.ContinueWith(t => _inFlight.TryRemove(t, out byte _), CancellationToken.None, TaskContinuationOptions.NotOnFaulted, TaskScheduler.Default);
        };
    }

    /// <summary>
    /// Waits until requests under way are answered and read completely, but no longer than <paramref name="timeout"/>.
    /// The browser may report a request slightly after the page has loaded, so nothing under way has to last half a second.
    /// </summary>
    public async Task WaitForResponsesAsync(TimeSpan timeout)
    {
        var waited = Stopwatch.StartNew();
        var quiet = Stopwatch.StartNew();
        while (waited.Elapsed < timeout && quiet.ElapsedMilliseconds < 500)
        {
            if (!_pending.IsEmpty || _inFlight.Keys.Any(t => !t.IsCompleted))
                quiet.Restart();
            await Task.Delay(50).ConfigureAwait(false);
        }

        await Task.WhenAll(_inFlight.Keys.Where(t => t.IsFaulted)).ConfigureAwait(false);
    }

    private async Task HandleResponseAsync(IResponse response)
    {
        var prefix = $"{response.Request.Method}:{response.Request.Url}:";
        var matchKey = _pending.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(k => long.Parse(k[prefix.Length..], System.Globalization.CultureInfo.InvariantCulture))
            .FirstOrDefault();
        if (matchKey is null || !_pending.TryRemove(matchKey, out var pending)) return;
        pending.Stopwatch.Stop();

        string? requestBody = null;
        try { requestBody = response.Request.PostData; }
#pragma warning disable CA1031 // Intentionally catching all exceptions: some requests have no body and may throw unpredictably
        catch { /* some requests have no body */ }
#pragma warning restore CA1031

        string? responseBody = null;
        try { responseBody = await response.TextAsync().ConfigureAwait(false); }
#pragma warning disable CA1031 // Intentionally catching all exceptions: binary or failed responses may throw unpredictably
        catch { /* binary or failed */ }
#pragma warning restore CA1031

        var captured = new CapturedRequest
        {
            Id = Guid.NewGuid(),
            SessionId = _sessionId,
            Timestamp = DateTimeOffset.UtcNow,
            HttpMethod = response.Request.Method,
            Url = response.Request.Url,
            RequestHeaders = RequestSanitizer.SanitizeHeaders(
                await ReadHeadersAsync(response.Request.AllHeadersAsync, response.Request.Headers).ConfigureAwait(false)),
            RequestBody = requestBody,
            ResponseStatus = response.Status,
            ResponseHeaders = RequestSanitizer.SanitizeHeaders(
                await ReadHeadersAsync(response.AllHeadersAsync, response.Headers).ConfigureAwait(false)),
            ResponseBody = responseBody,
            DurationMs = pending.Stopwatch.ElapsedMilliseconds,
        };

        _completed.Enqueue(captured);
    }

    /// <summary>The complete headers need the browser; when it is already closed, those that came with the event have to do.</summary>
    private static async Task<Dictionary<string, string>> ReadHeadersAsync(Func<Task<Dictionary<string, string>>> readAll, Dictionary<string, string> known)
    {
        try { return await readAll().ConfigureAwait(false); }
        catch (PlaywrightException) { return known; }
    }

    public IReadOnlyList<CapturedRequest> DrainCaptured()
    {
        var result = new List<CapturedRequest>();
        while (_completed.TryDequeue(out var item))
            result.Add(item);
        return result;
    }

    private static bool IsXhrOrFetch(IRequest request) =>
        request.ResourceType is "xhr" or "fetch";

    private sealed record PendingRequest(Stopwatch Stopwatch, IRequest Request, string Key);
}
