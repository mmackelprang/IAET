// CA1303: CLI output strings are intentionally not localized.
#pragma warning disable CA1303

using System.CommandLine;
using System.Diagnostics;
using System.Text;
using Iaet.Core.Abstractions;
using Iaet.Core.Utilities;
using Microsoft.Extensions.DependencyInjection;

namespace Iaet.Cli.Commands;

internal static class DashboardCommand
{
    internal static Command Create(IServiceProvider services)
    {
        var cmd = new Command("dashboard", "Generate the static investigation dashboard (HTML file)");

        var projectOption = new Option<string?>("--project") { Description = "Project name (default: all projects)" };
        var openOption = new Option<bool>("--open") { Description = "Open the dashboard in the browser afterwards" };

        cmd.Add(projectOption);
        cmd.Add(openOption);

        cmd.SetAction(async (parseResult) =>
        {
            var project = parseResult.GetValue(projectOption);
            var open = parseResult.GetValue(openOption);

            using var scope = services.CreateScope();
            var projectStore = scope.ServiceProvider.GetRequiredService<IProjectStore>();

            string projectDir;
            if (project is not null)
            {
                var config = await projectStore.LoadAsync(project).ConfigureAwait(false);
                if (config is null)
                    throw new CliException($"Project '{project}' not found.");
                projectDir = projectStore.GetProjectDirectory(project);
            }
            else
            {
                // Root of all projects: parent of any single project directory
                projectDir = Path.GetDirectoryName(projectStore.GetProjectDirectory("_"))!;
            }

            var python = await FindPythonAsync().ConfigureAwait(false)
                ?? throw new CliException("Python 3 was not found. It is needed to generate the dashboard; run 'iaet doctor' to check the installed tools.");

            Console.WriteLine("Generating dashboard...");

            var (exitCode, log) = await RunScriptAsync(python, project is null ? null : projectDir).ConfigureAwait(false);
            if (exitCode != 0)
                throw new CliException($"Dashboard generation failed: {log}");

            Console.WriteLine(log);

            if (open)
            {
                var outputDir = project is not null
                    ? Path.Combine(projectDir, "output")
                    : Path.Combine(Directory.GetCurrentDirectory(), ".iaet-projects");
                var dashboardPath = Path.Combine(outputDir, "dashboard.html");

                if (File.Exists(dashboardPath))
                {
                    Process.Start(new ProcessStartInfo(dashboardPath) { UseShellExecute = true });
                    Console.WriteLine("Dashboard opened in browser.");
                }
            }
        });

        return cmd;
    }

    /// <summary>The generator is embedded, so the command works in any folder and as an installed tool.</summary>
    internal static string ReadScript()
    {
        using var stream = typeof(DashboardCommand).Assembly.GetManifestResourceStream("Iaet.Cli.generate-dashboard.py")
            ?? throw new InvalidOperationException("generate-dashboard.py is not embedded in this build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task<(int ExitCode, string Log)> RunScriptAsync(string python, string? projectDir)
    {
        var folder = Directory.CreateTempSubdirectory("iaet-dashboard-");
        try
        {
            var script = Path.Combine(folder.FullName, "generate-dashboard.py");
            await File.WriteAllTextAsync(script, ReadScript()).ConfigureAwait(false);

            var psi = new ProcessStartInfo(python)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
            };
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.ArgumentList.Add(script);
            if (projectDir is not null)
                psi.ArgumentList.Add(projectDir);

            using var proc = Process.Start(psi) ?? throw new CliException($"{python} could not be started.");
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync().ConfigureAwait(false);
            return (proc.ExitCode, (await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false)).Trim());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Windows installs name it python, and may have a python3 that only opens the Store, so each one is tried.</summary>
    private static async Task<string?> FindPythonAsync()
    {
        foreach (var name in (string[])["python3", "python"])
        {
            try
            {
                var version = await ToolProcess.RunAsync(name, "--version").ConfigureAwait(false);
                if (version.ExitCode == 0 && version.Log.StartsWith("Python 3", StringComparison.Ordinal))
                    return ToolLocator.Resolve(name);
            }
            catch (InvalidOperationException)
            {
                // Not installed under this name.
            }
        }
        return null;
    }
}
