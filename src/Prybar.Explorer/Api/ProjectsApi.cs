using System.Text.RegularExpressions;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Export;
using Prybar.Projects;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Explorer.Api;

/// <summary>
/// Minimal API endpoints for project browsing and management.
/// </summary>
internal static partial class ProjectsApi
{
    internal static void Map(IEndpointRouteBuilder app)
    {
        // List projects (summary view); archived ones only on request
        app.MapGet("/api/projects", async (IProjectStore store, HttpContext context, bool includeArchived = false) =>
        {
            var projects = await store.ListAsync().ConfigureAwait(false);
            var redactor = await RedactorAsync(context).ConfigureAwait(false);
            return Results.Ok(projects.Where(p => includeArchived || p.Status != ProjectStatus.Archived).Select(redactor.Redact).Select(p => new
            {
                p.Name,
                p.DisplayName,
                p.Status,
                p.TargetType,
                p.CurrentRound,
                p.LastActivityAt,
                Url = p.EntryPoints.Count > 0 ? p.EntryPoints[0].Url : null,
            }));
        });

        // Get single project details
        app.MapGet("/api/projects/{name}", async (string name, IProjectStore store, HttpContext context) =>
        {
            if (!IsValidFileName(name)) return Results.BadRequest("Invalid project name");
            var config = await store.LoadAsync(name).ConfigureAwait(false);
            return config is null ? Results.NotFound() : Results.Ok((await RedactorAsync(context).ConfigureAwait(false)).Redact(config));
        });

        // List available files for a project
        app.MapGet("/api/projects/{name}/files", (string name, IProjectStore store) =>
        {
            if (!IsValidFileName(name)) return Results.BadRequest("Invalid project name");
            var dir = store.GetProjectDirectory(name);
            if (!Directory.Exists(dir))
                return Results.NotFound();

            var knowledge = Directory.Exists(Path.Combine(dir, "knowledge"))
                ? Directory.GetFiles(Path.Combine(dir, "knowledge"), "*.json").Select(Path.GetFileName).ToList()
                : new List<string?>();

            var output = Directory.Exists(Path.Combine(dir, "output"))
                ? Directory.GetFiles(Path.Combine(dir, "output")).Select(Path.GetFileName).ToList()
                : new List<string?>();

            var diagrams = Directory.Exists(Path.Combine(dir, "output", "diagrams"))
                ? Directory.GetFiles(Path.Combine(dir, "output", "diagrams"), "*.mmd").Select(Path.GetFileName).ToList()
                : new List<string?>();

            return Results.Ok(new { knowledge, output, diagrams });
        });

        // Get project knowledge file
        app.MapGet("/api/projects/{name}/knowledge/{file}", async (string name, string file, IProjectStore store, HttpContext context) =>
        {
            if (!IsValidFileName(name)) return Results.BadRequest("Invalid project name");
            if (!IsValidFileName(file))
                return Results.BadRequest("Invalid file name.");

            var dir = store.GetProjectDirectory(name);
            var path = Path.Combine(dir, "knowledge", file);
            if (!File.Exists(path))
                return Results.NotFound();

            var content = await ReadAsync(path, context).ConfigureAwait(false);
            return Results.Content(SourcePath().Replace(content, "$1null"), "application/json");
        });

        // Get project output file (narrative.md, api.yaml, client-prompt.md, etc.)
        app.MapGet("/api/projects/{name}/output/{file}", async (string name, string file, IProjectStore store, HttpContext context) =>
        {
            if (!IsValidFileName(name)) return Results.BadRequest("Invalid project name");
            if (!IsValidFileName(file))
                return Results.BadRequest("Invalid file name.");

            var dir = store.GetProjectDirectory(name);
            var path = Path.Combine(dir, "output", file);
            if (!File.Exists(path))
                return Results.NotFound();

            var content = await ReadAsync(path, context).ConfigureAwait(false);
            var contentType = file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "application/json"
                : file.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) ? "text/yaml"
                : file.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? "text/plain"
                : "text/plain";
            return Results.Content(content, contentType);
        });

        // Get diagram file
        app.MapGet("/api/projects/{name}/diagrams/{file}", async (string name, string file, IProjectStore store, HttpContext context) =>
        {
            if (!IsValidFileName(name)) return Results.BadRequest("Invalid project name");
            if (!IsValidFileName(file))
                return Results.BadRequest("Invalid file name.");

            var dir = store.GetProjectDirectory(name);
            var path = Path.Combine(dir, "output", "diagrams", file);
            if (!File.Exists(path))
                return Results.NotFound();

            var content = await ReadAsync(path, context).ConfigureAwait(false);
            return Results.Content(content, "text/plain");
        });

        // Update project status
        app.MapPost("/api/projects/{name}/status", async (string name, StatusUpdate update, IProjectStore store, HttpContext context) =>
        {
            if (!IsValidFileName(name)) return Results.BadRequest("Invalid project name");
            var config = await store.LoadAsync(name).ConfigureAwait(false);
            if (config is null)
                return Results.NotFound();

            if (!Enum.TryParse<ProjectStatus>(update.Status, ignoreCase: true, out var status) || !Enum.IsDefined(status))
                return Results.BadRequest($"Invalid status: {update.Status}");

            var updated = config with { Status = status, LastActivityAt = DateTimeOffset.UtcNow };
            await store.SaveAsync(updated).ConfigureAwait(false);
            return Results.Ok((await RedactorAsync(context).ConfigureAwait(false)).Redact(updated));
        });
    }

    private static Task<TrafficRedactor> RedactorAsync(HttpContext context) =>
        context.RequestServices.GetRequiredService<RedactedCatalog>().CreateForFilesAsync(context.RequestAborted);

    /// <summary>Reads a file without the credentials in it, also when an earlier version of Prybar or an agent wrote them.</summary>
    private static async Task<string> ReadAsync(string path, HttpContext context) =>
        (await RedactorAsync(context).ConfigureAwait(false))
            .RedactFile(Path.GetFileName(path), await File.ReadAllTextAsync(path, context.RequestAborted).ConfigureAwait(false));

    /// <summary>Where a binary was copied from on this computer. Works on the text, so a damaged file is covered too.</summary>
    [GeneratedRegex("""("sourcePath"\s*:\s*)"(?:[^"\\]|\\.)*(?:"|\\?$)""", RegexOptions.IgnoreCase)]
    private static partial Regex SourcePath();

    /// <summary>
    /// Validates that a file name does not contain path traversal characters.
    /// </summary>
    internal static bool IsValidFileName(string fileName) =>
        ProjectNames.IsValid(fileName);

    /// <summary>Status update request body.</summary>
    internal sealed record StatusUpdate(string Status);
}
