// CA1303: CLI output strings are intentionally not localized.
#pragma warning disable CA1303

using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Prybar.Catalog;
using Prybar.Core.Abstractions;
using Prybar.Core.Utilities;
using Prybar.Export;
using Prybar.Export.Generators;
using Prybar.Native;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Commands;

internal static class ExportCommand
{
    // Maps subcommand name to canonical file name for --project output.
    // These are the names the dashboard generator expects in the output/ directory.
    private static readonly Dictionary<string, string> CanonicalNames = new(StringComparer.Ordinal)
    {
        ["report"] = "report.md",
        ["html"] = "report.html",
        ["openapi"] = "api.yaml",
        ["postman"] = "collection.json",
        ["csharp"] = "client.cs",
        ["har"] = "session.har",
        ["narrative"] = "narrative.md",
        ["client-prompt"] = "client-prompt.md",
    };

    private static string GetCanonicalName(string subcommandName)
        => CanonicalNames.GetValueOrDefault(subcommandName, $"{subcommandName}.txt");

    internal static Command Create(IServiceProvider services)
    {
        var exportCmd = new Command("export", "Export captured session data to various formats");

        var sessionIdOption = new Option<Guid>("--session-id") { Description = "Session ID", Required = true };
        var outputOption    = new Option<string?>("--output") { Description = "Output file path (default: stdout via -)", DefaultValueFactory = _ => "-" };
        var projectOption   = new Option<string?>("--project") { Description = "Write output to the project's output directory" };

        exportCmd.Add(CreateSubcommand("report",  "Generate a Markdown investigation report",   sessionIdOption, outputOption, projectOption, services,
            ctx => MarkdownReportGenerator.Generate(ctx), "Markdown report"));

        exportCmd.Add(CreateSubcommand("html",    "Generate a self-contained HTML report",       sessionIdOption, outputOption, projectOption, services,
            ctx => HtmlReportGenerator.Generate(ctx), "HTML report"));

        exportCmd.Add(CreateSubcommand("openapi", "Generate an OpenAPI 3.1 YAML specification", sessionIdOption, outputOption, projectOption, services,
            ctx => OpenApiGenerator.Generate(ctx), "OpenAPI spec"));

        exportCmd.Add(CreateSubcommand("postman", "Generate a Postman Collection v2.1.0 JSON",  sessionIdOption, outputOption, projectOption, services,
            ctx => PostmanGenerator.Generate(ctx), "Postman collection"));

        exportCmd.Add(CreateSubcommand("csharp",  "Generate a typed C# HTTP client",            sessionIdOption, outputOption, projectOption, services,
            ctx => CSharpClientGenerator.Generate(ctx), "C# client"));

        exportCmd.Add(CreateSubcommand("har",     "Generate a HAR 1.2 HTTP archive",            sessionIdOption, outputOption, projectOption, services,
            ctx => HarGenerator.Generate(ctx), "HAR archive"));

        exportCmd.Add(CreateSubcommand("narrative", "Generate investigation narrative report",
            sessionIdOption, outputOption, projectOption, services,
            ctx => InvestigationNarrativeGenerator.Generate(ctx), "Investigation narrative"));

        exportCmd.Add(CreateSubcommand("client-prompt", "Generate AI client generation prompt",
            sessionIdOption, outputOption, projectOption, services,
            ctx => ClientPromptGenerator.Generate(ctx), "Client generation prompt"));

        exportCmd.Add(CreateSmartClientPromptCmd(services));
        exportCmd.Add(CreateNativeReportCmd(services));
        exportCmd.Add(SpecCommand.CreateExportCmd(services));

        return exportCmd;
    }

    // ------------------------------------------------------------------

