using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;

namespace Prybar.Explorer.Tests;

/// <summary>The real application without a capture database, on a temporary projects folder.</summary>
public sealed class ExplorerWithoutCapturesTests : IAsyncLifetime
{
    private const string Hostile = "<img src=x onerror=alert(1)>";

    private readonly string _root = Directory.CreateTempSubdirectory("prybar-explorer").FullName;
    private WebApplication? _app;
    private HttpClient? _client;

    private string Knowledge(string project) => Path.Combine(_root, project, "knowledge");

    public async Task InitializeAsync()
    {
        foreach (var project in new[] { "app", "web", "broken" })
        {
            Directory.CreateDirectory(Knowledge(project));
            await File.WriteAllTextAsync(Path.Combine(_root, project, "project.json"),
                $$"""{"name":"{{project}}","displayName":"{{project}}","targetType":"desktop","entryPoints":[],"status":"new"}""");
        }
        await File.WriteAllTextAsync(Path.Combine(Knowledge("broken"), "native-binaries.json"), "{ nope");
        await File.WriteAllTextAsync(Path.Combine(Knowledge("app"), "native-binaries.json"), $$"""
            {"binaries":[{"path":"native/a.dll","sourcePath":"C:\\Users\\jane\\\"x\"\\real.dll","sha256":"x","format":"pe","neededLibraries":["WS2_32.dll"],
              "imports":[{"name":"send","library":"ws2_32.dll"},{"name":"loose"}],"exports":[{"name":"go"}],"providers":["zword"],
              "functions":[{"name":"{{Hostile}}","entryAddress":"0x10","pseudocode":"secret_body"},{"name":"go","entryAddress":"0x20","fullName":"Shop::go","signature":"int go(void)","isGeneratedName":false,"origin":"own","sourceFile":"orders.cpp"}],
              "debugFile":{"name":"Shop.pdb","state":"used","sha256":"z" } },
             {"path":"native/b.dll","sha256":"y","kind":"dotNet","format":"pe","sourceFolder":"native/source/b.dll/x",
              "assemblies":[{"name":"b","version":"1.0","targetFramework":".NETFramework,Version=v4.8","references":[{"name":"System","version":"4.0.0.0","isDotNet":true}],"referenceTotal":1}],
              "urls":[{"url":"https://a.test/v1/x","confidence":"high"},{"url":"/api/list","confidence":"medium"},{"url":"/1.0/info","confidence":"low","sourceFile":"C.cs","lineNumber":3},{"url":"http://x","confidence":"low"}]}]}
            """);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _app = ExplorerApp.Build(builder, null, _root);
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private Task<HttpResponseMessage> GetAsync(string url) => _client!.GetAsync(new Uri(url, UriKind.Relative));

    private async Task<JsonElement> JsonAsync(string url)
    {
        var response = await GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    [Fact]
    public async Task Capture_views_are_empty_and_no_database_is_created()
    {
        (await JsonAsync("/api/sessions")).GetArrayLength().Should().Be(0);

        var page = await GetAsync("/");
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        (await page.Content.ReadAsStringAsync()).Should().Contain("No sessions found").And.Contain("--db");

        (await GetAsync("/dashboard")).StatusCode.Should().Be(HttpStatusCode.OK);
        Directory.EnumerateFiles(_root, "*.db", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task Dashboard_does_not_wait_for_the_internet()
    {
        var page = await (await GetAsync("/dashboard")).Content.ReadAsStringAsync();

        page.Should().NotContain("<script src").And.NotContain("<link rel=\"stylesheet\"", "a connection that hangs would hold up the page");
    }

    [Fact]
    public async Task Style_sheet_of_the_pages_is_part_of_the_tool()
    {
        var response = await GetAsync("/css/site.css");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/css");
    }

    [Theory]
    [InlineData("localhost", HttpStatusCode.OK)]
    [InlineData("localhost:9347", HttpStatusCode.OK)]
    [InlineData("127.0.0.1:80", HttpStatusCode.OK)]
    [InlineData("[::1]:9200", HttpStatusCode.OK)]
    [InlineData("evil.test", HttpStatusCode.BadRequest)]
    [InlineData("localhost.evil.test:9200", HttpStatusCode.BadRequest)]
    [InlineData("192.168.1.5:9200", HttpStatusCode.BadRequest)]
    public async Task Only_this_computer_is_accepted_as_host(string host, HttpStatusCode expected)
    {
        foreach (var url in new[] { "/api/projects", "/dashboard" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Relative));
            request.Headers.Host = host;
            (await _client!.SendAsync(request)).StatusCode.Should().Be(expected);
        }
    }

    [Theory]
    [InlineData("native")]
    [InlineData("native/binary?path=native/a.dll")]
    [InlineData("native/function?path=native/a.dll&address=0x10")]
    [InlineData("knowledge/native-binaries.json")]
    public async Task Folder_a_binary_came_from_stays_private(string part)
    {
        var text = (await JsonAsync("/api/projects/app/" + part)).GetRawText();

        text.Should().NotContain("jane").And.NotContain("Users");
        if (part == "native")
            text.Should().Contain("real.dll (stored as a.dll)");
    }

    [Fact]
    public async Task Addresses_are_those_of_the_report_and_none_is_left_out_in_silence()
    {
        var binary = await JsonAsync("/api/projects/app/native/binary?path=native/b.dll");

        binary.GetProperty("urls").EnumerateArray().Select(u => u.GetString()).Should().Equal("https://a.test/v1/x");
        binary.GetProperty("serverPaths").EnumerateArray().Select(u => u.GetProperty("url").GetString()).Should().Equal("/api/list", "/1.0/info");
        binary.GetProperty("serverPaths")[1].GetProperty("place").GetString().Should().Be("C.cs:3");
        binary.GetProperty("urlsLeftOut").GetInt32().Should().Be(1);
        binary.GetProperty("assemblies")[0].GetProperty("builtFor").GetString().Should().Be(".NET Framework 4.8");
        var page = await (await GetAsync("/dashboard")).Content.ReadAsStringAsync();
        page.Should().Contain("b.serverPaths").And.Contain("b.urlsLeftOut").And.Contain("b.assemblies");
    }

    [Fact]
    public async Task Native_findings_come_in_parts()
    {
        (await JsonAsync("/api/projects/app/native")).GetProperty("binaries").GetArrayLength().Should().Be(2);

        var binary = await JsonAsync("/api/projects/app/native/binary?path=native/a.dll");
        binary.GetRawText().Should().NotContain("secret_body", "the function list must stay small").And.NotContain("jane", "paths of the computer stay in the project");
        binary.GetProperty("functions")[0].GetProperty("name").GetString().Should().Be("go", "exported functions come first");
        var imports = binary.GetProperty("imports");
        imports.GetArrayLength().Should().Be(2, "library names differ only in case, and one symbol has no library");
        imports[0].GetProperty("names")[0].GetString().Should().Be("send");

        var function = await JsonAsync("/api/projects/app/native/function?path=native/a.dll&address=0x10");
        function.GetProperty("pseudocode").GetString().Should().Be("secret_body");
        function.GetProperty("name").GetString().Should().Be(Hostile);
        (await JsonAsync("/api/projects/app/native/function?path=native/a.dll&address=0x20")).GetProperty("name").GetString().Should().Be("go");
    }

    [Theory]
    [InlineData("/api/projects/web/native")]
    [InlineData("/api/projects/missing/native")]
    [InlineData("/api/projects/..%2Fapp/native")]
    [InlineData("/api/projects/app/native/binary?path=other")]
    [InlineData("/api/projects/app/native/function?path=native/a.dll&address=0x99")]
    public async Task Unknown_things_are_not_found(string path) =>
        (await GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotFound);

    [Fact]
    public async Task Unreadable_knowledge_is_reported_as_a_problem() =>
        (await JsonAsync("/api/projects/broken/native")).GetProperty("problems").GetArrayLength().Should().Be(1);

    [Fact]
    public async Task New_analysis_results_are_picked_up()
    {
        await JsonAsync("/api/projects/app/native");
        await File.WriteAllTextAsync(Path.Combine(Knowledge("app"), "native-binaries.json"), """{"binaries":[]}""");

        (await JsonAsync("/api/projects/app/native")).GetProperty("binaries").GetArrayLength().Should().Be(0);
    }
}
