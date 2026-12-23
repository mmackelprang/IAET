using FluentAssertions;
using Prybar.Catalog;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Export.Generators;
using Prybar.Schema;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NSubstitute;

namespace Prybar.Export.Tests.Generators;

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
            "GetApiUsersIdPostsIdAsync(string id, string id2, string? @class = null, string? pageSize = null, global::System.Threading.CancellationToken ct = default)");
        code.Should().Contain("""$"/api/users/{(global::System.Uri.EscapeDataString(id))}/posts/{(global::System.Uri.EscapeDataString(id2))}" + BuildQuery(""");
        code.Should().Contain("""("page-size", pageSize)""");
        code.Should().Contain("PostApiUsersAsync(string body, global::System.Threading.CancellationToken ct = default)");
        code.Should().Contain("""request.Content = new global::System.Net.Http.StringContent(body, global::System.Text.Encoding.UTF8, "application/json");""");
        code.Should().NotContain("FAKETOKEN").And.NotContain("\"Al\"");
    }

    [Fact]
    public async Task Client_BodySeenOnlySometimesIsOptional_AndMultipartIsBuiltByTheCaller()
    {
        var code = CSharpClientGenerator.Generate(await LoadAsync(
            Request("POST", "/a", "x=1", contentType: "application/x-www-form-urlencoded"),
            Request("POST", "/a"),
            Request("POST", "/up", "--b", contentType: "multipart/form-data; boundary=b")));

        code.Should().Contain("PostAAsync(string? body = null, global::System.Threading.CancellationToken").And.Contain("if (body is not null)");
        code.Should().Contain("PostUpAsync(global::System.Net.Http.HttpContent body, global::System.Threading.CancellationToken").And.Contain("request.Content = body;");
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

    [Theory]
    [InlineData("{\"pw\":\"HUNTER2\"}\n{\"q\":\"a=b\"}")]
    [InlineData("hello bob@example.com pw HUNTER2&x=1")]
    [InlineData("{\"next\":\"https://example.com/?a=1&HUNTER2=1\"}")]
    [InlineData("note=1&my HUNTER2=1")]
    public async Task OpenApi_BodyThatIsNoForm_ListsNoFieldNames(string body)
    {
        var yaml = OpenApiGenerator.Generate(await LoadAsync(
            Request("POST", "/login", body, contentType: "application/x-www-form-urlencoded")));

        yaml.Should().Contain("'application/x-www-form-urlencoded':").And.NotContain("HUNTER2").And.NotContain("pw");
    }

    [Theory]
    [InlineData("user=bob&0=1&pass=x")]
    [InlineData("user=bob smith&a:b=1&pass=x")]
    [InlineData("user=bob&%2B15550100=1&pass=x")]
    [InlineData("user=bob&my+HUNTER2=1&pass=x")]
    [InlineData("user=bob&HUNTER2=&pass=x")]
    public async Task FormWithAnOddName_KeepsTheOthersAndCountsIt(string body)
    {
        var ctx = await LoadAsync(Request("POST", "/login", body, contentType: "application/x-www-form-urlencoded"));

        var yaml = Normalize(OpenApiGenerator.Generate(ctx));
        yaml.Should().Contain("'user':").And.Contain("'pass':").And.NotContain("HUNTER2").And.NotContain("5550100");
        yaml.Should().Contain("      x-prybar-warnings:\n        - '1 form field name left out:");
        CSharpClientGenerator.Generate(ctx).Should().Contain("    // Warning: 1 form field name left out:");
    }

    [Fact]
    public async Task QueryNamesThatAreLeftOut_AreCounted()
    {
        var ctx = await LoadAsync(
            Request("GET", "/p?0=1&a:b=2&filter(x)=3&ok=4&a/b=5&id1234567=6"), Request("GET", "/p?0=2&ok"), Request("GET", "/q?ok=1"));

        var yaml = OpenApiGenerator.Generate(ctx);
        yaml.Should().Contain("name: 'ok'").And.Contain("5 query parameter names left out:").And.NotContain("1234567");
        yaml.Split("left out").Should().HaveCount(2, "/q has nothing to report");
        CSharpClientGenerator.Generate(ctx).Should().Contain("5 query parameter names left out:").And.NotContain("1234567");
    }

    [Fact]
    public async Task PromptAndReport_DoNotStateAnAmbiguousReadingAsFact()
    {
        var ctx = await LoadAsync(Request("GET", "/tags", response: """["a","b"]"""), Request("GET", "/ok", response: """{"a":1}"""));

        foreach (var text in (string[])[ClientPromptGenerator.Generate(ctx), MarkdownReportGenerator.Generate(ctx)])
        {
            text.Should().Contain("The body can be a list, or fields identified by position").And.NotContain("Deserialize the body as");
            text.Split("The body can be").Should().HaveCount(2);
        }
    }

    [Fact]
    public async Task OpenApi_KeysThatAreData_AreNotWritten()
    {
        var yaml = OpenApiGenerator.Generate(await LoadAsync(
            Request("POST", "/c", """{"contacts":{"+15550100":{"n":"x"},"bob@example.com":{"n":"y"}}}""", """{"+15550100":1}""")));

        yaml.Should().Contain("additionalProperties:").And.NotContain("5550100").And.NotContain("bob@");
    }

    [Theory]
    [InlineData("true", "boolean")]
    [InlineData("42", "number")]
    [InlineData("null", "'null'")]
    public async Task OpenApi_SingleJsonValues_KeepTheirType(string body, string type)
    {
        var yaml = Normalize(OpenApiGenerator.Generate(await LoadAsync(Request("GET", "/v", response: body))));

        yaml.Should().Contain("$ref: '#/components/schemas/GETV'").And.Contain($"    GETV:\n      type: {type}\n");
    }

    [Fact]
    public async Task EveryMediaTypeAndWarning_ReachesBothOutputs()
    {
        var ctx = await LoadAsync(
            Request("POST", "/m", """{"a":1}""", """["a","b"]"""),
            Request("POST", "/m", """["a",1,null]"""),
            Request("POST", "/m", "x=1&y=2", contentType: "application/x-www-form-urlencoded"));

        var yaml = Normalize(OpenApiGenerator.Generate(ctx));
        yaml.Should().Contain("          'application/json':\n            schema:\n              type: object\n");
        yaml.Should().Contain("              x-prybar-warnings:\n                - 'Some bodies are JSON arrays or single values.");
        yaml.Should().Contain("          'application/x-www-form-urlencoded':\n            schema:\n              type: object\n              properties:\n                'x':");
        yaml.Should().Contain("      x-prybar-warnings:\n        - 'The body can be a list, or fields identified by position");

        var code = CSharpClientGenerator.Generate(ctx);
        code.Should().Contain("string body, string contentType = \"application/json\", ").And.Contain("Encoding.UTF8, contentType)");
        code.Should().Contain("// Warning: The body can be a list").And.Contain("// Warning about the request body: Some bodies are");
    }

    [Theory]
    [InlineData("TestApp")]
    [InlineData("System")]
    [InlineData("Foo.Uri.Encoding")]
    [InlineData("my.System.app")]
    [InlineData("42 await.new")]
    public async Task Client_Compiles(string target)
    {
        const string Injection = "\n\u0085\u2028\u2029public class Evil { \"{0} {id} {";
        var odd = Request("1X", "/x");
        var ctx = await LoadAsync(
            target,
            Request("GET", "/a?await=1&async=2&class=3&body=4&ct=5&contentType=6&na%0Ame=7&_=8&a[b]=9", response: """[{"a":1,"System":{"x":1}}]"""),
            Request("GET", "/a\u2028public class Evil{}/{/1", response: """{"a":1}"""),
            odd with { Url = "relative" + Injection, ResponseBody = """{"a":1}""" },
            Request("GET\npublic class Evil{}//", "/y", response: """["https://example.com/\nint x;",1,null,[["a",1]]]"""),
            Request("POST", "/p", """{"a\nb":1}""", """{"class":1,"a\nb":{"1234567":[null]},"IReadOnlyList":{"r":[1]},"":[[1,"a"],[2,"b"]]}"""),
            Request("POST", "/p", "x=1", contentType: "text/plain"),
            Request("GET", "/d", response: """{"+15550100":{"a":[1]}}"""),
            Request("GET", "/v", response: "true"),
            Request("GET", "/v", response: "1"));

        var code = CSharpClientGenerator.Generate(ctx);

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal))
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create(
            "client", [CSharpSyntaxTree.ParseText(code)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        compilation.GetDiagnostics().Where(d => d.Severity >= DiagnosticSeverity.Warning).Should().BeEmpty();
        compilation.GetSymbolsWithName("Evil", SymbolFilter.Type).Should().BeEmpty();
        OpenApiGenerator.Generate(ctx).Split('\n', '\u0085', '\u2028', '\u2029')
            .Should().NotContain(l => l.StartsWith("public", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ helpers

    [Fact]
    public async Task Hiding_secrets_does_not_change_the_schemas()
    {
        const string login = """{"user":"ann","password":"fake1","pin":1234,"device":{"secret":"fake2"}}""";
        const string session = """{"access_token":"fake3","expires_in":3600,"token":{"value":7}}""";
        const string positional = """[["fakeFake0123456789",7],null,"https://x.test/?token=fake4"]""";

        var context = await LoadAsync(
            Request("POST", "/login", login, session),
            Request("GET", "/list", response: positional));

        var inferrer = new JsonSchemaInferrer();
        context.RequestSchemasByEndpoint["POST /login"].Should().BeEquivalentTo(await inferrer.InferAsync([login]));
        context.SchemasByEndpoint["POST /login"].Should().BeEquivalentTo(await inferrer.InferAsync([session]));
        var expected = await inferrer.InferAsync([positional]);
        context.SchemasByEndpoint["GET /list"].JsonSchema.Should().Be(expected.JsonSchema);
        context.SchemasByEndpoint["GET /list"].OpenApiFragment.Should().Be(expected.OpenApiFragment);
    }

    [Fact]
    public async Task A_secret_in_a_path_becomes_a_parameter()
    {
        var context = await LoadAsync(
            Request("GET", "/reset/fakefake0123456789a/form", response: """{"a":1}"""),
            Request("GET", "/reset/fakefake0123456789b/form", response: """{"b":"x"}"""));

        var openApi = OpenApiGenerator.Generate(context);

        context.EndpointGroups.Should().ContainSingle().Which.ObservationCount.Should().Be(2);
        openApi.Should().Contain("/reset/{id}/form").And.NotContain("fake").And.NotContain("REDACTED");
        openApi.Should().Contain("a:").And.Contain("b:", "the schema covers both responses");
        CSharpClientGenerator.Generate(context).Should().Contain("GetResetIdForm").And.NotContain("fake");
    }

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
