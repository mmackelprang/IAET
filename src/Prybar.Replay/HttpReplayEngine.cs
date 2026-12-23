using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Microsoft.Extensions.Logging;

namespace Prybar.Replay;

/// <summary>
/// Replays a <see cref="CapturedRequest"/> against its original URL, compares the live
/// response to the captured one, and returns a <see cref="ReplayResult"/> with any diffs.
/// </summary>
public sealed class HttpReplayEngine : IReplayEngine, IDisposable
{
    private static readonly HashSet<string> RedactedMarkers =
        new(StringComparer.OrdinalIgnoreCase) { "<REDACTED>" };

    /// <summary>Headers <see cref="HttpClient"/> only accepts on the content.</summary>
    private static readonly HashSet<string> ContentHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Allow", "Content-Disposition", "Content-Encoding", "Content-Language", "Content-Location",
        "Content-MD5", "Content-Range", "Content-Type", "Expires", "Last-Modified",
    };

    /// <summary>Describes how the captured message was framed. The new message has its own framing.</summary>
    private static readonly HashSet<string> SkippedHeaders =
        new(StringComparer.OrdinalIgnoreCase) { "Content-Length", "Transfer-Encoding" };

    // CA1848 / CA1873: use compile-time LoggerMessage delegates
    private static readonly Action<ILogger, string, Exception?> LogDryRun =
        LoggerMessage.Define<string>(LogLevel.Debug, new EventId(1, "DryRun"),
            "DryRun enabled — skipping HTTP call for {Url}");

    private static readonly Action<ILogger, string, Exception?> LogRateLimit =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(2, "RateLimit"),
            "Rate limit reached for {Url}");

    private static readonly Action<ILogger, string, string, int, long, int, Exception?> LogReplayed =
        LoggerMessage.Define<string, string, int, long, int>(LogLevel.Debug, new EventId(4, "Replayed"),
            "Replayed {Method} {Url} → {Status} in {Ms}ms with {DiffCount} diffs");

    private readonly HttpClient                _httpClient;
    private readonly ReplayOptions             _options;
    private readonly IReplayAuthProvider?      _authProvider;
    private readonly ILogger<HttpReplayEngine>? _logger;

    private readonly ReplayRateLimiter _rateLimiter;
    private readonly bool              _ownsRateLimiter;

    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of <see cref="HttpReplayEngine"/>.
    /// </summary>
    /// <param name="httpClient">The <see cref="HttpClient"/> used to send replayed requests.</param>
    /// <param name="options">Configuration options controlling rate limits, timeout, and dry-run mode.</param>
    /// <param name="authProvider">Optional provider that attaches auth credentials before each request.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="rateLimiter">The request budget to share. The engine creates its own when omitted.</param>
    public HttpReplayEngine(
        HttpClient                  httpClient,
        ReplayOptions               options,
        IReplayAuthProvider?        authProvider = null,
        ILogger<HttpReplayEngine>?  logger       = null,
        ReplayRateLimiter?          rateLimiter  = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);

        _httpClient   = httpClient;
        _options      = options;
        _authProvider = authProvider;
        _logger       = logger;

        _httpClient.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);

        _ownsRateLimiter = rateLimiter is null;
        _rateLimiter     = rateLimiter ?? new ReplayRateLimiter(options);
    }

    /// <inheritdoc />
    public async Task<ReplayResult> ReplayAsync(
        CapturedRequest original,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(original);

        if (_options.DryRun)
        {
            if (_logger is not null)
            {
                LogDryRun(_logger, original.Url, null);
            }

            return new ReplayResult(0, null, [], 0);
        }

        try
        {
            await _rateLimiter.AcquireAsync(ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            if (_logger is not null)
            {
                LogRateLimit(_logger, original.Url, ex);
            }

            throw;
        }

        // Build + send request
        using var request = BuildRequest(original);

        if (_authProvider is not null)
        {
            await _authProvider.ApplyAuthAsync(request, ct).ConfigureAwait(false);
        }

        var sw = Stopwatch.StartNew();
        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        sw.Stop();

        var responseBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            responseBody = null;
        }

        // Compare status
        var diffs        = new List<FieldDiff>();
        var actualStatus = (int)response.StatusCode;

        if (actualStatus != original.ResponseStatus)
        {
            diffs.Add(new FieldDiff(
                "$.status",
                original.ResponseStatus.ToString(CultureInfo.InvariantCulture),
                actualStatus.ToString(CultureInfo.InvariantCulture)));
        }

        // Compare body
        diffs.AddRange(JsonDiffer.Diff(original.ResponseBody, responseBody));

        if (_logger is not null)
        {
            LogReplayed(_logger, original.HttpMethod, original.Url, actualStatus,
                sw.ElapsedMilliseconds, diffs.Count, null);
        }

        return new ReplayResult(actualStatus, responseBody, diffs, sw.ElapsedMilliseconds);
    }

    private static HttpRequestMessage BuildRequest(CapturedRequest original)
    {
        var method  = new HttpMethod(original.HttpMethod);
        var request = new HttpRequestMessage(method, original.Url);

        // The content starts without headers so that the captured ones are sent exactly once.
        if (original.RequestBody is { Length: > 0 })
        {
            request.Content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(original.RequestBody));
        }

        foreach (var (key, value) in original.RequestHeaders)
        {
            if (RedactedMarkers.Contains(value) || SkippedHeaders.Contains(key))
            {
                continue;
            }

            if (ContentHeaders.Contains(key))
            {
                request.Content ??= new ByteArrayContent([]);
                request.Content.Headers.TryAddWithoutValidation(key, value);
            }
            else
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        // Without a captured type, assume JSON as the APIs this tool targets do
        if (original.RequestBody is { Length: > 0 } && !request.Content!.Headers.NonValidated.Contains("Content-Type"))
        {
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json", "utf-8");
        }

        return request;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsRateLimiter)
        {
            _rateLimiter.Dispose();
        }
    }
}
