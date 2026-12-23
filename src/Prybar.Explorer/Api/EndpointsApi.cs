using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Prybar.Explorer.Api;

/// <summary>
/// Minimal API endpoints for endpoint group and request browsing.
/// </summary>
internal static class EndpointsApi
{
    internal static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/sessions/{id:guid}/endpoints",
            async (Guid id, RedactedCatalog catalog, CancellationToken ct) =>
            {
                var groups = await catalog.GetEndpointGroupsAsync(id, ct).ConfigureAwait(false);
                return Results.Ok(groups);
            });

        app.MapGet("/api/sessions/{id:guid}/endpoints/{sig}/requests",
            async (Guid id, string sig, HttpContext context, RedactedCatalog catalog, CancellationToken ct) =>
            {
                var decoded = EndpointSignature.Read(context, sig, segment: 4);
                return Results.Ok(await catalog.GetRequestsAsync(id, decoded, ct).ConfigureAwait(false));
            });
    }
}
