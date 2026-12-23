using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Prybar.Explorer.Api;

/// <summary>
/// Minimal API endpoints for stream browsing.
/// </summary>
internal static class StreamsApi
{
    internal static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/sessions/{id:guid}/streams",
            async (Guid id, RedactedCatalog catalog, CancellationToken ct) =>
            {
                var streams = await catalog.GetStreamsAsync(id, ct).ConfigureAwait(false);
                return Results.Ok(streams);
            });
    }
}
