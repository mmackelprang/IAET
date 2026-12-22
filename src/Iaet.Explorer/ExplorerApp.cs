using Iaet.Catalog;
using Iaet.Core.Abstractions;
using Iaet.Explorer.Api;
using Iaet.Projects;
using Iaet.Replay;
using Iaet.Schema;
using Iaet.Export;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;

namespace Iaet.Explorer;

/// <summary>
/// Builds and configures the IAET Explorer web application.
/// </summary>
public static class ExplorerApp
{
    /// <summary>
    /// Builds a <see cref="WebApplication"/> configured with the IAET Explorer UI and API.
    /// </summary>
    /// <param name="dbPath">Path to the SQLite catalog database file, or null to show project data without captures.</param>
    /// <param name="port">The port to listen on (default 9200).</param>
    /// <param name="projectsRoot">Path to the projects directory (default ".iaet-projects").</param>
    /// <returns>A configured <see cref="WebApplication"/> ready to run.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1054:URI-like parameters should not be strings", Justification = "dbPath is a file path, not a URI")]
    public static WebApplication Build(string? dbPath, int port = 9200, string projectsRoot = ".iaet-projects")
    {
        if (dbPath is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);

        var builder = WebApplication.CreateBuilder();

        builder.WebHost.UseUrls($"http://localhost:{port}");
        return Build(builder, dbPath, projectsRoot);
    }

    internal static WebApplication Build(WebApplicationBuilder builder, string? dbPath, string projectsRoot)
    {
        // The host is the CLI, so the framework does not find the pages of this assembly on its own.
        builder.Services.AddRazorPages().AddApplicationPart(typeof(ExplorerApp).Assembly);
        if (dbPath is not null)
        {
            builder.Services.AddIaetCatalog($"DataSource={dbPath}");
        }
        else
        {
            builder.Services.AddSingleton<IEndpointCatalog, EmptyCatalog>();
            builder.Services.AddSingleton<IStreamCatalog, EmptyCatalog>();
        }
        builder.Services.AddIaetSchema();
        builder.Services.AddIaetReplay();
        builder.Services.AddIaetExport();
        builder.Services.AddIaetProjects(projectsRoot);

        var app = builder.Build();

        app.UseStaticFiles();
        app.UseRouting();
        app.MapRazorPages();

        SessionsApi.Map(app);
        EndpointsApi.Map(app);
        StreamsApi.Map(app);
        SchemaApi.Map(app);
        ReplayApi.Map(app);
        ExportApi.Map(app);
        ProjectsApi.Map(app);
        NativeApi.Map(app);

        // Serve dashboard SPA at /dashboard — embedded as a resource for global tool compatibility
        app.MapGet("/dashboard", () =>
        {
            using var stream = typeof(ExplorerApp).Assembly.GetManifestResourceStream("Iaet.Explorer.wwwroot.dashboard.html");
            if (stream is null)
                return Results.NotFound("dashboard.html not found as embedded resource.");

            using var reader = new StreamReader(stream);
            var html = reader.ReadToEnd();
            return Results.Content(html, "text/html");
        });

        return app;
    }
}
