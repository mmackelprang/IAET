// CA1303: CLI output strings are intentionally not localized.
#pragma warning disable CA1303

using System.CommandLine;
using Prybar.Catalog;
using Prybar.Core.Utilities;
using Prybar.Explorer;

namespace Prybar.Cli.Commands;

internal static class ExploreCommand
{
    internal static Command Create()
    {
        var exploreCmd = new Command("explore", "Start the Prybar Explorer web UI");

        var dbOption       = new Option<string?>("--db")      { Description = "Path to the SQLite catalog database (default: catalog.db in the current folder, if it exists). Without one, only project data is shown" };
        var portOption     = new Option<int>("--port")         { Description = "Port to listen on (default: 9200)", DefaultValueFactory = _ => 9200 };
        var projectsOption = new Option<string>("--projects")  { Description = "Path to projects directory", DefaultValueFactory = _ => StoredNames.FindProjectsFolder(Directory.GetCurrentDirectory()) };

        exploreCmd.Add(dbOption);
        exploreCmd.Add(portOption);
        exploreCmd.Add(projectsOption);

        exploreCmd.SetAction(async (parseResult) =>
        {
            var db           = parseResult.GetValue(dbOption);
            var port         = parseResult.GetValue(portOption);
            var projectsRoot = parseResult.GetValue(projectsOption) ?? StoredNames.FindProjectsFolder(Directory.GetCurrentDirectory());

            var source = ResolveDatabase(db, projectsRoot, Directory.GetCurrentDirectory());
            if (source.Error is not null)
            {
                await Console.Error.WriteLineAsync($"Error: {source.Error}").ConfigureAwait(false);
                return 1;
            }
            Console.WriteLine(source.Notice);

            var app = ExplorerApp.Build(source.Path, port, projectsRoot);

            Console.WriteLine($"Prybar Explorer running at http://localhost:{port}");
            Console.WriteLine($"Dashboard: http://localhost:{port}/dashboard");
            Console.WriteLine("Press Ctrl+C to stop.");

            await app.RunAsync().ConfigureAwait(false);
            return 0;
        });

        return exploreCmd;
    }

    /// <summary>The database to open, or null to show project data only; what to tell the user; or why nothing can be shown.</summary>
    internal sealed record CaptureSource(string? Path, string? Notice, string? Error);

    /// <summary>
    /// Opening a path that does not exist would create a file, and opening one that is not a catalog makes every
    /// capture view fail, so neither happens. Without a database and without projects there is nothing to show.
    /// </summary>
    internal static CaptureSource ResolveDatabase(string? requested, string projectsRoot, string currentDirectory)
    {
        var path = requested ?? Path.Combine(currentDirectory, "catalog.db");
        var problem = $"database file not found: {path}";
        if (File.Exists(path))
        {
            if (CatalogFile.FindProblem(path) is not { } reason)
                return new CaptureSource(path, $"Capture database: {path}", null);
            problem = $"{path} is not a capture database this version can read ({TerminalText.Escape(reason)}). The file was not changed. If an older version of Prybar made it, name it catalog.db and run prybar catalog sessions in its folder, which updates the tables";
        }
        if (!Directory.Exists(projectsRoot))
            return new CaptureSource(null, null, $"nothing to show: {problem}, and projects folder not found: {projectsRoot}");
        return new CaptureSource(null, requested is null && !File.Exists(path)
            ? "No capture database (catalog.db) here, showing project data only."
            : $"Warning: {problem}. Showing project data only.", null);
    }
}
