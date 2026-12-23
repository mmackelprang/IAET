using System.Diagnostics.CodeAnalysis;
using Prybar.Core.Models;

namespace Prybar.Crawler;

public sealed record InteractionResult(
    [property: SuppressMessage("Design", "CA1056:URI-like properties should not be strings",
        Justification = "URL stored as plain string for serialization compatibility.")]
    string? NavigatedTo,
    bool UrlChanged);

public sealed class PageInteractor
{
    private readonly IPageNavigator _navigator;

    public PageInteractor(IPageNavigator navigator)
    {
        ArgumentNullException.ThrowIfNull(navigator);
        _navigator = navigator;
    }

    public async Task<InteractionResult> InteractAsync(DiscoveredElement element, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(element);

        if (element.Href is not null)
        {
            var targetUrl = ResolveUrl(_navigator.CurrentUrl, element.Href);
            return new InteractionResult(targetUrl, targetUrl is not null);
        }

        var urlBefore = _navigator.CurrentUrl;
        var urlAfter = await _navigator.ClickAndWaitAsync(element.Selector, ct).ConfigureAwait(false);
        var navigated = !string.Equals(urlBefore, urlAfter, StringComparison.OrdinalIgnoreCase);
        return new InteractionResult(navigated ? urlAfter : null, navigated);
    }

    /// <summary>False for links such as mailto:, tel: and javascript:, which are not pages.</summary>
    private static bool IsPage(Uri uri) => uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;

    [SuppressMessage("Design", "CA1054:URI-like parameters should not be strings",
        Justification = "URL stored as plain string for serialization compatibility.")]
    private static string? ResolveUrl(string baseUrl, string href)
    {
        if (Uri.TryCreate(href, UriKind.Absolute, out var abs) && abs.Scheme != Uri.UriSchemeFile)
            return IsPage(abs) ? abs.ToString() : null;
        return Uri.TryCreate(new Uri(baseUrl), href, out var relative) ? relative.ToString() : null;
    }
}
