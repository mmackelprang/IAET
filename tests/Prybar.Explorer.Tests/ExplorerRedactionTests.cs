using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Prybar.Catalog;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Tests.Probes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace Prybar.Explorer.Tests;

/// <summary>
/// The real application with a made-up secret in every place of a capture and of a project. Every route that the
/// application has is called, so a new one cannot be forgotten. Each secret contains "Fake" and its place.
/// </summary>
public sealed class ExplorerRedactionTests : IAsyncLifetime
{
    private static readonly Guid SessionId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly byte[] TextFrame = Encoding.UTF8.GetBytes("""{"token":"FakeBinary1"}""");
    private static readonly byte[] BinaryFrame = [0xFF, 0x00, .. Encoding.UTF8.GetBytes("FakeBinary2")];

    /// <summary>What a route needs after its path.</summary>
    private static readonly Dictionary<string, string> Queries = new()
    {
        ["/api/projects/{name}/native/binary"] = "?path=native/REDACTED_SECRET.dll",
        ["/api/projects/{name}/native/function"] = "?path=native/REDACTED_SECRET.dll&address=0x10",
    };

    private readonly string _root = Directory.CreateTempSubdirectory("prybar-explorer-hide").FullName;
    private readonly FakeCatalog _catalog = new();
    private Target? _target;
    private WebApplication? _app;
    private HttpClient? _client;

