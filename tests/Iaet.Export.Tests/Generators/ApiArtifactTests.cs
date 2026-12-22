using FluentAssertions;
using Iaet.Catalog;
using Iaet.Core.Abstractions;
using Iaet.Core.Models;
using Iaet.Export.Generators;
using Iaet.Schema;
using NSubstitute;

namespace Iaet.Export.Tests.Generators;

/// <summary>
/// The generated client and OpenAPI document must describe how the captured API is really called.
/// </summary>
public class ApiArtifactTests
{
    private static readonly Guid SessionId = new("11111111-0000-0000-0000-000000000009");

    [Fact]
    public async Task Client_GivesEachEndpointItsOwnTypes()
    {
        var code = CSharpClientGenerator.Generate(await LoadAsync(
            Request("GET", "/api/users/1", response: """{"id":1,"address":{"zip":"1"}}"""),
            Request("GET", "/api/orders", response: """[{"id":1,"address":{"zip":"1"}}]""")));

        code.Should().Contain("record GetApiUsersIdResponse(double Id, GetApiUsersIdAddressType Address)");
        code.Should().Contain("record GetApiOrdersResponseItem(double Id, GetApiOrdersAddressType Address)");
        code.Should().Contain("IReadOnlyList<GetApiOrdersResponseItem>");
        code.Should().NotContain("InferredResponse");
    }

    [Fact]
    public async Task Client_TakesPathQueryAndBodyAsParameters()
    {
        var code = CSharpClientGenerator.Generate(await LoadAsync(
            Request("GET", "/api/users/1/posts/2?page-size=5&class=x&FAKETOKEN"),
            Request("POST", "/api/users", """{"name":"Al"}""", contentType: "application/json; charset=utf-8")));

        code.Should().Contain(
            "GetApiUsersIdPostsIdAsync(string id, string id2, string? @class = null, string? pageSize = null, CancellationToken ct = default)");
        code.Should().Contain("""$"/api/users/{Uri.EscapeDataString(id)}/posts/{Uri.EscapeDataString(id2)}" + BuildQuery(""");
        code.Should().Contain("""("page-size", pageSize)""");
        code.Should().Contain("PostApiUsersAsync(string body, CancellationToken ct = default)");
        code.Should().Contain("""request.Content = new StringContent(body, Encoding.UTF8, "application/json");""");
        code.Should().NotContain("FAKETOKEN").And.NotContain("\"Al\"");
    }

    [Fact]
    public async Task Client_BodySeenOnlySometimesIsOptional_AndMultipartIsBuiltByTheCaller()
    {
        var code = CSharpClientGenerator.Generate(await LoadAsync(
            Request("POST", "/a", "x=1", contentType: "application/x-www-form-urlencoded"),
            Request("POST", "/a"),
            Request("POST", "/up", "--b", contentType: "multipart/form-data; boundary=b")));

        code.Should().Contain("PostAAsync(string? body = null, CancellationToken").And.Contain("if (body is not null)");
        code.Should().Contain("PostUpAsync(HttpContent body, CancellationToken").And.Contain("request.Content = body;");
    }

    [Fact]
    public async Task Client_PathsThatMapToOneName_GetUniqueMethods()
    {
        var code = CSharpClientGenerator.Generate(await LoadAsync(
            Request("GET", "/a-b/$rpc"), Request("GET", "/a.b/%24rpc"), Request("GET", "/a/b/rpc")));

        code.Should().Contain(" GetABRpcAsync(").And.Contain(" GetABRpc2Async(");
    }

    [Fact]
    public async Task VeryLongPaths_KeepNamesAndYamlKeysWithinLimits()
    {
        var tail = new string('x', 1500);
        var ctx = await LoadAsync(
            Request("GET", $"/{tail}/a", response: """{"a":1}"""), Request("GET", $"/{tail}/b", response: """{"b":1}"""));

        CSharpClientGenerator.Generate(ctx).Split(' ', '(', '<')
            .Where(w => w.StartsWith("Getx", StringComparison.OrdinalIgnoreCase) || w.StartsWith("GetX", StringComparison.Ordinal))
            .Should().NotBeEmpty().And.OnlyContain(w => w.Length < 200).And.OnlyHaveUniqueItems();
        var yaml = Normalize(OpenApiGenerator.Generate(ctx));
        yaml.Should().Contain($"  ? '/{tail}/a'\n  :\n    get:");
        yaml.Split('\n').Where(l => l.EndsWith(':')).Should().OnlyContain(l => l.Length < 1000);
    }

    [Theory]
    [InlineData("42 app.new", "namespace _42app.@new.GeneratedClient;")]
    [InlineData("..", "namespace GeneratedClient.GeneratedClient;")]
    public async Task Client_NamespaceIsAlwaysValid(string target, string expected)
    {
        var ctx = await LoadAsync(target, Request("GET", "/a"));

        CSharpClientGenerator.Generate(ctx).Should().Contain(expected);
    }

