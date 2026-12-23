using System.Collections.Concurrent;
using System.Diagnostics;
using Prybar.Core.Models;
using Microsoft.Playwright;

namespace Prybar.Capture;

public sealed class CdpNetworkListener
{
    /// <summary>Requests that are not answered and read completely, by the object that Playwright uses in all their events.</summary>
    private readonly ConcurrentDictionary<IRequest, Stopwatch> _pending = new();
    private readonly ConcurrentQueue<CapturedRequest> _completed = new();
    private readonly ConcurrentQueue<string> _failures = new();
    private readonly Guid _sessionId;

    public CdpNetworkListener(Guid sessionId)
    {
        _sessionId = sessionId;
    }

    /// <summary>How many requests are not answered and read completely.</summary>
    public int PendingCount => _pending.Count;

    /// <summary>Responses that could not be recorded, one description each.</summary>
    public IReadOnlyList<string> Failures => [.. _failures];

    public void Attach(IPage page)
    {
        ArgumentNullException.ThrowIfNull(page);

        page.Request += (_, request) =>
        {
            if (IsXhrOrFetch(request))
                _pending[request] = Stopwatch.StartNew();
        };
        page.RequestFailed += (_, request) => _pending.TryRemove(request, out Stopwatch? _);
        page.Response += (_, response) => _ = HandleResponseAsync(response);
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
            if (!_pending.IsEmpty)
                quiet.Restart();
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    private async Task HandleResponseAsync(IResponse response)
    {
        var request = response.Request;
        if (!_pending.TryGetValue(request, out var stopwatch)) return;
        stopwatch.Stop();

        try
        {
            _completed.Enqueue(await ReadAsync(request, response, stopwatch.ElapsedMilliseconds).ConfigureAwait(false));
        }
#pragma warning disable CA1031 // One response that cannot be recorded must not cost the others; it is reported at the end.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _failures.Enqueue($"{request.Method} {request.Url}: {ex.Message}");
        }
        finally
        {
            _pending.TryRemove(request, out Stopwatch? _);
        }
    }

    private async Task<CapturedRequest> ReadAsync(IRequest request, IResponse response, long durationMs)
    {
        string? requestBody = null;
        try { requestBody = request.PostData; }
#pragma warning disable CA1031 // Intentionally catching all exceptions: some requests have no body and may throw unpredictably
        catch { /* some requests have no body */ }
#pragma warning restore CA1031

        string? responseBody = null;
        try { responseBody = await response.TextAsync().ConfigureAwait(false); }
#pragma warning disable CA1031 // Intentionally catching all exceptions: binary or failed responses may throw unpredictably
        catch { /* binary or failed */ }
#pragma warning restore CA1031

        return new CapturedRequest
        {
            Id = Guid.NewGuid(),
            SessionId = _sessionId,
            Timestamp = DateTimeOffset.UtcNow,
            HttpMethod = request.Method,
            Url = request.Url,
            RequestHeaders = RequestSanitizer.SanitizeHeaders(
                await ReadHeadersAsync(request.AllHeadersAsync, request.Headers).ConfigureAwait(false)),
            RequestBody = requestBody,
            ResponseStatus = response.Status,
            ResponseHeaders = RequestSanitizer.SanitizeHeaders(
                await ReadHeadersAsync(response.AllHeadersAsync, response.Headers).ConfigureAwait(false)),
            ResponseBody = responseBody,
            DurationMs = durationMs,
        };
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
}
