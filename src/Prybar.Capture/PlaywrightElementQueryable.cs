using Prybar.Crawler;
using Microsoft.Playwright;

namespace Prybar.Capture;

/// <summary>
/// Adapts a Playwright <see cref="IPage"/> to the <see cref="IElementQueryable"/>
/// contract used by the crawl engine.
/// </summary>
public sealed class PlaywrightElementQueryable : IElementQueryable
{
    private readonly IPage _page;

    public PlaywrightElementQueryable(IPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        _page = page;
    }

    public async Task<IReadOnlyList<ElementInfo>> QuerySelectorAllAsync(
        string selector, CancellationToken ct = default)
    {
        try
        {
            return await ReadElementsAsync(selector).ConfigureAwait(false);
        }
        catch (PlaywrightException ex)
        {
            throw new NavigationFailedException(
                $"{_page.Url} changed while it was being read, for example because it redirects: {ex.Message.Split('\n')[0].Trim()}", ex);
        }
    }

    private async Task<IReadOnlyList<ElementInfo>> ReadElementsAsync(string selector)
    {
        var handles = await _page.QuerySelectorAllAsync(selector).ConfigureAwait(false);
        var results = new List<ElementInfo>(handles.Count);

        foreach (var handle in handles)
        {
            var info = await _page.EvaluateAsync<ElementData>(
                @"(el) => ({
                    tagName: el.tagName.toLowerCase(),
                    text: (el.innerText || el.textContent || '').trim().substring(0, 200),
                    href: el.getAttribute('href'),
                    id: CSS.escape(el.getAttribute('id') || ''),
                    className: CSS.escape(el.classList[0] || '')
                })",
                handle).ConfigureAwait(false);

            var cssSelector = BuildSelector(info?.TagName ?? "unknown", info?.Id, info?.ClassName);

            results.Add(new ElementInfo(
                TagName: info?.TagName ?? "unknown",
                Selector: cssSelector,
                Text: string.IsNullOrWhiteSpace(info?.Text) ? null : info!.Text,
                Href: info?.Href));
        }

        return results;
    }

    private static string BuildSelector(string tagName, string? id, string? className)
    {
        if (!string.IsNullOrWhiteSpace(id))
            return $"#{id}";

        return string.IsNullOrWhiteSpace(className) ? tagName : $"{tagName}.{className}";
    }

    /// <summary>The JS evaluation result. Playwright needs a parameterless constructor and settable properties.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes",
        Justification = "Instantiated by JSON deserialization in EvaluateAsync<T>.")]
    private sealed class ElementData
    {
        public string? TagName { get; set; }
        public string? Text { get; set; }
        public string? Href { get; set; }
        public string? Id { get; set; }
        public string? ClassName { get; set; }
    }
}
