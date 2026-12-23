using Iaet.Core.Abstractions;
using Iaet.Core.Models;
using Iaet.Export;
using Microsoft.Extensions.DependencyInjection;
using Signature = Iaet.Core.Models.EndpointSignature;

namespace Iaet.Explorer;

/// <summary>
/// The captured data as the pages and the API show it: without credentials. They read the catalog through this class
/// only. Replay and schema inference use the real values, and only their results are redacted.
/// </summary>
public sealed class RedactedCatalog
{
    private readonly IEndpointCatalog _catalog;
    private readonly IStreamCatalog _streams;
    private readonly ISchemaInferrer _schemas;
    private readonly IServiceProvider _services;

    /// <summary>Kept for one request of the browser, because a page needs it several times.</summary>
    private (Guid Id, Session Session)? _last;

    private sealed record Session(TrafficRedactor Redactor, IReadOnlyList<CapturedRequest> Requests, IReadOnlyList<CapturedStream> Streams);

    /// <summary>Initializes a new instance of <see cref="RedactedCatalog"/>.</summary>
    public RedactedCatalog(IEndpointCatalog catalog, IStreamCatalog streams, ISchemaInferrer schemas, IServiceProvider services)
    {
        _catalog = catalog;
        _streams = streams;
        _schemas = schemas;
        _services = services;
    }

    /// <summary>Lists all sessions.</summary>
    public async Task<IReadOnlyList<CaptureSessionInfo>> ListSessionsAsync(CancellationToken ct)
    {
        var redactor = await CreateRedactorAsync(_services, ct).ConfigureAwait(false);
        return [.. (await _catalog.ListSessionsAsync(ct).ConfigureAwait(false)).Select(redactor.Redact)];
    }

    /// <summary>Lists the endpoints of a session.</summary>
    public async Task<IReadOnlyList<EndpointGroup>> GetEndpointGroupsAsync(Guid sessionId, CancellationToken ct)
    {
        var session = await LoadAsync(sessionId, ct).ConfigureAwait(false);
        return session.Redactor.Redact(await _catalog.GetEndpointGroupsAsync(sessionId, ct).ConfigureAwait(false));
    }

    /// <summary>Lists the requests of an endpoint.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="signature">The endpoint as <see cref="GetEndpointGroupsAsync"/> gives it.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<CapturedRequest>> GetRequestsAsync(Guid sessionId, string signature, CancellationToken ct)
    {
        var session = await LoadAsync(sessionId, ct).ConfigureAwait(false);
        return [.. session.Requests
            .Select(r => (Original: r, Redacted: session.Redactor.Redact(r)))
            .Where(r => Matches(r.Redacted, signature) || Matches(r.Original, signature))
            .Select(r => r.Redacted)];
    }

    /// <summary>Lists the streams of a session.</summary>
    public async Task<IReadOnlyList<CapturedStream>> GetStreamsAsync(Guid sessionId, CancellationToken ct)
    {
        var session = await LoadAsync(sessionId, ct).ConfigureAwait(false);
        return [.. session.Streams.Select(session.Redactor.Redact)];
    }

    /// <summary>Infers the schema of an endpoint, or returns null when it has no response bodies.</summary>
    public async Task<SchemaResult?> InferSchemaAsync(Guid sessionId, string signature, CancellationToken ct)
    {
        var session = await LoadAsync(sessionId, ct).ConfigureAwait(false);
        var groups = await _catalog.GetEndpointGroupsAsync(sessionId, ct).ConfigureAwait(false);
        var bodies = new List<string>();
        foreach (var original in groups
            .Where(g => session.Redactor.Redact(g.Signature).Normalized == signature)
            .Select(g => g.Signature.Normalized)
            .DefaultIfEmpty(signature))
        {
            bodies.AddRange(await _catalog.GetResponseBodiesAsync(sessionId, original, ct).ConfigureAwait(false));
        }
        return bodies.Count == 0 ? null : session.Redactor.Redact(await _schemas.InferAsync(bodies, ct).ConfigureAwait(false));
    }

    /// <summary>Redacts the result of a replay.</summary>
    public async Task<ReplayResult> RedactAsync(Guid sessionId, ReplayResult result, CancellationToken ct) =>
        (await LoadAsync(sessionId, ct).ConfigureAwait(false)).Redactor.Redact(result);

    /// <summary>Redacts a signature that came with the address of a page.</summary>
    public async Task<string> RedactSignatureAsync(Guid sessionId, string signature, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var redactor = (await LoadAsync(sessionId, ct).ConfigureAwait(false)).Redactor;
        return signature.Split(' ', 2) is [var method, var path]
            ? redactor.Redact(Signature.FromRequest(method, path)).Normalized
            : redactor.RedactText(signature);
    }

    /// <summary>A redactor that knows the stored secrets of all projects.</summary>
    internal static Task<TrafficRedactor> CreateRedactorAsync(IServiceProvider services, CancellationToken ct) =>
        TrafficRedactor.CreateAsync(services.GetService<ISecretsStore>(), services.GetService<IProjectStore>(), ct);

    private async Task<Session> LoadAsync(Guid sessionId, CancellationToken ct)
    {
        if (_last is var (id, last) && id == sessionId)
            return last;
        var requests = await _catalog.GetRequestsBySessionAsync(sessionId, ct).ConfigureAwait(false);
        var streams = await _streams.GetStreamsBySessionAsync(sessionId, ct).ConfigureAwait(false);
        var redactor = await CreateRedactorAsync(_services, ct).ConfigureAwait(false);
        var session = new Session(redactor.WithSecretsOf(requests, streams), requests, streams);
        _last = (sessionId, session);
        return session;
    }

    private static bool Matches(CapturedRequest request, string signature) =>
        signature.Split(' ', 2) is [var method, var path]
        && string.Equals(request.HttpMethod, method, StringComparison.OrdinalIgnoreCase)
        && PathNormalizer.NormalizePath(request.Url).Equals(path, StringComparison.OrdinalIgnoreCase);
}
