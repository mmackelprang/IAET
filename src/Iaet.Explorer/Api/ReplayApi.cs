using Iaet.Core.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Iaet.Explorer.Api;

/// <summary>
/// Minimal API endpoints for request replay.
/// </summary>
internal static class ReplayApi
{
    internal static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/replay/{requestId:guid}",
            async (Guid requestId, IEndpointCatalog catalog, RedactedCatalog redacted, IReplayEngine replayEngine, CancellationToken ct) =>
            {
                // Sent with the real values, or the server would refuse it.
                var request = await catalog.GetRequestByIdAsync(requestId, ct).ConfigureAwait(false);
                if (request is null)
                    return Results.NotFound(new { message = $"Request {requestId} not found." });

                try
                {
                    var result = await replayEngine.ReplayAsync(request, ct).ConfigureAwait(false);
                    return Results.Ok(await redacted.RedactAsync(request.SessionId, result, ct).ConfigureAwait(false));
                }
                catch (HttpRequestException)
                {
                    return Results.Json(new { message = "Replay failed: upstream request error." }, statusCode: 502);
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
                {
                    return Results.Json(new { message = "Rate limit exceeded. Try again later." }, statusCode: 429);
                }
                #pragma warning disable CA1031 // Catch general exception — API boundary must not leak unhandled exceptions
                catch
                {
                    return Results.Json(new { message = "Replay failed due to an internal error." }, statusCode: 500);
                }
                #pragma warning restore CA1031
            });
    }
}
