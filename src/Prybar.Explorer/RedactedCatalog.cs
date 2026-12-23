using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Export;
using Prybar.Replay;
using Microsoft.Extensions.DependencyInjection;
using Signature = Prybar.Core.Models.EndpointSignature;

namespace Prybar.Explorer;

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
    private readonly LearnedSecrets _learned;

    /// <summary>Kept for one request of the browser, because a page needs it several times.</summary>
    private (Guid Id, Session Session)? _last;

    private sealed record Session(TrafficRedactor Redactor, IReadOnlyList<CapturedRequest> Requests, IReadOnlyList<CapturedStream> Streams);

    /// <summary>Initializes a new instance of <see cref="RedactedCatalog"/>.</summary>
    public RedactedCatalog(IEndpointCatalog catalog, IStreamCatalog streams, ISchemaInferrer schemas, IServiceProvider services, LearnedSecrets learned)
    {
        _catalog = catalog;
        _streams = streams;
        _schemas = schemas;
        _services = services;
        _learned = learned;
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
        return [.. session.Redactor.RedactEndpoints(await _catalog.GetEndpointGroupsAsync(sessionId, ct).ConfigureAwait(false), session.Requests).Select(e => e.Group)];
    }

    /// <summary>Lists the requests of an endpoint.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="signature">The endpoint as <see cref="GetEndpointGroupsAsync"/> gives it.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<CapturedRequest>> GetRequestsAsync(Guid sessionId, string signature, CancellationToken ct)
    {
        var session = await LoadAsync(sessionId, ct).ConfigureAwait(false);
        return [.. session.Requests
            .Where(r => Matches(r, r.Url, signature) || Matches(r, session.Redactor.RedactUrl(r.Url), signature))
            .Select(session.Redactor.Redact)];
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
        var endpoint = session.Redactor.RedactEndpoints(groups, session.Requests).FirstOrDefault(e => e.Signature == signature);
        List<string> bodies = [.. (endpoint?.Observed ?? []).Select(r => r.ResponseBody).OfType<string>().Where(b => b.Length > 0)];
        if (bodies.Count == 0)
        {
            foreach (var original in endpoint?.Originals ?? [signature])
                bodies.AddRange(await _catalog.GetResponseBodiesAsync(sessionId, original, ct).ConfigureAwait(false));
        }
        return bodies.Count == 0 ? null : session.Redactor.Redact(await _schemas.InferAsync(bodies, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Redacts the result of a replay. The differences are looked for in the two redacted bodies, because a difference
    /// alone does not show what is around it. A change that this hides is still listed, without its values.
    /// </summary>
    public async Task<ReplayResult> RedactAsync(CapturedRequest original, ReplayResult result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(result);
        var redactor = (await LoadAsync(original.SessionId, ct).ConfigureAwait(false)).Redactor;
        var type = original.ResponseHeaders.FirstOrDefault(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value;
        var body = redactor.RedactBody(result.ResponseBody, type);

        var bodyDiffs = JsonDiffer.Diff(original.ResponseBody, result.ResponseBody);
        var shown = JsonDiffer.Diff(redactor.RedactBody(original.ResponseBody, type), body);
        var paths = shown.Select(d => d.Path).ToHashSet(StringComparer.Ordinal);
        var hidden = bodyDiffs
            .Select(d => new FieldDiff(redactor.RedactFieldPath(d.Path), d.Expected is null ? null : Hidden, d.Actual is null ? null : Hidden))
            .Where(d => paths.Add(d.Path));
        // The engine puts the status before the differences of the body.
        return result with { ResponseBody = body, Diffs = [.. result.Diffs.SkipLast(bodyDiffs.Count), .. shown, .. hidden] };
    }

    private const string Hidden = "[REDACTED] (changed)";

    /// <summary>Redacts a signature that came with the address of a page.</summary>
    public async Task<string> RedactSignatureAsync(Guid sessionId, string signature, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var redactor = (await LoadAsync(sessionId, ct).ConfigureAwait(false)).Redactor;
        return signature.Split(' ', 2) is [var method, var path]
            ? Signature.FromRequest(method, redactor.RedactUrl(path)).Normalized
            : redactor.RedactText(signature);
    }

    /// <summary>A redactor that knows the stored secrets of all projects.</summary>
    internal static Task<TrafficRedactor> CreateRedactorAsync(IServiceProvider services, CancellationToken ct) =>
        TrafficRedactor.CreateAsync(services.GetService<ISecretsStore>(), services.GetService<IProjectStore>(), ct);

    /// <summary>
    /// A redactor for files of a project, which do not say which session they are from: it knows the stored secrets, and
    /// those that were found in any session. Finding them takes seconds for a large catalog, so the result is kept until
    /// a session gets more requests.
    /// </summary>
    public async Task<TrafficRedactor> CreateForFilesAsync(CancellationToken ct)
    {
        var sessions = await _catalog.ListSessionsAsync(ct).ConfigureAwait(false);
        var state = string.Join(';', sessions.Select(s => $"{s.Id}:{s.CapturedRequestCount}:{s.StoppedAt:O}"));
        if (_learned.Redactor is not { } learned || _learned.State != state)
        {
            learned = await new TrafficRedactor().WithSecretsOfAsync(_catalog, _streams, ct).ConfigureAwait(false);
            _learned.Set(state, learned);
        }
        return learned.WithStoredSecretsOf(await CreateRedactorAsync(_services, ct).ConfigureAwait(false));
    }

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

    private static bool Matches(CapturedRequest request, string url, string signature) =>
        signature.Split(' ', 2) is [var method, var path]
        && string.Equals(request.HttpMethod, method, StringComparison.OrdinalIgnoreCase)
        && PathNormalizer.NormalizePath(url).Equals(path, StringComparison.OrdinalIgnoreCase);
}
