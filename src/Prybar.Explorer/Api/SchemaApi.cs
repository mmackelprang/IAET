using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Prybar.Explorer.Api;

/// <summary>
/// Minimal API endpoints for schema inference.
/// </summary>
internal static class SchemaApi
{
    internal static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/sessions/{id:guid}/endpoints/{sig}/schema",
            async (Guid id, string sig, HttpContext context, RedactedCatalog catalog, CancellationToken ct) =>
            {
                var decoded = EndpointSignature.Read(context, sig, segment: 4);
                var schema = await catalog.InferSchemaAsync(id, decoded, ct).ConfigureAwait(false);
                return schema is null
                    ? Results.NotFound(new { message = "No response bodies found for this endpoint." })
                    : Results.Ok(schema);
            });
    }
}