    [Fact]
    public async Task OpenApi_DeclaresParametersBodiesAndObservedStatuses()
    {
        var yaml = Normalize(OpenApiGenerator.Generate(await LoadAsync(
            Request("GET", "/api/users/1/posts/2?q=SECRETVALUE", response: """{"id":1}"""),
            Request("GET", "/api/users/1/posts/3", response: """{"error":"x"}""", status: 404),
            Request("DELETE", "/api/users/1", status: 204),
            Request("POST", "/api/users", """{"name":"SECRETVALUE"}""", """{"id":1}""", 201),
            Request("GET", "/page", response: "<html></html>", responseType: "text/html"))));

        yaml.Should().Contain("""
              '/api/users/{id}/posts/{id2}':
                get:
                  summary: ''
                  parameters:
                    - name: 'id'
                      in: path
                      required: true
                      schema:
                        type: string
                    - name: 'id2'
                      in: path
                      required: true
                      schema:
                        type: string
                    - name: 'q'
                      in: query
                      schema:
                        type: string
                  responses:
                    '200':
                      description: OK
                      content:
                        'application/json':
                          schema:
                            $ref: '#/components/schemas/GETApiUsersIdPostsId'
                    '404':
                      description: NotFound
                      content:
                        'application/json': {}
            """.Replace("\r\n", "\n", StringComparison.Ordinal));
        yaml.Should().Contain("        '204':\n          description: NoContent\n  ");
        yaml.Should().Contain("        '201':\n          description: Created\n");
        yaml.Should().Contain("""
                  requestBody:
                    required: true
                    content:
                      'application/json':
                        schema:
                          type: object
                          properties:
                            name:
                              type: string
            """.Replace("\r\n", "\n", StringComparison.Ordinal));
        yaml.Should().Contain("            'text/html':\n              schema:\n                type: string\n");
        yaml.Should().NotContain("GETPage", "an HTML endpoint has no inferred schema");
        yaml.Should().NotContain("SECRETVALUE").And.NotContain("nullable");
        yaml.Should().NotContain("error:", "error bodies are not part of the success schema");
    }

    [Fact]
    public async Task OpenApi_FormBody_ListsFieldNamesOnly()
    {
        var yaml = Normalize(OpenApiGenerator.Generate(await LoadAsync(
            Request("POST", "/login", "user=bob&f.req=SECRETVALUE", contentType: "application/x-www-form-urlencoded"))));

        yaml.Should().Contain("'application/x-www-form-urlencoded':").And.Contain("'user':").And.Contain("'f.req':");
        yaml.Should().NotContain("SECRETVALUE").And.NotContain("bob");
    }

    // ------------------------------------------------------------------ helpers

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static CapturedRequest Request(
        string method, string path, string? body = null, string? response = null, int status = 200,
        string contentType = "application/json", string responseType = "application/json") => new()
        {
            Id = Guid.NewGuid(),
            SessionId = SessionId,
            Timestamp = DateTimeOffset.UnixEpoch,
            HttpMethod = method,
            Url = "https://api.example.com" + path,
            RequestHeaders = new() { ["content-type"] = contentType },
            RequestBody = body,
            ResponseStatus = status,
            ResponseHeaders = new() { ["content-type"] = responseType },
            ResponseBody = response,
            DurationMs = 1,
        };

    private static Task<ExportContext> LoadAsync(params CapturedRequest[] requests) => LoadAsync("TestApp", requests);

    private static async Task<ExportContext> LoadAsync(string target, params CapturedRequest[] requests)
    {
        var groups = requests
            .GroupBy(r => EndpointNormalizer.Normalize(r.HttpMethod, r.Url))
            .Select(g => g.Key.Split(' ', 2))
            .Select(p => new EndpointGroup(
                EndpointSignature.FromRequest(p[0], p[1]), 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch))
            .ToList();

        var catalog = Substitute.For<IEndpointCatalog>();
        catalog.ListSessionsAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new CaptureSessionInfo
            {
                Id = SessionId, Name = "s", TargetApplication = target, Profile = "p", StartedAt = DateTimeOffset.UnixEpoch,
            },
        ]);
        catalog.GetRequestsBySessionAsync(SessionId, Arg.Any<CancellationToken>()).Returns(requests);
        catalog.GetEndpointGroupsAsync(SessionId, Arg.Any<CancellationToken>()).Returns(groups);
        catalog.GetResponseBodiesAsync(SessionId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([]);
        var streams = Substitute.For<IStreamCatalog>();
        streams.GetStreamsBySessionAsync(SessionId, Arg.Any<CancellationToken>()).Returns([]);

        return await ExportContext.LoadAsync(SessionId, catalog, streams, new JsonSchemaInferrer());
    }
}