    private static Command CreateSubcommand(
        string name,
        string description,
        Option<Guid> sessionIdOption,
        Option<string?> outputOption,
        Option<string?> projectOption,
        IServiceProvider services,
        Func<ExportContext, string> generator,
        string formatName)
    {
        var cmd = new Command(name, description);
        cmd.Add(sessionIdOption);
        cmd.Add(outputOption);
        cmd.Add(projectOption);

        var subcommandName = name;
        cmd.SetAction(async (parseResult) =>
        {
            var sessionId   = parseResult.GetRequiredValue(sessionIdOption);
            var outputPath  = parseResult.GetValue(outputOption);
            var projectName = parseResult.GetValue(projectOption);

            await HandleExport(sessionId, outputPath, projectName, subcommandName, services, generator, formatName).ConfigureAwait(false);
        });

        return cmd;
    }

    private static async Task HandleExport(
        Guid sessionId,
        string? outputPath,
        string? projectName,
        string subcommandName,
        IServiceProvider services,
        Func<ExportContext, string> generator,
        string formatName)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        await db.Database.MigrateAsync().ConfigureAwait(false);
        var catalog        = scope.ServiceProvider.GetRequiredService<IEndpointCatalog>();
        var streamCatalog  = scope.ServiceProvider.GetRequiredService<IStreamCatalog>();
        var schemaInferrer = scope.ServiceProvider.GetRequiredService<ISchemaInferrer>();

        if (!await db.Sessions.AnyAsync(s => s.Id == sessionId).ConfigureAwait(false))
            throw new CliException($"Session {sessionId} not found. Run 'prybar catalog sessions' to list the sessions.");

        // When --project is specified, compute default output path in the project's output directory
        if (projectName is not null && (string.IsNullOrEmpty(outputPath) || outputPath == "-"))
        {
            var projectStore = scope.ServiceProvider.GetRequiredService<IProjectStore>();
            var projectConfig = await projectStore.LoadAsync(projectName).ConfigureAwait(false);
            if (projectConfig is null)
            {
                await Console.Error.WriteLineAsync($"Project '{projectName}' not found.").ConfigureAwait(false);
                return;
            }

            var projectDir = projectStore.GetProjectDirectory(projectName);
            var projectOutputDir = Path.Combine(projectDir, "output");
            Directory.CreateDirectory(projectOutputDir);

            // Write to the canonical name that the dashboard expects
            var canonicalName = GetCanonicalName(subcommandName);
            outputPath = Path.Combine(projectOutputDir, canonicalName);
        }

        var redactor = await CreateRedactorAsync(scope.ServiceProvider).ConfigureAwait(false);
        var ctx    = await ExportContext.LoadAsync(sessionId, catalog, streamCatalog, schemaInferrer, redactor).ConfigureAwait(false);
        var output = generator(ctx);

