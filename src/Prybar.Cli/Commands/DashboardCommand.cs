// CA1303: CLI output strings are intentionally not localized.
#pragma warning disable CA1303

using System.CommandLine;
using System.Diagnostics;
using System.Text;
using Prybar.Core.Abstractions;
using Prybar.Core.Utilities;
using Prybar.Export;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Commands;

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
                ?? throw new CliException("Python 3 was not found. It is needed to generate the dashboard; run 'prybar doctor' to check the installed tools.");

            Console.WriteLine("Generating dashboard...");

            var redactor = await ExportCommand.CreateRedactorForFilesAsync(scope.ServiceProvider).ConfigureAwait(false);
            var dashboardPath = Path.Combine(project is null ? projectDir : Path.Combine(projectDir, "output"), "dashboard.html");
            var root = project is null ? projectDir : Path.GetDirectoryName(projectDir)!;
            var (html, log) = await GenerateAsync(python, root, project, redactor).ConfigureAwait(false);

            Directory.CreateDirectory(Path.GetDirectoryName(dashboardPath)!);
            await File.WriteAllTextAsync(dashboardPath, html).ConfigureAwait(false);

            if (log.Length > 0)
                Console.WriteLine(log);
            Console.WriteLine($"Dashboard: {dashboardPath} ({html.Length / 1024}KB)");
            Console.WriteLine(ExportCommand.DescribeRedaction(html, redactor));

            if (open)
            {
                Process.Start(new ProcessStartInfo(Path.GetFullPath(dashboardPath)) { UseShellExecute = true });
                Console.WriteLine("Dashboard opened in browser.");
            }
        });

        return cmd;
    }

    /// <summary>The generator is embedded, so the command works in any folder and as an installed tool.</summary>
    internal static string ReadScript()
    {
        using var stream = typeof(DashboardCommand).Assembly.GetManifestResourceStream("Prybar.Cli.generate-dashboard.py")
            ?? throw new InvalidOperationException("generate-dashboard.py is not embedded in this build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Copies what the generator reads, without credentials. Captures are not copied: the generator only lists their
    /// names and sizes.
    /// </summary>
    internal static async Task CopyRedactedAsync(string projectDir, string targetDir, TrafficRedactor redactor)
    {
        foreach (var (folder, pattern) in ((string, string)[])[("", "project.json"), ("knowledge", "*.json"), ("cookies", "*.json"), ("output", "*.md"), ("output", "api.yaml"), ("output/diagrams", "*.mmd")])
        {
            var source = Path.Combine(projectDir, folder);
            if (!Directory.Exists(source))
                continue;
            Directory.CreateDirectory(Path.Combine(targetDir, folder));
            foreach (var file in Directory.EnumerateFiles(source, pattern))
            {
                var name = Path.GetFileName(file);
                var content = await File.ReadAllTextAsync(file).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(targetDir, folder, name), redactor.RedactFile(name, content)).ConfigureAwait(false);
            }
        }
    }

    private static async Task<(string Html, string Log)> GenerateAsync(string python, string root, string? project, TrafficRedactor redactor)
    {
        var folder = Directory.CreateTempSubdirectory("prybar-dashboard-");
        try
        {
            var script = Path.Combine(folder.FullName, "generate-dashboard.py");
            await File.WriteAllTextAsync(script, ReadScript()).ConfigureAwait(false);

            // The name that the generator looks for in the current folder.
            var copies = Path.Combine(folder.FullName, ".prybar-projects");
            Directory.CreateDirectory(copies);
            foreach (var directory in project is not null ? [Path.Combine(root, project)] : Directory.Exists(root) ? Directory.GetDirectories(root) : [])
                await CopyRedactedAsync(directory, Path.Combine(copies, Path.GetFileName(directory)), redactor).ConfigureAwait(false);

            var psi = new ProcessStartInfo(python)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                WorkingDirectory = folder.FullName,
            };
            psi.Environment["PRYBAR_CAPTURES_ROOT"] = Path.GetFullPath(root);
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.ArgumentList.Add(script);
            if (project is not null)
                psi.ArgumentList.Add(Path.Combine(copies, project));

            using var proc = Process.Start(psi) ?? throw new CliException($"{python} could not be started.");
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync().ConfigureAwait(false);
            var log = (await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false)).Trim();
            if (proc.ExitCode != 0)
                throw new CliException($"Dashboard generation failed: {log}");

            var html = await File.ReadAllTextAsync(Path.Combine(copies, project is null ? "" : Path.Combine(project, "output"), "dashboard.html")).ConfigureAwait(false);
            // The generator ends with the path of its file, which is only the copy.
            return (html, string.Join(Environment.NewLine, log.Split('\n', StringSplitOptions.TrimEntries).Where(l => !l.StartsWith("Dashboard:", StringComparison.Ordinal))));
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
