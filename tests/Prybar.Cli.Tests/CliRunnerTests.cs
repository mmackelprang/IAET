using System.CommandLine;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Prybar.Catalog;
using Prybar.Cli.Commands;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Projects;
using Prybar.Secrets;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Prybar.Cli.Tests;

/// <summary>Runs real commands against a temporary projects folder and catalog.</summary>
public sealed class CliRunnerTests : IDisposable
{
    private const string Capture = """
        {"session":{"id":"11111111-1111-4111-8111-111111111111","name":"s","targetApplication":"t"},
         "requests":[{"id":"22222222-1111-4111-8111-111111111111","httpMethod":"GET","url":"https://x/a","responseStatus":200},
                     {"httpMethod":"GET","url":"https://x/b","responseStatus":200}],
         "streams":[{"protocol":"WebSocket","url":"wss://x/s"}]}
        """;

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("prybar-cli-");
    private readonly ServiceProvider _services;

    public CliRunnerTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPrybarCatalog($"DataSource={Path.Combine(_dir.FullName, "catalog.db")};Pooling=False");
        services.AddPrybarProjects(Path.Combine(_dir.FullName, "projects"));
        services.AddPrybarSecrets(Path.Combine(_dir.FullName, "projects"));
        _services = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        _dir.Delete(recursive: true);
    }

    private IProjectStore Projects => _services.GetRequiredService<IProjectStore>();

    private RootCommand Root()
    {
        var root = new RootCommand();
        root.Add(ProjectCommand.Create(_services));
        root.Add(ImportCommand.Create(_services));
        root.Add(ApkCommand.Create(_services));
        root.Add(NativeCommand.Create(_services));
        root.Add(ExportCommand.Create(_services));
        root.Add(RoundCommand.Create(_services));
        root.Add(SecretsCommand.Create(_services));
        root.Add(CookiesCommand.Create(_services));
        root.Add(AnalyzeCommand.Create(_services));
        root.Add(DashboardCommand.Create(_services));
        root.Add(InvestigateCommand.Create(_services));
        return root;
    }

    private async Task<(int Exit, string Error)> RunAsync(params string[] args)
    {
        using var error = new StringWriter();
        var exit = await CliRunner.RunAsync(Root(), args, Projects, error);
        return (exit, error.ToString().Trim());
    }

    private Task<ProjectConfig> CreateProjectAsync(string name) => Projects.CreateAsync(new ProjectConfig
    {
        Name = name,
        DisplayName = name,
        TargetType = TargetType.Android,
        EntryPoints = [],
    });

    private string WriteFile(string name, string content)
    {
        var path = Path.Combine(_dir.FullName, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public static TheoryData<string> ProjectCommands()
    {
        var data = new TheoryData<string>();
        using var services = new ServiceCollection().BuildServiceProvider();
        foreach (var group in new[]
        {
            ProjectCommand.Create(services), ImportCommand.Create(services), ApkCommand.Create(services),
            NativeCommand.Create(services), ExportCommand.Create(services), RoundCommand.Create(services),
            SecretsCommand.Create(services), CookiesCommand.Create(services), AnalyzeCommand.Create(services),
            DashboardCommand.Create(services), InvestigateCommand.Create(services),
        })
        {
            foreach (var command in group.Subcommands.Prepend(group))
            {
                var option = group.Name == "project" ? "--name" : "--project";
                if (command.Options.All(o => o.Name != option))
                    continue;

                var others = command.Options.Where(o => o.Required && o.Name != option)
                    .Select(o => $" {o.Name} {(o.ValueType == typeof(Guid) ? Guid.Empty.ToString() : "1")}");
                var path = command == group ? group.Name : $"{group.Name} {command.Name}";
                data.Add($"{path} {option} ../out{string.Concat(others)}");
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(ProjectCommands))]
    public async Task Every_command_that_takes_a_project_refuses_a_name_that_leaves_the_projects_folder(string commandLine)
    {
        var (exit, error) = await RunAsync(commandLine?.Split(' ') ?? []);

        exit.Should().Be(1);
        error.Should().StartWith("Error: Invalid project name '../out'.");
        Directory.Exists(Path.Combine(_dir.FullName, "out")).Should().BeFalse();
    }

    [Theory]
    [InlineData("project status --name nosuch", "Project 'nosuch' not found.")]
    [InlineData("native analyze --project nosuch", "Project 'nosuch' not found.")]
    [InlineData("project create --name a --url https://a --target-type toaster", "Unknown target type")]
    [InlineData("project create --name a --url https://a --target-type 7", "Unknown target type")]
    [InlineData("import", "Specify --file")]
    [InlineData("import --file nosuch.json", "File not found")]
    public async Task A_command_that_cannot_do_its_work_prints_one_line_and_fails(string commandLine, string message)
    {
        var (exit, error) = await RunAsync(commandLine?.Split(' ') ?? []);

        exit.Should().Be(1);
        error.Should().Contain(message).And.NotContain("\n");
    }

    [Fact]
    public void A_folder_without_projects_is_named_and_so_is_one_above_that_has_some()
    {
        var root = Directory.CreateTempSubdirectory("prybar-none-").FullName;
        try
        {
            var here = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "src", "tool")).FullName, ".prybar-projects");
            MissingProject.DescribeNone(here).Should().Be($"No projects found. This may be the wrong folder: Prybar looked only in {here}.");

            var project = Directory.CreateDirectory(Path.Combine(root, "src", ".prybar-projects", "shop")).FullName;
            MissingProject.DescribeNone(here).Should().NotContain("There are projects", "a folder alone is no project");
            File.WriteAllText(Path.Combine(project, "project.json"), "{}");
            MissingProject.DescribeNone(here).Should().EndWith($"There are projects in {Path.Combine(root, "src")}: change to that folder and run the command again.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_missing_project_names_the_folder_and_where_the_project_is()
    {
        var above = Directory.CreateDirectory(Path.Combine(_dir.FullName, "work"));
        var here = Directory.CreateDirectory(Path.Combine(above.FullName, "src", "app"));
        var folder = Path.Combine(here.FullName, ".prybar-projects");
        MissingProject.Describe(Path.Combine(folder, "shop"), "shop").Should().Be($"Project 'shop' not found. This may be the wrong folder: Prybar looked only in {folder}.");

        var project = Directory.CreateDirectory(Path.Combine(above.FullName, ".iaet-projects", "shop"));
        await File.WriteAllTextAsync(Path.Combine(project.FullName, "project.json"), "{}");
        MissingProject.Describe(Path.Combine(folder, "shop"), "shop").Should().EndWith($" There is a project with this name in {above.FullName}: change to that folder and run the command again.");

        var (_, error) = await RunAsync("project", "status", "--name", "nosuch");
        error.IndexOf("wrong folder", StringComparison.Ordinal).Should().BePositive().And.BeLessThan(error.IndexOf("project create", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unexpected_errors_keep_their_stack_trace()
    {
        var root = new RootCommand();
        root.SetAction((Func<ParseResult, int>)(_ => throw new InvalidOperationException("a defect")));
        using var error = new StringWriter();

        var exit = await CliRunner.RunAsync(root, [], Projects, error);

        exit.Should().Be(1);
        error.ToString().Should().StartWith("Unexpected error: ").And.Contain("a defect").And.Contain("   at ");
    }

    [Fact]
    public async Task Creating_a_project_again_fails_and_keeps_the_first_one()
    {
        await CreateProjectAsync("web");

        var (exit, error) = await RunAsync("project", "create", "--name", "web", "--url", "https://other");

        exit.Should().Be(1);
        error.Should().Contain("already exists");
        (await Projects.LoadAsync("web"))!.EntryPoints.Should().BeEmpty();
    }

    [Fact]
    public async Task Importing_a_capture_again_adds_nothing()
    {
        await CreateProjectAsync("web");
        var file = WriteFile("c.prybar.json", Capture);

        (await RunAsync("import", "--file", file, "--project", "web")).Exit.Should().Be(0);
        (await RunAsync("import", "--file", file, "--project", "web")).Exit.Should().Be(0);

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        (await db.Sessions.CountAsync()).Should().Be(1);
        (await db.Requests.CountAsync()).Should().Be(2);
        (await db.Streams.CountAsync()).Should().Be(1);
        Directory.GetFiles(Path.Combine(Projects.GetProjectDirectory("web"), "captures")).Should().ContainSingle();
    }

    [Fact]
    public async Task Listener_accepts_a_repeat_and_says_how_many_requests_were_new()
    {
        var first = await PostAsync(Capture);
        var repeat = await PostAsync(Capture);

        first.Should().Be((200, """{"ok":true,"requestCount":2,"newRequestCount":2,"differingRequestCount":0,"sessionName":"s"}"""));
        repeat.Should().Be((200, """{"ok":true,"requestCount":2,"newRequestCount":0,"differingRequestCount":0,"sessionName":"s"}"""));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task Listener_answers_400_for_something_that_is_not_a_capture(string payload) =>
        (await PostAsync(payload)).Status.Should().Be(400);

    private async Task<(int Status, string Body)> PostAsync(string payload)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        var (status, body) = await ImportCommand.ImportPayloadAsync(stream, _services);
        return (status, JsonSerializer.Serialize(body));
    }

    [Theory]
    [InlineData("{\"session\":", "could not be read as JSON")]
    [InlineData("{}", "has no session")]
    public async Task Importing_a_damaged_file_names_it(string content, string message)
    {
        var file = WriteFile("bad.prybar.json", content);

        var (exit, error) = await RunAsync("import", "--file", file);

        exit.Should().Be(1);
        error.Should().Contain("bad.prybar.json").And.Contain(message).And.NotContain("\n");
    }

    [Fact]
    public async Task Apk_analyze_fails_when_the_decompile_produced_nothing()
    {
        await CreateProjectAsync("app");
        var project = Projects.GetProjectDirectory("app");
        Directory.CreateDirectory(Path.Combine(project, "apk", "decompiled"));

        var (exit, error) = await RunAsync("apk", "analyze", "--project", "app");

        exit.Should().Be(1);
        error.Should().Contain("nothing was analyzed");
        File.Exists(Path.Combine(project, "knowledge", "endpoints.json")).Should().BeFalse();
    }

    [Fact]
    public async Task Apk_analyze_keeps_curated_endpoints_and_repeats_without_changes()
    {
        await CreateProjectAsync("app");
        var project = Projects.GetProjectDirectory("app");
        WriteFile("projects/app/apk/decompiled/A.java", """class A { String u = "https://api.example.com/v1/x"; }""");
        var endpoints = WriteFile("projects/app/knowledge/endpoints.json",
            """{"endpoints":[{"signature":"TCP 9000","note":"found by hand"}],"reviewedBy":"agent"}""");

        (await RunAsync("apk", "analyze", "--project", "app")).Exit.Should().Be(0);
        var first = await File.ReadAllTextAsync(endpoints);
        (await RunAsync("apk", "analyze", "--project", "app")).Exit.Should().Be(0);

        first.Should().Contain("TCP 9000").And.Contain("found by hand").And.Contain("reviewedBy").And.Contain("api.example.com");
        (await File.ReadAllTextAsync(endpoints)).Should().Be(first);
        Directory.Exists(project).Should().BeTrue();
    }

    [Fact]
    public async Task Apk_analyze_writes_where_credentials_are_and_keeps_edits()
    {
        await CreateProjectAsync("app");
        WriteFile("projects/app/apk/decompiled/A.java", """class A { static final String AES_KEY = "FAKESECRET1"; }""");
        var auth = WriteFile("projects/app/knowledge/auth.json",
            """{"entries":[{"name":"AES_KEY","type":"constant","source":"A.java","line":1,"note":"rotated"},{"name":"by hand"}]}""");

        (await RunAsync("apk", "analyze", "--project", "app")).Exit.Should().Be(0);

        var text = await File.ReadAllTextAsync(auth);
        text.Should().Contain("rotated").And.Contain("by hand").And.Contain("\"confidence\": \"medium\"").And.NotContain("FAKESECRET1");
        using var json = JsonDocument.Parse(text);
        json.RootElement.GetProperty("entries").GetArrayLength().Should().Be(2);
    }

    [Theory]
    [InlineData("int a = 0x1234;", "Generate a complete, production-ready **C#** client for this REST API.", false)]
    [InlineData("int a = 0x1;", "Generate a complete, production-ready **C#** client for this REST API.", false)]
    [InlineData("int a = 0xFFE1;", "client for this hybrid (REST API + BLE).", true)]
    public async Task Only_likely_ble_findings_make_the_smart_prompt_ask_for_ble(string line, string expected, bool expectBle)
    {
        await CreateProjectAsync("app");
        WriteFile("projects/app/apk/decompiled/A.java", $"class A {{ BluetoothGatt gatt;\n{line} }}");
        WriteFile("projects/app/knowledge/endpoints.json", """{"endpoints":[{"signature":"GET /a"}]}""");

        (await RunAsync("apk", "ble", "--project", "app")).Exit.Should().Be(0);
        (await RunAsync("export", "smart-client-prompt", "--project", "app")).Exit.Should().Be(0);

        var prompt = await File.ReadAllTextAsync(
            Path.Combine(Projects.GetProjectDirectory("app"), "output", "smart-client-prompt.md"));
        prompt.Should().Contain(expected);
        prompt.Contains("BLE", StringComparison.Ordinal).Should().Be(expectBle);
    }

    [Theory]
    [InlineData("""{"services":[],"characteristics":[{"uuid":"1","confidence":"low"}],"hciLog":null}""", false, 1)]
    [InlineData("""{"services":[],"characteristics":[],"correlation":{"staticOnlyCount":0},"note":"none"}""", false, 0)]
    [InlineData("""{"characteristics":[{"uuid":"1"}]}""", true, 0)]
    [InlineData("""{"services":[],"hciLog":{"totalPackets":4}}""", true, 0)]
    [InlineData("""{"commands":[{"name":"by hand"}]}""", true, 0)]
    public async Task Ble_evidence_ignores_low_confidence_and_empty_results(string json, bool expected, int lowConfidence) =>
        (await ExportCommand.FindBleEvidenceAsync(WriteFile("bluetooth.json", json))).Should().Be((expected, lowConfidence));

    [Fact]
    public async Task Smart_client_prompt_says_that_it_leaves_out_unsure_ble()
    {
        await CreateProjectAsync("app");
        WriteFile("projects/app/knowledge/bluetooth.json", """{"characteristics":[{"uuid":"1","confidence":"low"},{"uuid":"2","confidence":"low"}]}""");

        var (exit, error) = await RunAsync("export", "smart-client-prompt", "--project", "app");

        exit.Should().Be(1);
        error.Should().Contain("Left out 2 Bluetooth finding(s)").And.Contain("bluetooth.json").And.NotContain("No knowledge found");
    }

    [Fact]
    public async Task Apk_ble_raises_a_low_confidence_when_the_code_becomes_clear()
    {
        await CreateProjectAsync("app");
        WriteFile("projects/app/apk/decompiled/A.java", "class A { BluetoothGatt gatt;\nint BUF = 0x1234; }");
        (await RunAsync("apk", "ble", "--project", "app")).Exit.Should().Be(0);
        WriteFile("projects/app/apk/decompiled/A.java", "class A { BluetoothGatt gatt;\nUUID CUSTOM = uuid16(0x1234); }");
        (await RunAsync("apk", "ble", "--project", "app")).Exit.Should().Be(0);

        (await ExportCommand.FindBleEvidenceAsync(Path.Combine(Projects.GetProjectDirectory("app"), "knowledge", "bluetooth.json")))
            .Should().Be((true, 0));
    }

    [Fact]
    public async Task Apk_analyze_moves_a_credential_with_its_line_and_marks_a_lost_one()
    {
        await CreateProjectAsync("app");
        var auth = Path.Combine(Projects.GetProjectDirectory("app"), "knowledge", "auth.json");
        const string Key = """static final String AES_KEY = "FAKESECRET1";""";
        foreach (var source in (string[])[$"class A {{\n{Key} }}", $"class A {{\n\n{Key} }}"])
        {
            WriteFile("projects/app/apk/decompiled/A.java", source);
            (await RunAsync("apk", "analyze", "--project", "app")).Exit.Should().Be(0);
        }

        using (var moved = JsonDocument.Parse(await File.ReadAllTextAsync(auth)))
        {
            var entry = moved.RootElement.GetProperty("entries").EnumerateArray().Should().ContainSingle().Subject;
            entry.GetProperty("line").GetInt32().Should().Be(3);
            entry.TryGetProperty("notFound", out _).Should().BeFalse();
        }

        WriteFile("projects/app/apk/decompiled/A.java", "class A { }");
        (await RunAsync("apk", "analyze", "--project", "app")).Exit.Should().Be(0);

        using var lost = JsonDocument.Parse(await File.ReadAllTextAsync(auth));
        lost.RootElement.GetProperty("entries")[0].GetProperty("notFound").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Native_analyze_fails_for_a_missing_binary()
    {
        await CreateProjectAsync("app");

        var (exit, error) = await RunAsync("native", "analyze", "--project", "app", "--binary", "nosuch.dll");

        exit.Should().Be(1);
        error.Should().Contain("Binary not found").And.Contain("nosuch.dll");
    }

    [Fact]
    public async Task Smart_client_prompt_refuses_damaged_knowledge()
    {
        await CreateProjectAsync("app");
        WriteFile("projects/app/knowledge/endpoints.json", "{ nope");

        var (exit, error) = await RunAsync("export", "smart-client-prompt", "--project", "app");

        exit.Should().Be(1);
        error.Should().Contain("endpoints.json").And.NotContain("\n");
    }

    [Fact]
    public async Task A_url_without_a_scheme_is_refused_before_a_browser_starts()
    {
        var root = new RootCommand { CrawlCommand.Create(_services) };
        using var error = new StringWriter();

        var exit = await CliRunner.RunAsync(root, ["crawl", "--url", "notaurl", "--target", "t", "--session", "s"], Projects, error);

        exit.Should().Be(1);
        error.ToString().Should().Contain("--url is not a web address: 'notaurl'");
    }

    [Fact]
    public void Dashboard_generator_is_embedded() =>
        DashboardCommand.ReadScript().Should().Contain("def main(");

    [Fact]
    public async Task Captures_without_ids_are_the_same_only_when_all_their_content_is()
    {
        const string Ok = """{"session":{"name":"s"},"requests":[{"url":"https://x/a","responseStatus":200,"responseBody":"one"}]}""";
        var failed = Ok.Replace("200", "500", StringComparison.Ordinal);

        await PostAsync(Ok);
        var other = await PostAsync(failed);
        var repeat = await PostAsync(Ok);

        other.Body.Should().Contain("\"newRequestCount\":1");
        repeat.Body.Should().Contain("\"newRequestCount\":0,\"differingRequestCount\":0");
        using var scope = _services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<CatalogDbContext>().Sessions.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Identical_requests_without_ids_in_one_capture_are_all_kept()
    {
        const string Request = """{"url":"https://x/a","responseStatus":200}""";
        var twice = $$"""{"session":{"id":"{{Guid.NewGuid()}}"},"requests":[{{Request}},{{Request}}]}""";

        (await PostAsync(twice)).Body.Should().Contain("\"newRequestCount\":2");
        (await PostAsync(twice)).Body.Should().Contain("\"newRequestCount\":0,\"differingRequestCount\":0");
    }

    [Theory]
    [InlineData("\"responseStatus\":200", "\"responseStatus\":500")]
    [InlineData("\"httpMethod\":\"GET\"", "\"httpMethod\":\"PUT\"")]
    [InlineData("\"responseStatus\":200", "\"responseStatus\":200,\"responseBody\":\"later\"")]
    [InlineData("\"responseStatus\":200", "\"responseStatus\":200,\"responseHeaders\":{\"a\":\"b\"}")]
    public async Task A_known_request_with_other_content_is_reported(string stored, string changed)
    {
        var capture = $$"""{"session":{"id":"{{Guid.NewGuid()}}"},"requests":[{"id":"{{Guid.NewGuid()}}","httpMethod":"GET","url":"https://x/a","responseStatus":200}]}""";
        await PostAsync(capture);

        var (status, body) = await PostAsync(capture.Replace(stored, changed, StringComparison.Ordinal));

        status.Should().Be(200);
        body.Should().Contain("\"newRequestCount\":0,\"differingRequestCount\":1");
    }

    [Theory]
    [InlineData("set", "--key", "A", "--value", "x")]
    [InlineData("get", "--key", "A")]
    [InlineData("list")]
    [InlineData("audit")]
    public async Task Secrets_of_an_unknown_project_are_refused(params string[] command)
    {
        var (exit, error) = await RunAsync(["secrets", .. command, "--project", "nosuch"]);

        exit.Should().Be(1);
        error.Should().Contain("Project 'nosuch' not found.");
        Directory.Exists(Projects.GetProjectDirectory("nosuch")).Should().BeFalse();
    }

    [Theory]
    [InlineData("A=B")]
    [InlineData("A\nB")]
    public async Task A_secret_name_that_cannot_be_stored_is_refused(string key)
    {
        await CreateProjectAsync("app");

        var (exit, error) = await RunAsync("secrets", "set", "--project", "app", "--key", key, "--value", "x");

        exit.Should().Be(1);
        error.Should().StartWith("Error: Invalid --key.");
    }

    [Fact]
    public void The_audit_says_nothing_about_a_value()
    {
        var lines = SecretsCommand.AuditLines(new Dictionary<string, string> { ["A"] = "fake-value", ["B"] = "abc" }).ToList();

        lines[0].Should().StartWith("A ").And.EndWith(" removed from exports").And.NotContain("fake").And.NotContain("10");
        lines[1].Should().StartWith("B ").And.EndWith("too short to be removed from exports");
    }

    [Theory]
    [InlineData("secrets get --project app --key NOPE", "Secret 'NOPE' not found")]
    [InlineData("native analyze --project app", "nothing was analyzed")]
    public async Task Finding_nothing_is_a_failure(string commandLine, string message)
    {
        await CreateProjectAsync("app");

        var (exit, error) = await RunAsync(commandLine?.Split(' ') ?? []);

        exit.Should().Be(1);
        error.Should().Contain(message).And.NotContain("\n");
    }

    [Fact]
    public void Network_and_database_file_errors_are_expected()
    {
        CliRunner.Describe(new HttpRequestException("refused")).Should().Contain("refused");
        CliRunner.Describe(new TaskCanceledException("slow", new TimeoutException())).Should().StartWith("Timed out");
        CliRunner.Describe(new SqliteException("no database", 26)).Should().Contain("catalog database");
        CliRunner.Describe(new DbUpdateException("x", new SqliteException("busy", 5))).Should().Contain("busy");
        CliRunner.Describe(new SqliteException("no such column", 1)).Should().BeNull();
        CliRunner.Describe(new DbUpdateException("x", new SqliteException("constraint", 19))).Should().BeNull();
    }

    [Fact]
    public async Task A_catalog_that_is_not_a_database_prints_one_line()
    {
        WriteFile("catalog.db", new string('x', 4096));

        var (exit, error) = await RunAsync("import", "--file", WriteFile("c.prybar.json", Capture));

        exit.Should().Be(1);
        error.Should().StartWith("Error: The catalog database cannot be used").And.NotContain("\n");
    }

    [Fact]
    public async Task Stopping_a_capture_saves_first_and_then_reports_what_is_missing()
    {
        var steps = new List<string>();
        var session = Substitute.For<ICaptureSession>();
        session.GetCapturedRequestsAsync(Arg.Any<CancellationToken>()).Returns(One());
        session.When(s => s.StopAsync(Arg.Any<CancellationToken>())).Do(_ => steps.Add("stop"));
        session.Warnings.Returns(_ => { steps.Add("warnings"); return []; });
        var catalog = Substitute.For<IEndpointCatalog>();
        catalog.When(c => c.SaveRequestAsync(Arg.Any<CapturedRequest>(), Arg.Any<CancellationToken>())).Do(_ => steps.Add("save"));

        await CaptureCommand.SaveAndStopAsync(session, catalog);

        steps.Should().Equal("save", "stop", "warnings");

        static async IAsyncEnumerable<CapturedRequest> One()
        {
            await Task.Yield();
            yield return new CapturedRequest
            {
                Id = Guid.NewGuid(), SessionId = Guid.NewGuid(), Timestamp = DateTimeOffset.UtcNow, HttpMethod = "GET", Url = "https://x",
                RequestHeaders = new Dictionary<string, string>(), ResponseStatus = 200, ResponseHeaders = new Dictionary<string, string>(), DurationMs = 1,
            };
        }
    }
}
