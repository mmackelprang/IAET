using Iaet.Catalog;
using Iaet.Core.Abstractions;
using Iaet.Explorer.Api;
using Iaet.Projects;
using Iaet.Replay;
using Iaet.Schema;
using Iaet.Secrets;
using Iaet.Export;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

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

        // Without this, every settings file in the working directory is watched for changes, and a folder that disappears there can end the process.
        var builder = WebApplication.CreateBuilder(["--hostBuilder:reloadConfigOnChange=false"]);
        // A failed start, such as a port in use, reaches the caller as an exception; the log would add its stack trace.
        builder.Logging.AddFilter("Microsoft.Extensions.Hosting.Internal.Host", LogLevel.None);

        builder.WebHost.UseUrls($"http://localhost:{port}");
        return Build(builder, dbPath, projectsRoot);
    }

    internal static WebApplication Build(WebApplicationBuilder builder, string? dbPath, string projectsRoot)
    {
        // Captures are private, and a web page elsewhere can point its own host name at this computer to read them
        // (DNS rebinding). So only the names of this computer are accepted.
        builder.Services.Configure<HostFilteringOptions>(options =>
        {
            options.AllowedHosts = ["localhost", "127.0.0.1", "[::1]"];
            options.AllowEmptyHosts = false;
        });
        // The host is the CLI, so the framework does not find the pages of this assembly on its own.
        builder.Services.AddRazorPages().AddApplicationPart(typeof(ExplorerApp).Assembly);
        if (dbPath is not null)
        {
            builder.Services.AddIaetCatalog(CatalogFile.ConnectionString(dbPath));
        }
        else
        {
            builder.Services.TryAddSingleton<IEndpointCatalog, EmptyCatalog>();
            builder.Services.TryAddSingleton<IStreamCatalog, EmptyCatalog>();
        }
        builder.Services.AddIaetSchema();
        builder.Services.AddIaetReplay();
        builder.Services.AddIaetExport();
        builder.Services.AddIaetProjects(projectsRoot);
        builder.Services.AddIaetSecrets(projectsRoot);
        builder.Services.AddSingleton<LearnedSecrets>();
        builder.Services.AddScoped<RedactedCatalog>();

        var app = builder.Build();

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

        // Static files are embedded, because the global tool has no wwwroot folder and the current folder is the user's.
        app.MapGet("/dashboard", () => Embedded("dashboard.html", "text/html"));
        app.MapGet("/css/site.css", () => Embedded("css.site.css", "text/css"));

        return app;
    }

    private static IResult Embedded(string name, string contentType) =>
        typeof(ExplorerApp).Assembly.GetManifestResourceStream("Iaet.Explorer.wwwroot." + name) is { } stream
            ? Results.Stream(stream, contentType + "; charset=utf-8")
            : Results.NotFound(name + " not found as embedded resource.");
}