        if (!string.IsNullOrEmpty(outputPath) && outputPath != "-")
        {
            await File.WriteAllTextAsync(outputPath, output).ConfigureAwait(false);
            Console.WriteLine($"{formatName} written to {outputPath}");
            Console.WriteLine(DescribeRedaction(output, redactor));
        }
        else
        {
            Console.Write(output);
            await Console.Error.WriteLineAsync(DescribeRedaction(output, redactor)).ConfigureAwait(false);
        }
    }

    internal static Task<TrafficRedactor> CreateRedactorAsync(IServiceProvider services) =>
        TrafficRedactor.CreateAsync(services.GetService<ISecretsStore>());

    /// <summary>For files of a project: these do not say which session they are from, so the secrets of all are looked for.</summary>
    internal static async Task<TrafficRedactor> CreateRedactorForFilesAsync(IServiceProvider services)
    {
        var redactor = await CreateRedactorAsync(services).ConfigureAwait(false);
        if (services.GetService<CatalogDbContext>() is { } db)
        {
            // A project from an APK has no catalog, and this must not create one.
            if (!File.Exists(db.Database.GetDbConnection().DataSource))
                return redactor;
            await db.Database.MigrateAsync().ConfigureAwait(false);
        }
        return services.GetService<IEndpointCatalog>() is { } catalog && services.GetService<IStreamCatalog>() is { } streams
            ? await redactor.WithSecretsOfAsync(catalog, streams).ConfigureAwait(false)
            : redactor;
    }

    /// <summary>Says how much was hidden, and what a reader still has to check.</summary>
    internal static string DescribeRedaction(string output, TrafficRedactor redactor)
    {
        var count = TrafficRedactor.CountHidden(output);
        var ignored = redactor.IgnoredSecrets > 0 ? $" {redactor.IgnoredSecrets} stored secret(s) are not looked for, because they are too short or only the address of a server."
            : redactor.HasStoredSecrets ? ""
            : " No secrets are stored with 'prybar secrets set' in the projects of this folder.";
        return $"{count} {(count == 1 ? "place shows" : "places show")} that a credential was hidden. Numbers and ids show zeros instead, so 0 can stand for a hidden number.{ignored} Read the result before you share it: secrets without a known name or form, and personal data, are not hidden.";
    }

    private static Command CreateNativeReportCmd(IServiceProvider services)
    {
        var cmd = new Command("native-report", "Generate a readable Markdown document about the executables or application folder of a project");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        var outputOption = new Option<string?>("--output") { Description = "Output file path, or - for stdout (default: native-report.md in the project's output directory)" };
        cmd.Add(projectOption);
        cmd.Add(outputOption);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var project = parseResult.GetRequiredValue(projectOption);
            var outputPath = parseResult.GetValue(outputOption);

            using var scope = services.CreateScope();
            var projectStore = scope.ServiceProvider.GetRequiredService<IProjectStore>();
            var config = await projectStore.LoadAsync(project, ct).ConfigureAwait(false);
            if (config is null)
            {
                await Console.Error.WriteLineAsync($"Project '{project}' not found.").ConfigureAwait(false);
                return 1;
            }

            var projectDir = projectStore.GetProjectDirectory(project);
            var knowledge = await NativeKnowledge.LoadAsync(Path.Combine(projectDir, "knowledge"), ct).ConfigureAwait(false);
            if (knowledge is null)
                throw new CliException($"No native knowledge found. Run `prybar native analyze --project {project} --app <folder>` or `--binary <file>` first.");

            var redactor = await CreateRedactorForFilesAsync(scope.ServiceProvider).ConfigureAwait(false);
            var report = redactor.RemoveKnown(NativeReportGenerator.Generate(config.DisplayName, redactor.Redact(knowledge)));
            if (outputPath == "-")
            {
                Console.Write(report);
                await Console.Error.WriteLineAsync(DescribeRedaction(report, redactor)).ConfigureAwait(false);
                await WarnAboutProblemsAsync(knowledge).ConfigureAwait(false);
                return 0;
            }
            if (string.IsNullOrEmpty(outputPath))
            {
                Directory.CreateDirectory(Path.Combine(projectDir, "output"));
                outputPath = Path.Combine(projectDir, "output", "native-report.md");
            }
            await File.WriteAllTextAsync(outputPath, report, ct).ConfigureAwait(false);
            Console.WriteLine($"Native report written to {outputPath}");
            Console.WriteLine(DescribeRedaction(report, redactor));
            await WarnAboutProblemsAsync(knowledge).ConfigureAwait(false);
            Console.WriteLine(NativeReportGenerator.RedactionNotice);
            return 0;
        });

        return cmd;
    }

    // ------------------------------------------------------------------
    // Smart client prompt — adapts to project type (web, BLE, or hybrid).
    // Reads knowledge files from the project directory, includes all relevant
    // protocol sections based on what data exists.
    // ------------------------------------------------------------------

    /// <summary>
    /// Whether bluetooth.json shows that the target uses BLE. An empty analysis does not, and neither do findings with
    /// low confidence: the prompt must not ask for a BLE client because of a number that looks like a UUID.
    /// </summary>
    /// <returns>Whether it does, and the number of findings with low confidence.</returns>
    internal static async Task<(bool HasEvidence, int LowConfidence)> FindBleEvidenceAsync(string path)
    {
        if (!File.Exists(path))
            return (false, 0);

        using var knowledge = await JsonFile.ReadAsync<JsonDocument>(path).ConfigureAwait(false);
        if (knowledge is null || knowledge.RootElement.ValueKind != JsonValueKind.Object)
            return (false, 0);

        // The two values are counts and copies of what is in the others
        var sections = knowledge.RootElement.EnumerateObject()
            .Where(p => p.Name is not ("correlation" or "analyzedValues"))
            .ToList();
        var hasEvidence = sections.Exists(p => p.Value.ValueKind switch
            {
                JsonValueKind.Array => p.Value.EnumerateArray().Any(e => !IsLowConfidence(e)),
                JsonValueKind.Object => p.Value.EnumerateObject().Any(),
                _ => false,
            });
        return (hasEvidence, sections.Where(p => p.Value.ValueKind == JsonValueKind.Array)
            .Sum(p => p.Value.EnumerateArray().Count(IsLowConfidence)));
    }

    private static bool IsLowConfidence(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object
        && entry.TryGetProperty("confidence", out var confidence)
        && confidence.ValueKind == JsonValueKind.String
        && string.Equals(confidence.GetString(), "low", StringComparison.OrdinalIgnoreCase);

    private static Command CreateSmartClientPromptCmd(IServiceProvider services)
    {
        var cmd = new Command("smart-client-prompt", "Generate adaptive client prompt from project knowledge (web, BLE, native, or hybrid)");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        var langOption = new Option<string>("--language") { Description = "Target language (e.g. C#, Python, Kotlin, TypeScript)", DefaultValueFactory = _ => "C#" };
        cmd.Add(projectOption);
        cmd.Add(langOption);

        cmd.SetAction(async (parseResult) =>
        {
            var project = parseResult.GetRequiredValue(projectOption);
            var language = parseResult.GetValue(langOption)!;

            using var scope = services.CreateScope();
            var projectStore = scope.ServiceProvider.GetRequiredService<IProjectStore>();
            var config = await projectStore.LoadAsync(project).ConfigureAwait(false);
            if (config is null)
            {
                Console.WriteLine($"Project '{project}' not found.");
                return;
            }

            var projectDir = projectStore.GetProjectDirectory(project);
            var knowledgeDir = Path.Combine(projectDir, "knowledge");
            var outputDir = Path.Combine(projectDir, "output");
            Directory.CreateDirectory(outputDir);

            // Redacted as a whole before anything is cut off, because half a secret is not recognized.
            var redactor = await CreateRedactorForFilesAsync(scope.ServiceProvider).ConfigureAwait(false);
            async Task<string> ReadAsync(string directory, string file) =>
                redactor.RedactFile(file, await File.ReadAllTextAsync(Path.Combine(directory, file)).ConfigureAwait(false));

            // The files are pasted into the prompt, so a damaged one has to stop here.
            foreach (var file in (string[])["bluetooth.json", "endpoints.json", "protocols.json", "dependencies.json", "response-protocol.json", "network-analysis.json"])
            {
                var path = Path.Combine(knowledgeDir, file);
                if (File.Exists(path))
                    using (await JsonFile.ReadAsync<JsonDocument>(path).ConfigureAwait(false)) { }
            }

            // Detect what knowledge is available
            var blePath = Path.Combine(knowledgeDir, "bluetooth.json");
            var (hasBluetooth, unsureBle) = await FindBleEvidenceAsync(blePath).ConfigureAwait(false);
            var hasEndpoints = File.Exists(Path.Combine(knowledgeDir, "endpoints.json"));
            var hasProtocols = File.Exists(Path.Combine(knowledgeDir, "protocols.json"));
            var hasDependencies = File.Exists(Path.Combine(knowledgeDir, "dependencies.json"));
            var hasResponseProto = File.Exists(Path.Combine(knowledgeDir, "response-protocol.json"));
            var hasProtoSummary = File.Exists(Path.Combine(knowledgeDir, "protocol-summary.md"));
            var hasNetworkAnalysis = File.Exists(Path.Combine(knowledgeDir, "network-analysis.json"));
            var hasOpenApi = File.Exists(Path.Combine(outputDir, "api.yaml"));

            var native = await NativeKnowledge.LoadAsync(knowledgeDir).ConfigureAwait(false);

            var leftOut = !hasBluetooth && unsureBle > 0
                ? $"Left out {unsureBle} Bluetooth finding(s) with low confidence. Check them in {blePath} and correct \"confidence\" where they are right."
                : null;
            if (!hasBluetooth && !hasEndpoints && !hasOpenApi && native is null && leftOut is not null)
                throw new CliException($"Nothing to write a prompt from. {leftOut}");
            if (leftOut is not null)
                Console.WriteLine(leftOut);

            if (!hasBluetooth && !hasEndpoints && !hasOpenApi && native is null)
                throw new CliException("No knowledge found. Run analysis first (prybar apk analyze, prybar apk ble, prybar native analyze, or import captures).");

            // Determine project type
            var isBle = hasBluetooth;
            var isWeb = hasEndpoints || hasOpenApi;
            var projectType = (isBle, isWeb) switch
            {
                (true, true) => "hybrid (REST API + BLE)",
                (true, false) => "BLE device",
                (false, true) => "REST API",
                _ => "native application",
            };

            var sb = new StringBuilder();
            sb.AppendLine(CultureInfo.InvariantCulture, $"# Client Generation Request — {redactor.RedactText(config.DisplayName)}");
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"Generate a complete, production-ready **{language}** client for this {projectType}.");
            sb.AppendLine();

            // === BLE sections ===
            if (hasBluetooth)
            {
                sb.AppendLine("## BLE Protocol");
                sb.AppendLine();
                sb.AppendLine("Entries with confidence `low` are unverified numbers from the code. Do not build on them.");
                sb.AppendLine();
                sb.AppendLine("```json");
                sb.AppendLine(await ReadAsync(knowledgeDir, "bluetooth.json").ConfigureAwait(false));
                sb.AppendLine("```");
                sb.AppendLine();

                if (hasResponseProto)
                {
                    sb.AppendLine("## BLE Response Protocol");
                    sb.AppendLine();
                    sb.AppendLine("```json");
                    var protoContent = await ReadAsync(knowledgeDir, "response-protocol.json").ConfigureAwait(false);
                    const int maxLen = 10_000;
                    sb.AppendLine(protoContent.Length > maxLen
                        ? string.Concat(protoContent.AsSpan(0, maxLen), "\n... (truncated)")
                        : protoContent);
                    sb.AppendLine("```");
                    sb.AppendLine();
                }

                if (hasProtoSummary)
                {
                    sb.AppendLine("## BLE Protocol Summary");
                    sb.AppendLine();
                    sb.AppendLine(await ReadAsync(knowledgeDir, "protocol-summary.md").ConfigureAwait(false));
                    sb.AppendLine();
                }
            }

            // === REST API sections ===
            if (hasEndpoints)
            {
                sb.AppendLine("## API Endpoints");
                sb.AppendLine();
                sb.AppendLine("```json");
                sb.AppendLine(await ReadAsync(knowledgeDir, "endpoints.json").ConfigureAwait(false));
                sb.AppendLine("```");
                sb.AppendLine();
            }

            if (hasOpenApi)
            {
                sb.AppendLine("## OpenAPI Specification");
                sb.AppendLine();
                sb.AppendLine("```yaml");
                var yamlContent = await ReadAsync(outputDir, "api.yaml").ConfigureAwait(false);
                const int maxYaml = 8_000;
                sb.AppendLine(yamlContent.Length > maxYaml
                    ? string.Concat(yamlContent.AsSpan(0, maxYaml), "\n... (truncated)")
                    : yamlContent);
                sb.AppendLine("```");
                sb.AppendLine();
            }

            if (hasDependencies)
            {
                sb.AppendLine("## Auth Chains & Dependencies");
                sb.AppendLine();
                sb.AppendLine("```json");
                sb.AppendLine(await ReadAsync(knowledgeDir, "dependencies.json").ConfigureAwait(false));
                sb.AppendLine("```");
                sb.AppendLine();
            }

            if (hasProtocols)
            {
                sb.AppendLine("## Streaming Protocols");
                sb.AppendLine();
                sb.AppendLine("```json");
                sb.AppendLine(await ReadAsync(knowledgeDir, "protocols.json").ConfigureAwait(false));
                sb.AppendLine("```");
                sb.AppendLine();
            }

            if (hasNetworkAnalysis)
            {
                sb.AppendLine("## Network Architecture");
                sb.AppendLine();
                sb.AppendLine("```json");
                sb.AppendLine(await ReadAsync(knowledgeDir, "network-analysis.json").ConfigureAwait(false));
                sb.AppendLine("```");
                sb.AppendLine();
            }

            if (native is not null)
                sb.AppendLine(NativePromptSection.Generate(redactor.Redact(native)).TrimEnd().ReplaceLineEndings()).AppendLine();

            // === Requirements ===
            sb.AppendLine("## Client Requirements");
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Language: **{language}**");
            sb.AppendLine("- Async/await for all operations");
            sb.AppendLine("- Strongly-typed methods for every discovered command/endpoint");
            sb.AppendLine("- Event-driven architecture with typed callbacks for all response/notification types");

            if (isBle)
            {
                sb.AppendLine("- BLE connection lifecycle: scan, connect, discover services, enable notifications, handshake");
                sb.AppendLine("- Thread-safe BLE command queue (writes must be serialized)");
                sb.AppendLine("- Reconnection logic with exponential backoff");
            }

            if (isWeb)
            {
                sb.AppendLine("- Configurable base URL and authentication (API key, OAuth, cookies)");
                sb.AppendLine("- Retry logic with exponential backoff");
                sb.AppendLine("- Typed request/response models for all endpoints");
            }

            if (native is not null)
            {
                sb.AppendLine("- For native code: call only functions listed as exported, through the target language's native interface (P/Invoke, ctypes, JNI, ...)");
                sb.AppendLine("- Mark every native parameter or return type that comes from pseudocode as unconfirmed, and list the calls whose signature is not known instead of guessing it");
                if (native.Binaries.Any(b => b.Urls.Any(u => u.HttpMethod is not null)))
                    sb.AppendLine("- HTTP calls found in .NET or JavaScript code are inferred from the text of the code: mark their method, path, parameters and authentication as unconfirmed until traffic shows them");
                sb.AppendLine("- If the application exports no functions, describe what a client could use (command line, files, network) and what evidence is missing");
            }

            sb.AppendLine("- Proper error handling with typed exceptions");
            sb.AppendLine("- XML doc comments / docstrings on all public members");
            sb.AppendLine("- Follow idiomatic patterns for the target language");
            sb.AppendLine();
            sb.AppendLine("Generate the complete client code now.");

            var outputPath = Path.Combine(outputDir, "smart-client-prompt.md");
            var prompt = redactor.RemoveKnown(sb.ToString());
            await File.WriteAllTextAsync(outputPath, prompt).ConfigureAwait(false);
            Console.WriteLine($"Client prompt written to {outputPath} ({projectType})");
            Console.WriteLine(DescribeRedaction(prompt, redactor));
            if (native is not null)
            {
                await WarnAboutProblemsAsync(native).ConfigureAwait(false);
                Console.WriteLine(NativeReportGenerator.RedactionNotice);
            }
        });

        return cmd;
    }

    /// <summary>The document states these too, but it is easy to miss there.</summary>
    private static async Task WarnAboutProblemsAsync(NativeKnowledge knowledge)
    {
        foreach (var problem in knowledge.Problems)
            await Console.Error.WriteLineAsync($"Warning: {TerminalText.Escape(problem)}").ConfigureAwait(false);
        if (knowledge.Unfinished is { } unfinished)
            await Console.Error.WriteLineAsync($"Warning: {unfinished}").ConfigureAwait(false);
    }
}
