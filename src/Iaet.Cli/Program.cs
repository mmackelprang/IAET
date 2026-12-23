using System.CommandLine;
using System.Globalization;
using System.Text;
using Iaet.Agents;
using Iaet.Android;
using Iaet.Capture;
using Iaet.Cookies;
using Iaet.Diagrams;
using Iaet.Catalog;
using Iaet.Cli;
using Iaet.Cli.Commands;
using Iaet.Core.Abstractions;
using Iaet.Crawler;
using Iaet.Export;
using Iaet.Native;
using Iaet.Projects;
using Iaet.Replay;
using Iaet.Schema;
using Iaet.Secrets;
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
    .WriteTo.File("logs/iaet-.log", rollingInterval: RollingInterval.Day, formatProvider: CultureInfo.InvariantCulture)
    .CreateLogger();

// Watching appsettings.json means watching the whole working directory, which holds .iaet-projects. The many renames
// of a zword store there can crash the watcher and with it the process. The option goes first, so that it cannot be
// taken for the value of the last argument.
var host = Host.CreateDefaultBuilder(["--hostBuilder:reloadConfigOnChange=false", .. args])
    .UseSerilog()
    .ConfigureServices((context, services) =>
    {
        var dbPath = context.Configuration["Iaet:DatabasePath"] ?? "catalog.db";
        services.AddIaetCapture();
        services.AddIaetCatalog($"DataSource={dbPath}");
        services.AddIaetSchema();
        services.AddIaetReplay(options => options.WaitForRateLimit = true);
        services.AddIaetExport();
        services.AddIaetCrawler();

        var projectsRoot = Path.Combine(Directory.GetCurrentDirectory(), ".iaet-projects");
        services.AddIaetProjects(projectsRoot);
        services.AddIaetSecrets(projectsRoot);
        services.AddIaetAgents(projectsRoot);
        services.AddIaetCookies(projectsRoot);
        services.AddIaetDiagrams();
        services.AddIaetAndroid();
        services.AddIaetNative();
    })
    .Build();

var rootCommand = new RootCommand("IAET - Internal API Extraction Toolkit")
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
    DoctorCommand.Create(host.Services),
};

return await CliRunner.RunAsync(rootCommand, args, host.Services.GetRequiredService<IProjectStore>(), Console.Error).ConfigureAwait(false);