    public async Task InitializeAsync()
    {
        foreach (var (file, content) in new Dictionary<string, string>
        {
            ["project.json"] = """{"name":"shop","displayName":"Shop FakeStoredValue","targetType":"web","entryPoints":[{"url":"https://ann:FakeUserInfo@shop.test/","label":"Main"}],"status":"new"}""",
            [".env.prybar"] = "PW=FakeStoredValue\n",
            ["knowledge/endpoints.json"] = """{"endpoints":[{"signature":"POST /login","example":{"password":"FakeKnown"},"seen":"FakeLearned123456"}]}""",
            ["knowledge/native-binaries.json"] = """
                {"notReached":["native/FakeStoredValue2.dll"],
                 "binaries":[{"path":"native/FakeStoredValue.dll","sourcePath":"C:\\x\\FakeStoredValue.dll","sha256":"x","format":"pe","neededLibraries":["FakeStoredValue.dll"],"providers":["ghidra"],
                  "types":[{"name":"FakeStoredValue.Client","kind":"class"}],"typeTotal":1,"assemblies":[{"name":"FakeStoredValue","targetFramework":"FakeStoredValue","references":[{"name":"FakeStoredValue","version":"1"}]}],"sourceFolder":"native/source/FakeStoredValue.dll/x",
                  "imports":[{"name":"send","library":"FakeStoredValue.dll","declaredBy":"N.FakeStoredValue"}],"exports":[{"name":"FakeStoredValue","forwardsTo":"FakeLearned123456"}],
                  "urls":[{"url":"https://x.test/?token=FakeUrl","confidence":"high","httpMethod":"GET","sourceFile":"FakeStoredValue.cs","lineNumber":2},{"url":"https://x.test/FakeLearned123456","confidence":"high"}],
                  "libraries":[{"library":"zlib","confidence":"high","matchedIndicators":["FakeStoredValue"]}],"limitations":["No FakeStoredValue"],
                  "functions":[{"name":"FakeStoredValue","entryAddress":"0x10","callers":["FakeStoredValue"],"callees":["FakeLearned123456"],"referencedStrings":["FakeStoredValue","password=FakeString1"],
                   "pseudocode":"login(\"F\\x61keStoredValue\", \"FakeStoredValue\"); set(\"password=FakeCode1\");"}]}]}
                """,
            ["knowledge/app-inventory.json"] = """{"folder":"FakeStoredValue","mainSelection":"FakeStoredValue","totalFiles":1,"files":[{"path":"FakeStoredValue.exe","kind":"other","analyzedAs":"native/FakeStoredValue.dll","analyzedBy":"FakeStoredValue","statedAs":"FakeStoredValue"}]}""",
            ["knowledge/unknowns.json"] = """{"unknowns":[{"id":"u1","question":"What is FakeStoredValue?","source":"zword","context":"password=FakeContext1","suggestedAction":"Try FakeLearned123456"}]}""",
            ["output/report.md"] = "- `X-Auth-Token: FakeOld1`\n- GET /u/FakeLearned123456/orders\n",
            ["output/collection.json"] = """{"header":[{"key":"Authorization","value":"FakeOld2"}]}""",
            ["output/diagrams/a.mmd"] = "A->>B: GET /?token=FakeDiagram",
        })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, "shop", file))!);
            await File.WriteAllTextAsync(Path.Combine(_root, "shop", file), content);
        }

        _target = Target.Create();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IEndpointCatalog>(_catalog);
        builder.Services.AddSingleton<IStreamCatalog>(_catalog);
        builder.Services.ConfigureAll<HttpClientFactoryOptions>(o => o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = _target!));
        _app = ExplorerApp.Build(builder, null, _root);
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
        _target?.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task No_page_and_no_api_route_shows_a_secret(int? partOfEndpoints)
    {
        var signatures = JsonDocument.Parse(await TextAsync(HttpMethod.Get, $"/api/sessions/{SessionId}/endpoints")).RootElement.EnumerateArray()
            .Select(g => Uri.EscapeDataString(g.GetProperty("signature").GetProperty("normalized").GetString()!)).ToList();
        signatures.Should().HaveCountGreaterThan(CredentialProbes.All.Count - 5, "nearly every probe is an endpoint of its own");
        var values = new Dictionary<string, IReadOnlyList<string>>
        {
            ["id"] = [SessionId.ToString()],
            ["sig"] = [.. signatures.Where((_, i) => i % 5 == partOfEndpoints)],
            ["requestId"] = [.. _catalog.Requests.Take(3).Select(r => r.Id.ToString())],
            ["format"] = ["report", "html", "openapi", "postman", "csharp", "har"],
            ["name"] = ["shop"],
            ["file"] = ["endpoints.json", "native-binaries.json", "app-inventory.json", "unknowns.json", "report.md", "collection.json", "a.mmd"],
        };
        var called = new List<string>();

        foreach (var route in _app!.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var pattern = "/" + route.RoutePattern.RawText!.TrimStart('/');
            if (route.RoutePattern.Parameters.Any(p => p.Name == "sig") == partOfEndpoints is null)
                continue;
            var method = new HttpMethod(route.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods[0] ?? "GET");
            var addresses = new List<string> { pattern + Queries.GetValueOrDefault(pattern) };
            foreach (var parameter in route.RoutePattern.Parameters)
            {
                values.Should().ContainKey(parameter.Name, because: $"{pattern} needs a value to be tested with");
                addresses = [.. addresses.SelectMany(a => values[parameter.Name].Select(v => a.Replace($"{{{parameter.Name}:guid}}", v, StringComparison.Ordinal).Replace($"{{{parameter.Name}}}", v, StringComparison.Ordinal)))];
            }

            var found = 0;
            foreach (var address in addresses)
            {
                using var response = await SendAsync(method, address);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    continue;
                response.StatusCode.Should().Be(HttpStatusCode.OK, because: address);
                found++;
                var text = await response.Content.ReadAsStringAsync();
                CredentialProbes.FoundIn(text).Should().BeEmpty(because: address);
                text.Should().NotContain("Fake", because: address).And.NotContain("akeStoredValue", because: address)
                    .And.NotContain(Convert.ToBase64String(TextFrame), because: address)
                    .And.NotContain(Convert.ToBase64String(BinaryFrame), because: address);
                response.Content.Headers.ToString().Should().NotContain("Fake", because: address);
            }
            found.Should().BePositive(because: pattern);
            called.Add(pattern);
        }

        called.Should().HaveCountGreaterThan(partOfEndpoints is null ? 15 : 2);
    }

    [Fact]
    public async Task An_endpoint_with_a_secret_in_its_path_can_be_opened()
    {
        var signature = Uri.EscapeDataString("GET /u/REDACTED_SECRET/orders");

        (await TextAsync(HttpMethod.Get, $"/api/sessions/{SessionId}/endpoints/{signature}/requests")).Should().Contain("/u/REDACTED_SECRET/orders").And.Contain("total\\\":7");
        (await TextAsync(HttpMethod.Get, $"/api/sessions/{SessionId}/endpoints/{signature}/schema")).Should().Contain("total");
        (await TextAsync(HttpMethod.Get, $"/endpoint/{SessionId}/{signature}")).Should().Contain("1 request(s) captured");
    }

    [Fact]
    public async Task Replay_sends_the_real_values_and_shows_none()
    {
        var result = await TextAsync(HttpMethod.Post, $"/api/replay/{_catalog.Requests[0].Id}");

        _target!.Sent.Should().Contain("api_key=FakeQuery").And.Contain("Bearer FakeBearer").And.Contain("FakePassword");
        using var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("diffs").EnumerateArray().Select(d => $"{d.GetProperty("path")}: {d.GetProperty("expected")} -> {d.GetProperty("actual")}").Should().BeEquivalentTo(
            "$.count: 1 -> 2",
            "$.access_token: [REDACTED] (changed) -> [REDACTED] (changed)",
            "$.value: [REDACTED] (changed) -> [REDACTED] (changed)",
            "$.cookies.lang: [REDACTED] (changed) -> [REDACTED] (changed)",
            "$.tok.value: [REDACTED] (changed) -> [REDACTED] (changed)",
            "$.o:  -> {\"REDACTED_SECRET\":1}");
        result.Should().NotContain("Fake");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string address)
    {
        using var request = new HttpRequestMessage(method, new Uri(address, UriKind.Relative));
        if (address.EndsWith("/status", StringComparison.Ordinal))
            request.Content = new StringContent("""{"status":"investigating"}""", Encoding.UTF8, "application/json");
        return await _client!.SendAsync(request).ConfigureAwait(false);
    }

    private async Task<string> TextAsync(HttpMethod method, string address)
    {
        using var response = await SendAsync(method, address).ConfigureAwait(false);
        response.StatusCode.Should().Be(HttpStatusCode.OK, because: address);
        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    /// <summary>Stands for the application that a request is sent to.</summary>
    private sealed class Target : HttpMessageHandler
    {
        public string Sent { get; private set; } = "";

        public static Target Create() => new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent += $"{request.RequestUri} {request.Headers} {(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))}\n";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"FakeNewToken","count":2,"name":"password","value":"FakeNew1","cookies":{"lang":"FakeNew2"},"tok":{"name":"csrf","value":"FakeNew3"},"o":{"FakeStoredValue":1}}""") };
        }
    }

    private sealed class FakeCatalog : IEndpointCatalog, IStreamCatalog
    {
        public IReadOnlyList<CapturedRequest> Requests { get; } =
        [
            Request("POST", "https://shop.test/login?api_key=FakeQuery", """{"user":"ann","password":"FakePassword"}""",
                """{"access_token":"FakeLearned123456","count":1,"name":"password","value":"FakeOld3","cookies":{"lang":"FakeOld4"},"tok":{"name":"csrf","value":"FakeOld5"}}"""),
            Request("GET", "https://shop.test/u/FakeLearned123456/orders", null, """{"total":7,"by":"FakeLearned123456","note":"FakeStoredValue"}"""),
            Request("GET", "https://shop.test/list", null, """[["https://shop.test/?token=FakeSample",1],["https://shop.test/?token=FakeSample",2]]"""),
            .. CredentialProbes.All.Select(p => p.Request with { SessionId = SessionId }),
        ];

        private static CapturedRequest Request(string method, string url, string? body, string response) => new()
        {
            Id = new Guid(-url.Length, 0, 0, new byte[8]),
            SessionId = SessionId,
            Timestamp = DateTimeOffset.UnixEpoch,
            HttpMethod = method,
            Url = url,
            RequestHeaders = new() { ["Authorization"] = "Bearer FakeBearer", ["X-Shop-Token"] = "FakeHeader", ["Cookie"] = "SID=FakeCookie" },
            RequestBody = body,
            ResponseStatus = 200,
            ResponseHeaders = new() { ["Content-Type"] = "application/json", ["Set-Cookie"] = "SID=FakeSetCookie" },
            ResponseBody = response,
            DurationMs = 1,
        };

        private static readonly CapturedStream Stream = new()
        {
            Id = Guid.NewGuid(),
            SessionId = SessionId,
            Protocol = StreamProtocol.WebSocket,
            Url = "wss://shop.test/ws?token=FakeStream",
            StartedAt = DateTimeOffset.UnixEpoch,
            Metadata = new StreamMetadata(new() { ["authToken"] = "FakeMeta" }),
            Frames =
            [
                Frame() with { TextPayload = """{"session_id":"FakeFrame"}""" },
                Frame() with { BinaryPayload = TextFrame },
                Frame() with { BinaryPayload = BinaryFrame },
            ],
        };

        private static StreamFrame Frame() => new() { Timestamp = DateTimeOffset.UnixEpoch, Direction = StreamFrameDirection.Sent, SizeBytes = 1 };

        public Task<IReadOnlyList<CaptureSessionInfo>> ListSessionsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CaptureSessionInfo>>(
            [new CaptureSessionInfo { Id = SessionId, Name = "s FakeStoredValue", TargetApplication = "Shop", Profile = "p", StartedAt = DateTimeOffset.UnixEpoch }]);

        public Task<IReadOnlyList<CapturedRequest>> GetRequestsBySessionAsync(Guid sessionId, CancellationToken ct = default) => Task.FromResult(Requests);

        public Task<IReadOnlyList<EndpointGroup>> GetEndpointGroupsAsync(Guid sessionId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<EndpointGroup>>(
            [.. Requests.Select(r => new EndpointGroup(Core.Models.EndpointSignature.FromRequest(r.HttpMethod, new Uri(r.Url).AbsolutePath), 1, r.Timestamp, r.Timestamp))]);

        public Task<IReadOnlyList<string>> GetResponseBodiesAsync(Guid sessionId, string normalizedSignature, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(
            [.. Requests.Where(r => EndpointNormalizer.Normalize(r.HttpMethod, r.Url) == normalizedSignature).Select(r => r.ResponseBody!)]);

        public Task<CapturedRequest?> GetRequestByIdAsync(Guid requestId, CancellationToken ct = default) => Task.FromResult(Requests.FirstOrDefault(r => r.Id == requestId));

        public Task<IReadOnlyList<CapturedStream>> GetStreamsBySessionAsync(Guid sessionId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CapturedStream>>([Stream]);

        public Task<CapturedStream?> GetStreamByIdAsync(Guid streamId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task SaveSessionAsync(CaptureSessionInfo session, CancellationToken ct = default) => throw new NotSupportedException();

        public Task SaveRequestAsync(CapturedRequest request, CancellationToken ct = default) => throw new NotSupportedException();

        public Task SaveStreamAsync(CapturedStream stream, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
