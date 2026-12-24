using Prybar.Capture.Cdp;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Microsoft.Playwright;

namespace Prybar.Capture;

public sealed class PlaywrightCaptureSession : ICaptureSession
{
    private readonly CaptureOptions _options;
    private readonly IStreamCatalog? _streamCatalog;
    private readonly IReadOnlyList<IProtocolListener> _listeners;
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private IPage? _page;
    private CdpNetworkListener? _listener;
    private PlaywrightCdpSession? _cdpSession;
    private bool _stopped;

    public Guid SessionId { get; } = Guid.NewGuid();
    public string TargetApplication => _options.TargetApplication;
    public bool IsRecording { get; private set; }
    public IReadOnlyList<string> Warnings { get; private set; } = [];

    public PlaywrightCaptureSession(CaptureOptions options,
        IStreamCatalog? streamCatalog = null,
        IReadOnlyList<IProtocolListener>? listeners = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _streamCatalog = streamCatalog;
        _listeners = listeners ?? [];
    }

    public async Task StartAsync(string url, CancellationToken ct = default)
    {
        _playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = _options.Headless,
            Args = [$"--profile-directory={_options.Profile}"]
        }).ConfigureAwait(false);

        _page = await _browser.NewPageAsync().ConfigureAwait(false);
        _listener = new CdpNetworkListener(SessionId);
        _listener.Attach(_page);

        if (_options.Streams.Enabled && _listeners.Count > 0 && _streamCatalog is not null)
        {
            _cdpSession = await PlaywrightCdpSession.CreateAsync(_page, ct).ConfigureAwait(false);
            foreach (var listener in _listeners)
            {
                if (listener.CanAttach(_cdpSession))
                {
                    await listener.AttachAsync(_cdpSession, _streamCatalog, ct).ConfigureAwait(false);
                }
            }
        }

        IsRecording = true;

        await new PlaywrightPageNavigator(_page).LoadAsync(url, WaitUntilState.Load).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        IsRecording = false;
        if (_stopped)
            return;
        _stopped = true;

        try
        {
            if (_options.Streams.Enabled && _streamCatalog is not null)
                await SaveStreamsAsync(_streamCatalog, ct).ConfigureAwait(false);
        }
        finally
        {
            // Also when a stream could not be saved: nobody else closes the browser.
            await CloseBrowserAsync().ConfigureAwait(false);
        }
    }

    private async Task SaveStreamsAsync(IStreamCatalog catalog, CancellationToken ct)
    {
        foreach (var listener in _listeners)
        {
            await listener.DetachAsync(ct).ConfigureAwait(false);
            foreach (var stream in listener.GetPendingStreams())
            {
                // A listener does not know the session, and the catalog refuses a stream of an unknown one.
                await catalog.SaveStreamAsync(stream with { SessionId = SessionId }, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task CloseBrowserAsync()
    {
        if (_cdpSession is not null)
        {
            await _cdpSession.DisposeAsync().ConfigureAwait(false);
        }

        if (_browser is not null)
        {
            try { await _browser.CloseAsync().ConfigureAwait(false); }
            catch (PlaywrightException) { /* browser may already be closed */ }
        }
        _playwright?.Dispose();
    }

    public async IAsyncEnumerable<CapturedRequest> GetCapturedRequestsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        if (_listener is null) yield break;
        await _listener.WaitForResponsesAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var unfinished = _listener.PendingCount;
        foreach (var request in _listener.DrainCaptured())
        {
            yield return request;
        }

        Warnings =
        [
            .. unfinished > 0 ? [$"{unfinished} request(s) had not finished when the recording stopped and are not in the catalog."] : Array.Empty<string>(),
            .. _listener.Failures.Select(f => $"Could not record {f}"),
        ];
    }

    public async ValueTask DisposeAsync()
    {
        if (IsRecording) await StopAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
