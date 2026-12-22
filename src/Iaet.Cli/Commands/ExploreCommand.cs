// CA1303: CLI output strings are intentionally not localized.
#pragma warning disable CA1303

using System.CommandLine;
using Iaet.Explorer;

namespace Iaet.Cli.Commands;

internal static class ExploreCommand
{
    internal static Command Create()
    {
        var exploreCmd = new Command("explore", "Start the IAET Explorer web UI");

        var dbOption       = new Option<string?>("--db")      { Description = "Path to the SQLite catalog database (default: catalog.db in the current folder, if it exists). Without one, only project data is shown" };
        var portOption     = new Option<int>("--port")         { Description = "Port to listen on (default: 9200)", DefaultValueFactory = _ => 9200 };
        var projectsOption = new Option<string>("--projects")  { Description = "Path to projects directory", DefaultValueFactory = _ => Path.Combine(Directory.GetCurrentDirectory(), ".iaet-projects") };

        exploreCmd.Add(dbOption);
        exploreCmd.Add(portOption);
        exploreCmd.Add(projectsOption);

        exploreCmd.SetAction(async (parseResult) =>
        {
            var db           = parseResult.GetValue(dbOption);
            var port         = parseResult.GetValue(portOption);
            var projectsRoot = parseResult.GetValue(projectsOption) ?? Path.Combine(Directory.GetCurrentDirectory(), ".iaet-projects");

            var (dbPath, error) = ResolveDatabase(db, projectsRoot, Directory.GetCurrentDirectory());
            if (error is not null)
            {
                await Console.Error.WriteLineAsync($"Error: {error}").ConfigureAwait(false);
                return 1;
            }
            Console.WriteLine(dbPath is not null ? $"Capture database: {dbPath}"
                : db is null ? "No capture database (catalog.db) here, showing project data only."
                : $"Warning: database file not found: {db}. Showing project data only.");

            var app = ExplorerApp.Build(dbPath, port, projectsRoot);

            Console.WriteLine($"IAET Explorer running at http://localhost:{port}");
            Console.WriteLine($"Dashboard: http://localhost:{port}/dashboard");
            Console.WriteLine("Press Ctrl+C to stop.");

            await app.RunAsync().ConfigureAwait(false);
            return 0;
        });

        return exploreCmd;
    }

    /// <summary>
    /// The database to open, or null to go on without captures. Opening a path that does not exist would create a
    /// file, so that never happens. Without a database and without projects there is nothing to show.
    /// </summary>
    internal static (string? Path, string? Error) ResolveDatabase(string? requested, string projectsRoot, string currentDirectory)
    {
        var path = requested ?? Path.Combine(currentDirectory, "catalog.db");
        if (File.Exists(path))
            return (path, null);
        return Directory.Exists(projectsRoot)
            ? (null, null)
            : (null, $"nothing to show: database file not found: {path}, and projects folder not found: {projectsRoot}");
    }
}
