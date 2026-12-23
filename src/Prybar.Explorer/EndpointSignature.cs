using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Prybar.Explorer;

/// <summary>
/// Reads an endpoint signature such as <c>GET /files/a%2Fb</c> from the request path. The web server decodes a path
/// but leaves <c>%2F</c> as it is, so its value cannot be told apart from a signature that itself holds <c>%2F</c>.
/// The path as it was sent is decoded here, exactly once.
/// </summary>
internal static class EndpointSignature
{
    /// <param name="context">The request.</param>
    /// <param name="routeValue">The value from routing, used when the raw path is not available.</param>
    /// <param name="segment">The position of the signature in the path, counted from 0.</param>
    public static string Read(HttpContext context, string routeValue, int segment)
    {
        var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (target is ['/', ..])
        {
            var segments = target.Split('?', 2)[0][1..].Split('/');
            if (segments.Length > segment)
                return Uri.UnescapeDataString(segments[segment]);
        }
        return Uri.UnescapeDataString(routeValue);
    }
}
