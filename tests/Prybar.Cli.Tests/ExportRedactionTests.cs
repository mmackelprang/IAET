using System.CommandLine;
using System.Text.Json;
using FluentAssertions;
using Prybar.Catalog;
using Prybar.Cli.Commands;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Export;
using Prybar.Projects;
using Prybar.Schema;
using Prybar.Secrets;
using Prybar.Tests.Probes;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Tests;

/// <summary>
/// Imports a capture with a made-up secret in every place that a capture has, and looks for them in every file that a
/// command writes. Each one contains "Fake" and its place.
/// </summary>
public sealed class ExportRedactionTests : IDisposable
{
    private const string Session = "11111111-1111-4111-8111-111111111111";

    private const string Capture = """
        {"session":{"id":"11111111-1111-4111-8111-111111111111","name":"stored s3cr/t+FakeStored","targetApplication":"Shop"},
         "requests":[
          {"httpMethod":"POST","url":"https://ann:FakeUserInfo1@shop.test/login?api_key=FakeQuery1#access_token=FakeFragment1",
           "requestHeaders":{"Content-Type":"application/json","Authorization":"Bearer FakeBearer1","X-Custom-Token":"FakeHeader1","Cookie":"SID=FakeCookie1","Referer":"https://shop.test/?token=FakeReferer1"},
           "requestBody":"{\"user\":\"ann\",\"password\":\"FakePassword1\"}",
           "responseStatus":200,
           "responseHeaders":{"Content-Type":"application/json","Set-Cookie":"SID=FakeSetCookie1; Path=/","Location":"https://shop.test/cb?code=FakeCode12345"},
           "responseBody":"{\"access_token\":\"FakeLearned123456\",\"token_type\":\"Bearer\",\"id\":42,\"nested\":\"{\\\"csrf\\\":\\\"FakeNested1\\\"}\"}"},
          {"httpMethod":"GET","url":"https://shop.test/u/FakeLearned123456/orders?page_token=CAUQAA","responseStatus":200,
           "responseHeaders":{"Content-Type":"application/json"},"responseBody":"[[\"FakeLearned123456\",7],\"s3cr/t+FakeStored\"]"},
          {"httpMethod":"GET","url":"https://shop.test/reset/FakePath0123456789","responseStatus":200,
           "responseHeaders":{"Content-Type":"text/html"},"responseBody":"<input name=\"csrf_token\" value=\"FakeHtml1\"> c3Rhcnc6czNjci90K0Zha2VTdG9yZWQ="},
          {"httpMethod":"POST","url":"https://shop.test/token","requestHeaders":{"Content-Type":"application/x-www-form-urlencoded"},
           "requestBody":"grant_type=password&client_secret=FakeForm1&pw=s3cr%2Ft%2BFakeStored","responseStatus":200,
           "responseHeaders":{"Content-Type":"application/json"},"responseBody":"{\"refresh_token\":\"FakeCutOff1"}],
         "streams":[{"protocol":"WebSocket","url":"wss://shop.test/ws?token=FakeStream1","metadata":{"authToken":"FakeMeta1","subprotocol":"chat"},
           "frames":[{"timestamp":"2025-01-01T00:00:00Z","direction":"received","textPayload":"{\"auth_token\":\"FakeFrame1\"}","sizeBytes":9}]}]}
        """;

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("prybar-hide-");
    private readonly ServiceProvider _services;

    public ExportRedactionTests()
    {
        var projects = Path.Combine(_dir.FullName, "projects");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPrybarCatalog($"DataSource={Path.Combine(_dir.FullName, "catalog.db")};Pooling=False");
        services.AddPrybarSchema();
        services.AddPrybarProjects(projects);
        services.AddPrybarSecrets(projects);
        _services = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        _dir.Delete(recursive: true);
    }

    private IProjectStore Projects => _services.GetRequiredService<IProjectStore>();

    private async Task RunAsync(params string[] args)
    {
        var root = new RootCommand { ImportCommand.Create(_services), ExportCommand.Create(_services), SecretsCommand.Create(_services) };
        using var error = new StringWriter();
        var exit = await CliRunner.RunAsync(root, args, Projects, error).ConfigureAwait(false);
        exit.Should().Be(0, error.ToString());
    }

