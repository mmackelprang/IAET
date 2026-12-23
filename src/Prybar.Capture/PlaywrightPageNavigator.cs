using Prybar.Crawler;
using Microsoft.Playwright;

namespace Prybar.Capture;

/// <summary>
/// Bridges a live Playwright <see cref="IPage"/> to the
/// <see cref="IPageNavigator"/> interface consumed by <see cref="CrawlEngine"/>.
/// </summary>
public sealed class PlaywrightPageNavigator : IPageNavigator
{
    private readonly IPage _page;

    public PlaywrightPageNavigator(IPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        _page = page;
    }

    /// <inheritdoc/>
    public string CurrentUrl => _page.Url;

    /// <inheritdoc/>
    public async Task<IElementQueryable> NavigateAsync(string url, CancellationToken ct = default)
    {
        await LoadAsync(url, WaitUntilState.NetworkIdle).ConfigureAwait(false);
        return new PlaywrightElementQueryable(_page);
    }

    internal async Task LoadAsync(string url, WaitUntilState until)
    {
        try
        {
            await _page.GotoAsync(url, new PageGotoOptions { WaitUntil = until }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            throw new NavigationFailedException($"Could not load {url}: {ex.Message.Split('\n')[0].Trim()}", ex);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> GetApiCallsSinceLastNavigationAsync(CancellationToken ct = default)
    {
        // API calls are captured separately by CdpNetworkListener.
        // Return an empty list so the crawl engine doesn't double-count.
        return Task.FromResult<IReadOnlyList<string>>([]);
    }

    /// <inheritdoc/>
    public async Task<string> ClickAndWaitAsync(string selector, CancellationToken ct = default)
    {
        try
        {
            await _page.ClickAsync(selector, new PageClickOptions { Timeout = 5000 }).ConfigureAwait(false);
            await _page.WaitForLoadStateAsync(LoadState.NetworkIdle,
                new PageWaitForLoadStateOptions { Timeout = 5000 }).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Hidden or covered elements cannot be clicked, and some clicks don't trigger navigation; both are expected.
        }
        catch (PlaywrightException ex)
        {
            throw new NavigationFailedException($"Could not click {selector}: {ex.Message.Split('\n')[0].Trim()}", ex);
        }

        return _page.Url;
    }
}
