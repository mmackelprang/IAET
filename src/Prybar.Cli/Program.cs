using System.CommandLine;
using System.Globalization;
using System.Text;
using Prybar.Agents;
using Prybar.Android;
using Prybar.Capture;
using Prybar.Cookies;
using Prybar.Diagrams;
using Prybar.Catalog;
using Prybar.Cli;
using Prybar.Cli.Commands;
using Prybar.Core.Abstractions;
using Prybar.Core.Utilities;
using Prybar.Crawler;
using Prybar.Export;
using Prybar.Native;
using Prybar.Projects;
using Prybar.Replay;
using Prybar.Schema;
using Prybar.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

// The default on Windows is a legacy code page, which garbles names and box characters, most visibly when redirected
Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}",
                     standardErrorFromLevel: Serilog.Events.LogEventLevel.Verbose,
                     formatProvider: CultureInfo.InvariantCulture)
    .WriteTo.File("logs/prybar-.log", rollingInterval: RollingInterval.Day, formatProvider: CultureInfo.InvariantCulture)
    .CreateLogger();

// Watching appsettings.json means watching the whole working directory, which holds .prybar-projects. The many renames
// of a zword store there can crash the watcher and with it the process.
// The arguments are no settings, and no command takes one that it does not know: "-a=b" would end the program here with a
// stack trace, and an answer of an owner such as "contentRoot=x" would change it.
var host = Host.CreateDefaultBuilder(["--hostBuilder:reloadConfigOnChange=false"])
    .UseSerilog()
    .ConfigureServices((context, services) =>
    {
        var dbPath = context.Configuration["Prybar:DatabasePath"] ?? context.Configuration["Iaet:DatabasePath"] ?? "catalog.db";
        services.AddPrybarCapture();
        services.AddPrybarCatalog($"DataSource={dbPath}");
        services.AddPrybarSchema();
        services.AddPrybarReplay(options => options.WaitForRateLimit = true);
        services.AddPrybarExport();
        services.AddPrybarCrawler();

        var projectsRoot = StoredNames.FindProjectsFolder(Directory.GetCurrentDirectory());
        services.AddPrybarProjects(projectsRoot);
        services.AddPrybarSecrets(projectsRoot);
        services.AddPrybarAgents(projectsRoot);
        services.AddPrybarCookies(projectsRoot);
        services.AddPrybarDiagrams();
        services.AddPrybarAndroid();
        services.AddPrybarNative();
    })
    .Build();

try
{
    GitGuard.EnsureProjectsIgnored(Directory.GetCurrentDirectory());
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    await Console.Error.WriteLineAsync($"Warning: .gitignore could not be checked, so secrets of projects may not be ignored by git: {ex.Message}").ConfigureAwait(false);
}
if (StoredNames.ProjectsFolderWarning(Directory.GetCurrentDirectory()) is { } warning)
    await Console.Error.WriteLineAsync($"Warning: {warning}").ConfigureAwait(false);

var rootCommand = new RootCommand("Prybar - opens up applications and documents the APIs inside")
{
    CaptureCommand.Create(host.Services),
    CatalogCommand.Create(host.Services),
    StreamsCommand.Create(host.Services),
    SchemaCommand.Create(host.Services),
    ReplayCommand.Create(host.Services),
    ExportCommand.Create(host.Services),
    ImportCommand.Create(host.Services),
    CrawlCommand.Create(host.Services),
    ExploreCommand.Create(),
    InvestigateCommand.Create(host.Services),
    ProjectCommand.Create(host.Services),
    SecretsCommand.Create(host.Services),
    RoundCommand.Create(host.Services),
    CookiesCommand.Create(host.Services),
    DashboardCommand.Create(host.Services),
    ApkCommand.Create(host.Services),
    AnalyzeCommand.Create(host.Services),
    NativeCommand.Create(host.Services),
    SpecCommand.Create(host.Services),
    DoctorCommand.Create(host.Services),
};

return await CliRunner.RunAsync(rootCommand, args, host.Services.GetRequiredService<IProjectStore>(), Console.Error).ConfigureAwait(false);
