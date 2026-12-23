using System.CommandLine;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Prybar.Catalog;
using Prybar.Catalog.Entities;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Commands;

/// <summary>
/// Implements <c>prybar import</c>: reads a <c>.prybar.json</c> file into the catalog, or starts
/// an HTTP listener that accepts POSTed <c>.prybar.json</c> payloads from the browser extensions.
/// </summary>
internal static class ImportCommand
{
    // ---- JSON options shared across all deserialization ----

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition      = JsonIgnoreCondition.WhenWritingNull,
    };

    // ---- Command factory ----

    internal static Command Create(IServiceProvider services)
    {
        var importCmd = new Command("import", "Import a .prybar.json file into the catalog, or listen for POST uploads");

        var fileOption    = new Option<FileInfo?>("--file")    { Description = "Path to a .prybar.json file to import" };
        var projectOption = new Option<string?>("--project")  { Description = "Archive capture with this project (compressed)" };
        var listenOption = new Option<bool>("--listen")       { Description = "Start an HTTP server that accepts POST of .prybar.json" };
        var portOption   = new Option<int>("--port")          { Description = "Port for the HTTP listener (default: 7474)", DefaultValueFactory = _ => 7474 };

        importCmd.Add(fileOption);
        importCmd.Add(projectOption);
        importCmd.Add(listenOption);
        importCmd.Add(portOption);

        importCmd.SetAction(async (parseResult) =>
        {
            var file    = parseResult.GetValue(fileOption);
            var project = parseResult.GetValue(projectOption);
            var listen  = parseResult.GetValue(listenOption);
            var port    = parseResult.GetValue(portOption);

            if (file is not null && listen)
                throw new CliException("--file and --listen cannot be combined. Use one or the other.");

            if (file is not null)
            {
                await HandleFileImport(file, services).ConfigureAwait(false);

                // Archive capture with project if specified
                if (project is not null)
                {
                    await ArchiveCaptureAsync(file, project, services).ConfigureAwait(false);

                    using var refreshScope = services.CreateScope();
                    var projectStore = refreshScope.ServiceProvider.GetRequiredService<IProjectStore>();
                    await projectStore.RefreshStatusAsync(project).ConfigureAwait(false);
                }
                return;
            }

            if (listen)
            {
                await HandleListenMode(port, services).ConfigureAwait(false);
                return;
            }

            throw new CliException("Specify --file <path> or --listen.");
        });

        return importCmd;
    }

    // ---- File import ----

    private static async Task HandleFileImport(FileInfo file, IServiceProvider services)
    {
        if (!file.Exists)
            throw new CliException($"File not found: {file.FullName}");

        await Console.Out.WriteLineAsync($"Importing {file.FullName}...").ConfigureAwait(false);

        var prybarFile = await JsonFile.ReadAsync<PrybarFileDto>(file.FullName, JsonOptions).ConfigureAwait(false);
        if (prybarFile?.Session is null)
            throw new CliException($"{file.FullName} is not a .prybar.json capture: it has no session.");

        var counts = await PersistAsync(prybarFile, services).ConfigureAwait(false);
        await Console.Out.WriteLineAsync($"Imported session '{prybarFile.Session.Name}': {counts}.").ConfigureAwait(false);
    }

    // ---- Listen mode ----

    private static async Task HandleListenMode(int port, IServiceProvider services)
    {
        var prefix = $"http://localhost:{port.ToString(CultureInfo.InvariantCulture)}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        await Console.Out.WriteLineAsync($"Prybar import listener started at {prefix}").ConfigureAwait(false);
        await Console.Out.WriteLineAsync($"POST .prybar.json payloads to this address from the browser extension.").ConfigureAwait(false);
        await Console.Out.WriteLineAsync($"Press Ctrl+C to stop.").ConfigureAwait(false);

        using var cts = new CancellationTokenSource();

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        while (!cts.IsCancellationRequested)
        {
            HttpListenerContext? ctx = null;
            try
            {
                ctx = await listener.GetContextAsync().WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            // Handle in background so we can keep accepting
            _ = Task.Run(() => HandleHttpContextAsync(ctx, services), cts.Token);
        }

        listener.Stop();
        await Console.Out.WriteLineAsync($"Listener stopped.").ConfigureAwait(false);
    }

    private static async Task HandleHttpContextAsync(HttpListenerContext ctx, IServiceProvider services)
    {
        var req = ctx.Request;
        var res = ctx.Response;

        // CORS pre-flight (extension may be cross-origin)
        res.AddHeader("Access-Control-Allow-Origin", "*");
        res.AddHeader("Access-Control-Allow-Methods", "POST, OPTIONS");
        res.AddHeader("Access-Control-Allow-Headers", "Content-Type");

        if (req.HttpMethod.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            res.StatusCode = 204;
            res.Close();
            return;
        }

        if (!req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonResponse(res, 405, new { error = "Method Not Allowed" }).ConfigureAwait(false);
            return;
        }

        var (statusCode, body) = await ImportPayloadAsync(req.InputStream, services).ConfigureAwait(false);
        await WriteJsonResponse(res, statusCode, body).ConfigureAwait(false);
    }

    /// <summary>Imports one uploaded payload and returns what to answer.</summary>
    internal static async Task<(int StatusCode, object Body)> ImportPayloadAsync(Stream payload, IServiceProvider services)
    {
        PrybarFileDto? prybarFile;
        try
        {
            prybarFile = await JsonSerializer.DeserializeAsync<PrybarFileDto>(payload, JsonOptions)
                       .ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            return (400, new { error = $"Invalid JSON: {ex.Message}" });
        }

        if (prybarFile?.Session is null)
            return (400, new { error = "Missing session object" });

        // Uploads arrive in parallel. One at a time, so that the same capture sent twice is not stored twice.
        await ImportLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var counts = await PersistAsync(prybarFile, services).ConfigureAwait(false);
            var sessionName = prybarFile.Session.Name ?? "unknown";
            await Console.Out.WriteLineAsync($"[{DateTimeOffset.UtcNow:HH:mm:ss}] Imported '{sessionName}': {counts}").ConfigureAwait(false);
            return (200, new { ok = true, requestCount = counts.NewRequests + counts.KnownRequests, newRequestCount = counts.NewRequests, differingRequestCount = counts.DifferingRequests, sessionName });
        }
#pragma warning disable CA1031 // Without an answer the sender would wait forever, and the listener has to go on.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            await Console.Error.WriteLineAsync($"Import error: {ex}").ConfigureAwait(false);
            return (500, new { error = ex.Message });
        }
        finally
        {
            ImportLock.Release();
        }
    }

    private static async Task WriteJsonResponse(HttpListenerResponse res, int statusCode, object body)
    {
        res.StatusCode = statusCode;
        res.ContentType = "application/json";
        var json = JsonSerializer.Serialize(body, JsonOptions);
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        res.Close();
    }

    // ---- Persistence ----

    private static readonly SemaphoreSlim ImportLock = new(1, 1);

    /// <summary>What an import added, and what the catalog already had.</summary>
    private sealed record ImportCounts(
        int NewRequests, int KnownRequests, int DifferingRequests, int NewStreams, int KnownStreams, int DifferingStreams, bool SessionDiffers)
    {
        public override string ToString() =>
            $"{NewRequests} new requests, {KnownRequests} already in the catalog{Differing(DifferingRequests)}; "
            + $"{NewStreams} new streams, {KnownStreams} already in the catalog{Differing(DifferingStreams)}"
            + (SessionDiffers ? "; the session details differ from the stored version and were not updated" : string.Empty);

        private static string Differing(int count) =>
            count == 0 ? string.Empty : $" ({count} differ from the stored version and were not updated)";
    }

    /// <summary>
    /// True when the file has something else than the catalog for a record with the same id. Fields that the file does
    /// not have were filled in at the first import and do not count.
    /// </summary>
    private static bool Differs(RequestDto r, CapturedRequestEntity stored) =>
        (r.HttpMethod ?? "GET") != stored.HttpMethod
        || (r.Url ?? string.Empty) != stored.Url
        || r.RequestBody != stored.RequestBody
        || r.ResponseStatus != stored.ResponseStatus
        || r.ResponseBody != stored.ResponseBody
        || r.DurationMs != stored.DurationMs
        || r.Tag != stored.Tag
        || Differs(r.Timestamp, stored.Timestamp)
        || Differs(r.RequestHeaders, stored.RequestHeaders)
        || Differs(r.ResponseHeaders, stored.ResponseHeaders);

    private static bool Differs(CapturedStream s, bool hasStart, CapturedStream stored) =>
        s.Protocol != stored.Protocol
        || s.Url != stored.Url
        || (hasStart && s.StartedAt != stored.StartedAt)
        || s.EndedAt != stored.EndedAt
        || s.SamplePayloadPath != stored.SamplePayloadPath
        || s.Tag != stored.Tag
        || !SameJson(s.Metadata.Properties, stored.Metadata.Properties)
        // A frame without a time gets the time of its import, so the times are left out.
        || !JsonNode.DeepEquals(FrameContents(s), FrameContents(stored));

    private static bool Differs(SessionDto s, CaptureSessionEntity stored) =>
        (s.Name ?? stored.Name) != stored.Name
        || (s.TargetApplication ?? stored.TargetApplication) != stored.TargetApplication
        || (s.Profile ?? stored.Profile) != stored.Profile
        || Differs(s.StartedAt, stored.StartedAt)
        || Differs(s.StoppedAt, stored.StoppedAt);

    private static bool Differs(string? text, DateTimeOffset? stored) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) && time != stored;

    private static bool Differs(Dictionary<string, string>? headers, string? stored) =>
        !JsonNode.DeepEquals(JsonSerializer.SerializeToNode(headers ?? []), JsonNode.Parse(stored ?? "{}"));

    private static JsonNode? FrameContents(CapturedStream s) =>
        JsonSerializer.SerializeToNode(s.Frames?.Select(f => new { f.Direction, f.TextPayload, f.BinaryPayload, f.SizeBytes }));

    private static bool SameJson<T>(T a, T b) =>
        JsonNode.DeepEquals(JsonSerializer.SerializeToNode(a), JsonSerializer.SerializeToNode(b));

    /// <summary>
    /// The id from the file. A missing or malformed one is derived from the whole content, so that importing the same
    /// file again finds the same record. <paramref name="derived"/> has the ids derived so far: a record that a file
    /// has twice was captured twice, and counts as two.
    /// </summary>
    private static Guid IdOrDerived<T>(string? id, Guid parent, T content, HashSet<Guid> derived)
    {
        if (Guid.TryParse(id, out var parsed))
            return parsed;

        for (var occurrence = 0; ; occurrence++)
        {
            var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { parent, occurrence, content }));
            var result = new Guid(hash.AsSpan(0, 16));
            if (derived.Add(result))
                return result;
        }
    }

    private static async Task<ImportCounts> PersistAsync(
        PrybarFileDto prybarFile, IServiceProvider services)
    {
        using var scope   = services.CreateScope();
        var db            = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        await db.Database.MigrateAsync().ConfigureAwait(false);

        var catalog       = scope.ServiceProvider.GetRequiredService<IEndpointCatalog>();
        var streamCatalog = scope.ServiceProvider.GetRequiredService<IStreamCatalog>();

        // Persist session
        var sessionDto = prybarFile.Session ?? throw new InvalidOperationException("Missing session object in .prybar.json");
        var sessionId  = IdOrDerived(sessionDto.Id, Guid.Empty, new { prybarFile.Session, prybarFile.Requests, prybarFile.Streams }, []);
        var derived    = new HashSet<Guid>();

        // Check if session already exists; skip if so
        var storedSession = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId).ConfigureAwait(false);
        if (storedSession is null)
        {
            await catalog.SaveSessionAsync(new CaptureSessionInfo
            {
                Id                 = sessionId,
                Name               = sessionDto.Name ?? "imported",
                TargetApplication  = sessionDto.TargetApplication ?? "unknown",
                Profile            = sessionDto.Profile ?? "default",
                StartedAt          = DateTimeOffset.TryParse(sessionDto.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var sa) ? sa : DateTimeOffset.UtcNow,
                StoppedAt          = DateTimeOffset.TryParse(sessionDto.StoppedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var sto) ? sto : null,
            }).ConfigureAwait(false);
        }

        // Persist requests
        int newRequests = 0, knownRequests = 0, differingRequests = 0, newStreams = 0, knownStreams = 0, differingStreams = 0;
        foreach (var r in prybarFile.Requests ?? [])
        {
            var reqId = IdOrDerived(r.Id, sessionId, r, derived);
            var stored = await db.Requests.AsNoTracking().FirstOrDefaultAsync(known => known.Id == reqId).ConfigureAwait(false);
            if (stored is not null)
            {
                knownRequests++;
                if (Differs(r, stored))
                    differingRequests++;
                continue;
            }

            await catalog.SaveRequestAsync(new CapturedRequest
            {
                Id              = reqId,
                SessionId       = sessionId,
                Timestamp       = DateTimeOffset.TryParse(r.Timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts) ? ts : DateTimeOffset.UtcNow,
                HttpMethod      = r.HttpMethod ?? "GET",
                Url             = r.Url        ?? string.Empty,
                RequestHeaders  = r.RequestHeaders  ?? new Dictionary<string, string>(),
                RequestBody     = r.RequestBody,
                ResponseStatus  = r.ResponseStatus,
                ResponseHeaders = r.ResponseHeaders ?? new Dictionary<string, string>(),
                ResponseBody    = r.ResponseBody,
                DurationMs      = r.DurationMs,
                Tag             = r.Tag,
            }).ConfigureAwait(false);
            newRequests++;
        }

        // Persist streams (Phase 2 data — best-effort; skip unknown protocols)
        foreach (var s in prybarFile.Streams ?? [])
        {
            var streamId = IdOrDerived(s.Id, sessionId, s, derived);

            if (!Enum.TryParse<StreamProtocol>(s.Protocol, ignoreCase: true, out var proto))
                proto = StreamProtocol.Unknown;

            DateTimeOffset.TryParse(s.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var streamStart);
            DateTimeOffset.TryParse(s.EndedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var streamEnd);

            var stream = new CapturedStream
            {
                Id        = streamId,
                SessionId = sessionId,
                Protocol  = proto,
                Url       = s.Url ?? string.Empty,
                StartedAt = streamStart == default ? DateTimeOffset.UtcNow : streamStart,
                EndedAt   = s.EndedAt is not null && streamEnd != default ? streamEnd : null,
                Metadata  = new StreamMetadata(s.Metadata ?? new Dictionary<string, string>()),
                Frames    = BuildFrames(s.Frames),
                SamplePayloadPath = s.SamplePayloadPath,
                Tag       = s.Tag,
            };
            if (await streamCatalog.GetStreamByIdAsync(streamId).ConfigureAwait(false) is { } storedStream)
            {
                knownStreams++;
                if (Differs(stream, streamStart != default, storedStream))
                    differingStreams++;
                continue;
            }

            await streamCatalog.SaveStreamAsync(stream).ConfigureAwait(false);
            newStreams++;
        }

        return new ImportCounts(
            newRequests, knownRequests, differingRequests, newStreams, knownStreams, differingStreams,
            SessionDiffers: storedSession is not null && Differs(sessionDto, storedSession));
    }

    private static List<StreamFrame>? BuildFrames(List<StreamFrameDto>? frames)
    {
        if (frames is null || frames.Count == 0) return null;

        return frames
            .Select(f =>
            {
                DateTimeOffset.TryParse(f.Timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts);
                var direction = Enum.TryParse<StreamFrameDirection>(f.Direction, ignoreCase: true, out var d)
                    ? d : StreamFrameDirection.Received;

                byte[]? binaryPayload = null;
                if (f.BinaryPayload is not null)
                {
                    try { binaryPayload = Convert.FromBase64String(f.BinaryPayload); }
                    catch (FormatException) { /* ignore malformed base64 */ }
                }

                return new StreamFrame
                {
                    Timestamp     = ts == default ? DateTimeOffset.UtcNow : ts,
                    Direction     = direction,
                    TextPayload   = f.TextPayload,
                    BinaryPayload = binaryPayload,
                    SizeBytes     = f.SizeBytes,
                };
            })
            .ToList();
    }

    // ---- DTOs for .prybar.json deserialization ----
    // CA1812 is suppressed: these classes are instantiated by System.Text.Json via reflection.

    [SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Instantiated by System.Text.Json deserializer via reflection")]
    private sealed class PrybarFileDto
    {
        [JsonPropertyName("prybarVersion")]
        public string? PrybarVersion { get; init; }

        [JsonPropertyName("exportedAt")]
        public string? ExportedAt { get; init; }

        [JsonPropertyName("session")]
        public SessionDto? Session { get; init; }

        [JsonPropertyName("requests")]
        public List<RequestDto>? Requests { get; init; }

        [JsonPropertyName("streams")]
        public List<StreamDto>? Streams { get; init; }
    }

    [SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Instantiated by System.Text.Json deserializer via reflection")]
    private sealed class SessionDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("targetApplication")]
        public string? TargetApplication { get; init; }

        [JsonPropertyName("profile")]
        public string? Profile { get; init; }

        [JsonPropertyName("startedAt")]
        public string? StartedAt { get; init; }

        [JsonPropertyName("stoppedAt")]
        public string? StoppedAt { get; init; }

        [JsonPropertyName("capturedBy")]
        public string? CapturedBy { get; init; }
    }

    [SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Instantiated by System.Text.Json deserializer via reflection")]
    private sealed class RequestDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("sessionId")]
        public string? SessionId { get; init; }

        [JsonPropertyName("timestamp")]
        public string? Timestamp { get; init; }

        [JsonPropertyName("httpMethod")]
        public string? HttpMethod { get; init; }

        [JsonPropertyName("url")]
        [SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "DTO mirrors JSON field")]
        public string? Url { get; init; }

        [JsonPropertyName("requestHeaders")]
        public Dictionary<string, string>? RequestHeaders { get; init; }

        [JsonPropertyName("requestBody")]
        public string? RequestBody { get; init; }

        [JsonPropertyName("responseStatus")]
        public int ResponseStatus { get; init; }

        [JsonPropertyName("responseHeaders")]
        public Dictionary<string, string>? ResponseHeaders { get; init; }

        [JsonPropertyName("responseBody")]
        public string? ResponseBody { get; init; }

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; init; }

        [JsonPropertyName("tag")]
        public string? Tag { get; init; }
    }

    [SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Instantiated by System.Text.Json deserializer via reflection")]
    private sealed class StreamDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("sessionId")]
        public string? SessionId { get; init; }

        [JsonPropertyName("protocol")]
        public string? Protocol { get; init; }

        [JsonPropertyName("url")]
        [SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "DTO mirrors JSON field")]
        public string? Url { get; init; }

        [JsonPropertyName("startedAt")]
        public string? StartedAt { get; init; }

        [JsonPropertyName("endedAt")]
        public string? EndedAt { get; init; }

        [JsonPropertyName("metadata")]
        public Dictionary<string, string>? Metadata { get; init; }

        [JsonPropertyName("frames")]
        public List<StreamFrameDto>? Frames { get; init; }

        [JsonPropertyName("samplePayloadPath")]
        public string? SamplePayloadPath { get; init; }

        [JsonPropertyName("tag")]
        public string? Tag { get; init; }
    }

    [SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Instantiated by System.Text.Json deserializer via reflection")]
    private sealed class StreamFrameDto
    {
        [JsonPropertyName("timestamp")]
        public string? Timestamp { get; init; }

        [JsonPropertyName("direction")]
        public string? Direction { get; init; }

        [JsonPropertyName("textPayload")]
        public string? TextPayload { get; init; }

        [JsonPropertyName("binaryPayload")]
        public string? BinaryPayload { get; init; }

        [JsonPropertyName("sizeBytes")]
        public long SizeBytes { get; init; }
    }

    // ---- Capture archival ----

    /// <summary>Names the archive of <c>x.prybar.json</c> or <c>x.json</c> <c>{timestamp}-x.prybar.json.gz</c>.</summary>
    internal static string GetArchiveName(string captureFileName, string timestamp)
    {
        var name = Path.GetFileNameWithoutExtension(captureFileName);
        foreach (var suffix in new[] { StoredNames.CaptureSuffix, StoredNames.FormerCaptureSuffix })
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                name = name[..^suffix.Length];
        }
        return $"{timestamp}-{name}.prybar.json.gz";
    }

    private static async Task<string> HashAsync(Stream content)
    {
        await using (content.ConfigureAwait(false))
            return Convert.ToHexString(await SHA256.HashDataAsync(content).ConfigureAwait(false));
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types")]
    private static async Task ArchiveCaptureAsync(FileInfo captureFile, string projectName, IServiceProvider services)
    {
        try
        {
            using var scope = services.CreateScope();
            var projectStore = scope.ServiceProvider.GetRequiredService<IProjectStore>();
            var projectDir = projectStore.GetProjectDirectory(projectName);

            var capturesDir = Path.Combine(projectDir, "captures");
            Directory.CreateDirectory(capturesDir);

            var hash = await HashAsync(captureFile.OpenRead()).ConfigureAwait(false);
            foreach (var archive in Directory.EnumerateFiles(capturesDir, "*.gz"))
            {
                using var content = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
                try
                {
                    if (hash != await HashAsync(content).ConfigureAwait(false))
                        continue;
                }
                catch (InvalidDataException)
                {
                    continue; // A damaged archive is not this capture.
                }

                Console.WriteLine($"Project '{projectName}' already has this capture: {Path.GetFileName(archive)}");
                return;
            }

            var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var archiveName = GetArchiveName(captureFile.Name, timestamp);
            var archivePath = Path.Combine(capturesDir, archiveName);

            var inputStream = captureFile.OpenRead();
            await using (inputStream.ConfigureAwait(false))
            {
            var outputStream = File.Create(archivePath);
            await using (outputStream.ConfigureAwait(false))
            {
            var gzipStream = new GZipStream(outputStream, CompressionLevel.Optimal);
            await using (gzipStream.ConfigureAwait(false))
            {
            await inputStream.CopyToAsync(gzipStream).ConfigureAwait(false);
            } // gzipStream
            } // outputStream
            } // inputStream

            var originalSize = captureFile.Length;
            var compressedSize = new FileInfo(archivePath).Length;
            var ratio = originalSize > 0 ? (compressedSize * 100) / originalSize : 0;

            Console.WriteLine($"Archived capture to project '{projectName}': {archiveName} ({compressedSize / 1024}KB, {ratio}% of original)");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Warning: Could not archive capture to project: {ex.Message}");
        }
    }
}
