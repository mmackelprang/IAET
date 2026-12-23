namespace Prybar.Crawler;

/// <summary>A page could not be loaded. That is normal for a link on a real page, so a crawl goes on without it.</summary>
public sealed class NavigationFailedException : Exception
{
    public NavigationFailedException() { }

    public NavigationFailedException(string message) : base(message) { }

    public NavigationFailedException(string message, Exception innerException) : base(message, innerException) { }
}
