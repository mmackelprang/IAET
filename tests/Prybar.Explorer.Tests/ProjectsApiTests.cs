using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Projects;
using Prybar.Schema;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Explorer.Tests;

public sealed class ProjectsApiTests : IAsyncLifetime
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("prybar-api-");
    private WebApplication? _app;
    private HttpClient? _client;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddPrybarProjects(_dir.FullName);
        builder.Services.AddPrybarSchema();
        builder.Services.AddSingleton<IEndpointCatalog, EmptyCatalog>();
        builder.Services.AddSingleton<IStreamCatalog, EmptyCatalog>();
        builder.Services.AddSingleton<LearnedSecrets>();
        builder.Services.AddScoped<RedactedCatalog>();
        _app = builder.Build();
        Api.ProjectsApi.Map(_app);
        await _app.StartAsync();
        _client = _app.GetTestClient();

        var store = _app.Services.GetRequiredService<IProjectStore>();
        foreach (var name in new[] { "current", "old" })
            await store.CreateAsync(new ProjectConfig { Name = name, DisplayName = name, TargetType = TargetType.Android, EntryPoints = [] });
        await store.ArchiveAsync("old");
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
        _dir.Delete(recursive: true);
    }

    private async Task<List<JsonElement>> ListAsync(string query = "") =>
        (await _client!.GetFromJsonAsync<List<JsonElement>>(new Uri("/api/projects" + query, UriKind.Relative)))!;

    [Fact]
    public async Task Archived_projects_are_listed_only_on_request()
    {
        (await ListAsync()).Select(p => p.GetProperty("name").GetString()).Should().Equal("current");
        (await ListAsync("?includeArchived=true")).Select(p => p.GetProperty("name").GetString()).Should().BeEquivalentTo("current", "old");
    }

    [Fact]
    public async Task Status_and_target_type_are_names()
    {
        var old = (await ListAsync("?includeArchived=true")).Single(p => p.GetProperty("name").GetString() == "old");

        old.GetProperty("status").GetString().Should().Be("Archived");
        old.GetProperty("targetType").GetString().Should().Be("Android");
    }

    [Fact]
    public async Task A_status_that_does_not_exist_is_refused()
    {
        var response = await _client!.PostAsJsonAsync(new Uri("/api/projects/current/status", UriKind.Relative), new { status = "99" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