    private async Task PrepareAsync()
    {
        await Projects.CreateAsync(new ProjectConfig
        {
            Name = "shop", DisplayName = "Shop", TargetType = TargetType.Web,
            EntryPoints = [new EntryPoint { Url = "https://shop.test/?token=FakeEntry1", Label = "Main" }],
        }).ConfigureAwait(false);
        await RunAsync("secrets", "set", "--project", "shop", "--key", "PW", "--value", "s3cr/t+FakeStored").ConfigureAwait(false);
        var capture = Path.Combine(_dir.FullName, "c.prybar.json");
        await File.WriteAllTextAsync(capture, Capture).ConfigureAwait(false);
        await RunAsync("import", "--file", capture).ConfigureAwait(false);
    }

    [Fact]
    public async Task No_export_holds_a_secret_and_the_catalog_keeps_them_all()
    {
        await PrepareAsync();
        var output = Path.Combine(Projects.GetProjectDirectory("shop"), "output");
        string[] formats = ["report", "html", "openapi", "postman", "csharp", "har", "narrative", "client-prompt"];

        foreach (var format in formats)
            await RunAsync("export", format, "--session-id", Session, "--project", "shop");

        var files = Directory.GetFiles(output);
        files.Should().HaveCount(formats.Length);
        foreach (var file in files)
        {
            var text = await File.ReadAllTextAsync(file);
            text.Should().NotContain("Fake", because: Path.GetFileName(file)).And.NotContain("czNjci90K0Zha2VTdG9yZW", because: Path.GetFileName(file));
            text.Should().Contain("orders", because: "the harmless parts stay");
        }
        (await File.ReadAllTextAsync(Path.Combine(output, "session.har"))).Should().Contain("page_token=CAUQAA").And.Contain("token_type");

        using var har = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "session.har")));
        foreach (var entry in har.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray().Take(2))
            JsonDocument.Parse(entry.GetProperty("response").GetProperty("content").GetProperty("text").GetString()!).Dispose();
        JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "collection.json"))).Dispose();

        using var scope = _services.CreateScope();
        var requests = await scope.ServiceProvider.GetRequiredService<IEndpointCatalog>().GetRequestsBySessionAsync(Guid.Parse(Session));
        requests.Should().Contain(r => r.RequestBody != null && r.RequestBody.Contains("FakePassword1", StringComparison.Ordinal), "replay needs the real values");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task No_export_holds_the_secret_of_any_probe(int quarter)
    {
        await PrepareAsync();
        var file = Path.Combine(_dir.FullName, "probes.prybar.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new
        {
            session = new { id = CredentialProbes.SessionId, name = "probes", targetApplication = "Shop" },
            requests = CredentialProbes.All.Where((_, i) => i % 4 == quarter).Select(p => p.Request),
            streams = Array.Empty<object>(),
        }, JsonSerializerOptions.Web));
        await RunAsync("import", "--file", file);

        foreach (var format in (string[])["report", "html", "openapi", "postman", "csharp", "har", "narrative", "client-prompt"])
        {
            var output = Path.Combine(_dir.FullName, format);
            await RunAsync("export", format, "--session-id", CredentialProbes.SessionId.ToString(), "--output", output);
            var text = await File.ReadAllTextAsync(output);
            text.Should().Contain($"probe0{quarter}", because: format);
            CredentialProbes.FoundIn(text).Should().BeEmpty(because: format);
        }
    }

    [Fact]
    public async Task The_smart_prompt_and_the_files_for_the_dashboard_hold_no_secret()
    {
        await PrepareAsync();
        var project = Projects.GetProjectDirectory("shop");
        var padding = new string(' ', 9_990);
        foreach (var (file, content) in new Dictionary<string, string>
        {
            ["knowledge/endpoints.json"] = """{"endpoints":[{"path":"/login","example":{"password":"FakeKnown1"},"seen":"FakeLearned123456","url":"https://x.test/?key=AIzaFakeFakeFakeFakeFakeFakeFake1"}]}""",
            ["knowledge/bluetooth.json"] = """{"services":[{"uuid":"180d","confidence":"high","pin":123456}]}""",
            ["knowledge/response-protocol.json"] = "{" + padding + "\"token\":\"FakeCutByLimit1\"}",
            ["knowledge/protocol-summary.md"] = "Send `password=FakeSummary1` first, then /u/FakeLearned123456/orders.\n\n| Field | Value |\n|---|---|\n| password | FakeTable1 |",
            ["knowledge/protocols.json"] = """{"streams":[{"url":"wss://x.test/?token=FakeProtocol1"}]}""",
            ["knowledge/dependencies.json"] = """{"authChains":[{"steps":[{"provides":"access_token","sample_token":"FakeChain1"}]}]}""",
            ["knowledge/network-analysis.json"] = """{"headers":{"Authorization":"Bearer FakeNetwork1"}}""",
            ["knowledge/native-binaries.json"] = $$"""
                {"binaries":[{"path":"native/a.dll","sha256":"x","format":"pe","exports":[{"name":"go"}],"urls":[{"url":"https://x.test/s3cr/t+FakeStored","confidence":"high"}],
                  "functions":[{"name":"go","entryAddress":"0x10","referencedStrings":["{{new string('w', 30)}} usage: go s3cr/t+FakeStored FakeLearned123456 password=FakeText1"],
                   "pseudocode":"login(\"s3cr/t+FakeStored\", \"FakeLearned123456\"); set(\"password=FakeCode1\"); /* {{new string('x', 2_880)}} s3cr/t+FakeStored s3cr/t+FakeStored s3cr/t+FakeStored s3cr/t+FakeStored */"}]}]}
                """,
            ["knowledge/cookies.json"] = """{"cookies":[{"name":"SID","value":"FakeCookie1"}]}""",
            ["cookies/1.json"] = """{"capturedAt":"2025","cookies":[{"name":"SID","value":"FakeCookie2"}]}""",
            ["output/api.yaml"] = "openapi: 3.1.0\n# s3cr/t+FakeStored\nexample: https://x.test/?token=FakeYaml1\n",
            ["output/narrative.md"] = "- `Authorization: Bearer FakeStory1`\n",
            ["output/diagrams/a.mmd"] = "A->>B: GET /?access_token=FakeDiagram1\n",
        })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(project, file))!);
            await File.WriteAllTextAsync(Path.Combine(project, file), content);
        }

        await RunAsync("export", "smart-client-prompt", "--project", "shop");
        await RunAsync("export", "native-report", "--project", "shop");
        var copy = Path.Combine(_dir.FullName, "copy");
        await DashboardCommand.CopyRedactedAsync(project, copy, await ExportCommand.CreateRedactorForFilesAsync(_services));

        var prompt = await File.ReadAllTextAsync(Path.Combine(project, "output", "smart-client-prompt.md"));
        prompt.Should().NotContain("Fake").And.NotContain("123456").And.Contain("\"provides\":\"access_token\"").And.Contain("[REDACTED:PW]");
        prompt.Should().Contain("login(\"[REDACTED:PW]\"").And.NotContain("s3cr");
        (await File.ReadAllTextAsync(Path.Combine(project, "output", "native-report.md"))).Should().NotContain("Fake").And.NotContain("s3cr").And.Contain("REDACTED");
        var copies = Directory.GetFiles(copy, "*", SearchOption.AllDirectories);
        copies.Should().HaveCount(15, "everything the generator reads is copied, with the project file and the prompt, except the summary");
        foreach (var file in copies)
            (await File.ReadAllTextAsync(file)).Should().NotContain("Fake", because: file).And.NotContain("123456");
    }

    [Fact]
    public void The_message_counts_what_the_document_shows_as_hidden()
    {
        var redactor = new TrafficRedactor([new("A", "abc"), new("B", "long enough")]);

        ExportCommand.DescribeRedaction("a=[REDACTED] <REDACTED> ?x=REDACTED_SECRET [REDACTED:B]", redactor)
            .Should().StartWith("4 places show that a credential was hidden. Numbers and ids show zeros instead, so 0 can stand for a hidden number. 1 stored secret(s) are not looked for");
        ExportCommand.DescribeRedaction("", new TrafficRedactor()).Should().Contain("No secrets are stored");
    }
}
