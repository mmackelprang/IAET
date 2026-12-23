// CA1303: CLI output strings are intentionally not localized.
#pragma warning disable CA1303

using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Iaet.Core.Abstractions;
using Iaet.Core.Models;
using Iaet.Core.Utilities;
using Iaet.Native;
using Iaet.Native.Zword;
using Microsoft.Extensions.DependencyInjection;

namespace Iaet.Cli.Commands;

/// <summary>
/// <c>iaet native</c> — native binary analysis (APK <c>lib/*.so</c>, desktop executables, firmware blobs).
/// Static providers always run; zword or Ghidra adds functions and pseudocode when installed.
/// </summary>
internal static class NativeCommand
{
    private static readonly JsonSerializerOptions JsonOptions = NativeBinaryAnalyzer.JsonOptions;

    internal const string KnowledgeFile = NativeKnowledge.BinariesFile;
    internal const string UnknownsFile = NativeKnowledge.UnknownsFile;

    internal static Command Create(IServiceProvider services)
    {
        var cmd = new Command("native", "Native binary analysis (ELF/PE/Mach-O, APK native libraries, zword or Ghidra)");
        cmd.Add(CreateAnalyzeCmd(services));
        cmd.Add(CreateSearchCmd(services));
        cmd.Add(CreateFunctionCmd(services));
        return cmd;
    }

    private static Command CreateAnalyzeCmd(IServiceProvider services)
    {
        var analyzeCmd = new Command("analyze", "Analyze native binaries: auto-discovers APK lib/*.so, or takes explicit --binary paths or an application folder with --app");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        var binaryOption = new Option<FileInfo[]>("--binary") { Description = "Binary file(s) to analyze (repeatable). Default: native libraries found under the project's apk/ directory", AllowMultipleArgumentsPerToken = true };
        var appOption = new Option<DirectoryInfo?>("--app") { Description = "Application folder: list and classify every file, then analyze the native ones, main programs first" };
        var maxFilesOption = InRange(new Option<int>("--max-files") { Description = "With --app, the maximum number of native files to analyze (0 only lists the files). Files over it keep earlier results when they are unchanged", DefaultValueFactory = _ => AppInventoryScanner.DefaultMaxFiles }, 0, int.MaxValue);
        var engineOption = new Option<NativeEngine>("--engine") { Description = "Decompiler engine: auto (zword if found, else Ghidra, else static only), zword, ghidra, or none", DefaultValueFactory = _ => NativeEngine.Auto };
        engineOption.Validators.Add(RejectNumericEngine);
        var zwordPathOption = CreateZwordPathOption();
        var zwordTimeoutOption = CreateZwordTimeoutOption();
        var ghidraPathOption = new Option<string?>("--ghidra-path") { Description = "Ghidra install dir or analyzeHeadless path (default: IAET_GHIDRA_PATH / GHIDRA_INSTALL_DIR / PATH)" };
        var noGhidraOption = new Option<bool>("--no-ghidra") { Description = "Never use Ghidra, even as the fallback when zword fails" };
        var decompileOption = new Option<bool>("--decompile") { Description = "Export decompiled pseudocode per function (requires zword or Ghidra)" };
        var maxFunctionsOption = new Option<int>("--max-functions") { Description = "Maximum functions to keep per binary", DefaultValueFactory = _ => 2000 };
        var noCacheOption = new Option<bool>("--no-cache") { Description = "Analyze again: ignore cached results, and give zword an empty temporary store" };
        var languageOption = new Option<string?>("--language") { Description = "Ghidra language id override when auto-detection picks the wrong processor (e.g. ARM:LE:32:v8)" };
        var timeoutOption = InRange(new Option<int>("--ghidra-timeout") { Description = "Wall-clock budget per binary for the Ghidra run, in minutes", DefaultValueFactory = _ => 30 }, 1, MaxTimeoutMinutes);

        analyzeCmd.Add(projectOption);
        analyzeCmd.Add(binaryOption);
        analyzeCmd.Add(appOption);
        analyzeCmd.Add(maxFilesOption);
        analyzeCmd.Add(engineOption);
        analyzeCmd.Add(zwordPathOption);
        analyzeCmd.Add(zwordTimeoutOption);
        analyzeCmd.Add(ghidraPathOption);
        analyzeCmd.Add(noGhidraOption);
        analyzeCmd.Add(decompileOption);
        analyzeCmd.Add(maxFunctionsOption);
        analyzeCmd.Add(noCacheOption);
        analyzeCmd.Add(languageOption);
        analyzeCmd.Add(timeoutOption);

        analyzeCmd.SetAction(async (parseResult, ct) =>
        {
            var project = parseResult.GetRequiredValue(projectOption);
            var binaries = parseResult.GetValue(binaryOption) ?? [];
            var appFolder = parseResult.GetValue(appOption);
            var maxFiles = parseResult.GetValue(maxFilesOption);
            var options = new NativeAnalysisOptions
            {
                Engine = parseResult.GetValue(engineOption),
                ZwordPath = parseResult.GetValue(zwordPathOption),
                ZwordTimeout = TimeSpan.FromMinutes(parseResult.GetValue(zwordTimeoutOption)),
                GhidraPath = parseResult.GetValue(ghidraPathOption),
                UseGhidra = !parseResult.GetValue(noGhidraOption),
                Decompile = parseResult.GetValue(decompileOption),
                MaxFunctions = parseResult.GetValue(maxFunctionsOption),
                UseCache = !parseResult.GetValue(noCacheOption),
                GhidraLanguageId = parseResult.GetValue(languageOption),
                GhidraTimeout = TimeSpan.FromMinutes(parseResult.GetValue(timeoutOption)),
            };
            if (options is { Engine: NativeEngine.Ghidra, UseGhidra: false })
                throw new CliException("--engine ghidra and --no-ghidra contradict each other.");
            if (appFolder is not null && binaries.Length > 0)
                throw new CliException("Use either --app or --binary, not both.");
            if (appFolder?.Exists == false)
                throw new CliException($"Folder not found: {appFolder.FullName}. Nothing was analyzed.");

            using var scope = services.CreateScope();
            var projectStore = scope.ServiceProvider.GetRequiredService<IProjectStore>();
            var config = await projectStore.LoadAsync(project, ct).ConfigureAwait(false);
            if (config is null)
            {
                Console.WriteLine($"Project '{project}' not found.");
                return 0;
            }

            var projectDir = projectStore.GetProjectDirectory(project);
            var nativeDir = Path.Combine(projectDir, "native");
            Directory.CreateDirectory(nativeDir);
            options = options with { WorkDirectory = Path.Combine(nativeDir, "work") };

            using var appLock = appFolder is null ? null : KnowledgeLock.AcquireForApp(nativeDir);

            // Both files are merged and written back at the end, so a damaged one is found before the work, not after it.
            var knowledgeDir = Path.Combine(projectDir, "knowledge");
            var knowledgePath = Path.Combine(knowledgeDir, KnowledgeFile);
            var unknownsPath = Path.Combine(knowledgeDir, UnknownsFile);
            AppInventory? earlierInventory = null;
            List<NativeBinaryInfo> existing;
            try
            {
                existing = await ReadBinariesAsync(knowledgePath, ct).ConfigureAwait(false);
                await ReadUnknownsAsync(unknownsPath, ct).ConfigureAwait(false);
                if (appFolder is not null)
                    earlierInventory = await KnowledgeReader.ReadObjectAsync<AppInventory>(Path.Combine(knowledgeDir, NativeKnowledge.InventoryFile), ct).ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                throw new CliException($"{ex.Message}{Environment.NewLine}Repair the file in {knowledgeDir} or move it away, then run this again. Nothing was analyzed or changed.", ex);
            }

            var copies = new NativeBinaryCopies(projectDir, existing);
            var targets = new List<(string Path, string? Abi)>();
            NativeAppRun? app = null;
            if (appFolder is not null)
            {
                try
                {
                    var folder = NativeAppRun.RealPath(appFolder.FullName);
                    if (NativeAppRun.IsProjectData(folder, projectDir))
                        throw new CliException($"{appFolder.FullName} holds IAET's own project data. Pass the folder where the application is installed.");
                    app = NativeAppRun.Start(folder, projectDir, maxFiles, earlierInventory, existing, ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new CliException($"Cannot read {appFolder.FullName}: {ex.Message}", ex);
                }
                targets.AddRange(app.Copies.Select(c => (c, (string?)null)));
                Console.WriteLine(TerminalText.Escape(app.Describe(), keepLines: true));
            }
            else if (binaries.Length > 0)
            {
                foreach (var b in binaries.OrderByDescending(copies.IsOwn))
                {
                    if (!b.Exists)
                        throw new CliException($"Binary not found: {b.FullName}. Nothing was analyzed.");
                    // Copy into the project so the analysis stays reproducible after the source moves.
                    var (dest, note) = await copies.AddAsync(b, ct).ConfigureAwait(false);
                    if (note is not null)
                        Print($"Note: {note}");
                    if (!targets.Contains((dest, null)))
                        targets.Add((dest, null));
                }
            }
            else
            {
                var libs = NativeBinaryAnalyzer.DiscoverApkLibraries(Path.Combine(projectDir, "apk"));
                if (libs.Count == 0)
                    throw new CliException("No native libraries found under apk/, so nothing was analyzed. Pass --binary <path> or run 'iaet apk decompile' first.");
                Console.WriteLine($"Discovered {libs.Count} native librar{(libs.Count == 1 ? "y" : "ies")} in the APK (best ABI per library).");
                targets.AddRange(libs.Select(l => (l.Path, (string?)l.Abi)));
            }

            // A missing engine that was asked for by name is an error, but the static analysis and its unknowns are still recorded.
            var selection = NativeEngineSelection.Select(options);
            if (selection.Error is not null)
                await Console.Error.WriteLineAsync($"Error: {selection.Error} Running static providers only.").ConfigureAwait(false);
            else
                Console.WriteLine(DescribeSelection(options, selection));

            if (options.ZwordPath is null && options.Engine is NativeEngine.Auto or NativeEngine.Zword && ZwordLocator.EnvironmentWarning() is { } warning)
                await Console.Error.WriteLineAsync($"Warning: {warning}").ConfigureAwait(false);

            var results = new List<NativeBinaryInfo>();
            var engineFailed = false;
            var crashed = new List<string>();
            foreach (var (path, abi) in targets)
            {
                var rel = Path.GetRelativePath(projectDir, path).Replace('\\', '/');
                Print($"Analyzing {rel}{(abi is null ? string.Empty : $" [{abi}]")}...");
                NativeBinaryInfo info;
                try
                {
                    info = await NativeBinaryAnalyzer.AnalyzeAsync(path, rel, abi, options, ct).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // One damaged file must not lose the results of the others; the reason is recorded.
                catch (Exception ex) when (app is not null && ex is not OperationCanceledException)
#pragma warning restore CA1031
                {
                    app.RecordFailure(path, ex);
                    crashed.Add(rel);
                    Print($"  not analyzed: {ex.Message}");
                    continue;
                }
                engineFailed |= app is null && EngineFailed(options.Engine, info);
                var before = existing.Find(e => e.Path.Equals(rel, StringComparison.OrdinalIgnoreCase));
                if (before is not null && before.Sha256 != info.Sha256)
                    Print("  the file changed since the last analysis, so its earlier results are replaced");
                info = copies.Describe(EarlierResults.Keep(before, info));
                results.Add(info);
                app?.RecordResult(path, rel);
                Print($"  {info.Format} {info.Architecture} {info.Bitness}-bit | imports {info.Imports.Count}, exports {info.Exports.Count}, JNI {info.JniBindings.Count}, URLs {info.Urls.Count}, BLE UUIDs {info.BleUuids.Count(Iaet.Native.Extractors.NativeArtifactExtractor.IsBluetoothBaseUuid)}, libs {string.Join('/', info.Libraries.Select(l => l.Library))}");
                if (info.Functions.Count > 0)
                    Console.WriteLine($"  {EngineLabel(NativeBinaryAnalyzer.FunctionEngine(info))}: {info.Functions.Count} functions{(info.Functions.Any(f => f.Pseudocode is not null) ? " with pseudocode" : string.Empty)}");
                foreach (var lim in info.Limitations)
                    Print($"  limitation: {lim}");
            }

            Directory.CreateDirectory(knowledgeDir);
            // From here on another run waits, so what it stored in the meantime is read again and merged, not overwritten.
            using var knowledgeLock = await KnowledgeLock.AcquireAsync(knowledgePath, Path.Combine(nativeDir, "knowledge.lock"), KnowledgeLock.Patience, ct).ConfigureAwait(false);
            var stored = await ReadBinariesAsync(knowledgePath, ct).ConfigureAwait(false);
            results = results.Select(r => EarlierResults.Keep(stored.Find(s => s.Path.Equals(r.Path, StringComparison.OrdinalIgnoreCase)), r)).ToList();

            // The inventory describes one application, so results of an earlier --app run do not stay next to it.
            var unchanged = app?.Kept ?? [];
            var kept = app is null ? stored : [.. stored.Where(b => !NativeKnowledge.IsAppCopy(b.Path)), .. unchanged];
            var dropped = stored.Count(b => !kept.Concat(results).Any(r => r.Path.Equals(b.Path, StringComparison.OrdinalIgnoreCase)));
            var merged = MergeBinaries(kept, results);
            if (merged.Count > 0 || stored.Count > 0)
            {
                await AtomicFile.WriteAllTextAsync(
                    knowledgePath,
                    JsonSerializer.Serialize(new { analyzedAt = DateTimeOffset.UtcNow, binaries = merged }, JsonOptions),
                    ct).ConfigureAwait(false);
            }

            if (app is not null)
            {
                var inventoryPath = Path.Combine(knowledgeDir, NativeKnowledge.InventoryFile);
                await AtomicFile.WriteAllTextAsync(inventoryPath, JsonSerializer.Serialize(app.ToInventory(), JsonOptions), ct).ConfigureAwait(false);
            }

            var unknowns = await MergeUnknownsAsync(
                unknownsPath,
                results.SelectMany(r => r.Unknowns),
                results.Select(r => r.Path),
                results.Where(r => NativeBinaryAnalyzer.FunctionEngine(r) is not null || r.Engine?.Outcome == EngineOutcome.NoCode).Select(r => r.Path),
                ct,
                app is null ? null : path => IsFromEarlierAppRun(path, stored, [.. results, .. unchanged])).ConfigureAwait(false);

            // Diagram: Java ↔ native bridge, when JNI bindings exist.
            var jniBindings = results.SelectMany(r => r.JniBindings.Select(j => (Library: Path.GetFileName(r.Path), Binding: j))).ToList();
            if (jniBindings.Count > 0)
            {
                var diagramsDir = Path.Combine(projectDir, "output", "diagrams");
                Directory.CreateDirectory(diagramsDir);
                await File.WriteAllTextAsync(Path.Combine(diagramsDir, "jni-bridge.mmd"), BuildJniDiagram(project, jniBindings), ct).ConfigureAwait(false);
                Console.WriteLine($"  Diagram:     {Path.Combine(diagramsDir, "jni-bridge.mmd")}");
            }

            Console.WriteLine();
            Console.WriteLine("Native analysis complete. Knowledge base updated.");
            Console.WriteLine($"  Binaries:    {results.Count} analyzed, {merged.Count} in knowledge");
            if (unchanged.Count > 0)
                Console.WriteLine($"               {unchanged.Count} from an earlier --app run kept: over the limit, but unchanged");
            if (dropped > 0)
                Console.WriteLine($"               {dropped} from an earlier --app run removed: gone, changed, or not analyzed this time");
            Console.WriteLine($"  JNI exports: {results.Sum(r => r.JniBindings.Count)}");
            Console.WriteLine($"  URLs:        {results.Sum(r => r.Urls.Count)}");
            Console.WriteLine($"  Functions:   {results.Sum(r => r.Functions.Count)}");
            Console.WriteLine($"  Unknowns:    {unknowns.Added} new{(unknowns.Reopened > 0 ? $", {unknowns.Reopened} reopened" : string.Empty)} (knowledge/{UnknownsFile})");
            if (unknowns.KeptClosed > 0)
                Console.WriteLine($"               {unknowns.KeptClosed} raised again but left closed, because they were not closed by a re-analysis");
            if (app is not null)
            {
                var notAnalyzed = app.ToInventory().NotAnalyzed;
                Console.WriteLine($"  App files:   {notAnalyzed.Values.Sum()} not analyzed (knowledge/{NativeKnowledge.InventoryFile})");
                foreach (var (reason, count) in notAnalyzed)
                    Print($"    {count,6}  {reason}");
                Console.WriteLine($"  Next:        iaet export native-report --project {project}");
            }

            await projectStore.RefreshStatusAsync(project, ct).ConfigureAwait(false);
            if (app is not null && selection.Error is null && AppEngineError(options.Engine, results, crashed) is { } appError)
            {
                await Console.Error.WriteLineAsync($"Error: {TerminalText.Escape(appError)}").ConfigureAwait(false);
                return 1;
            }
            if (engineFailed && selection.Error is null)
                await Console.Error.WriteLineAsync($"Error: {EngineLabel(options.Engine == NativeEngine.Ghidra ? "ghidra" : "zword")} did not recover functions from every file; see the limitations above.").ConfigureAwait(false);
            return selection.Error is null && !engineFailed ? 0 : 1;
        });

        return analyzeCmd;
    }

    private static Command CreateSearchCmd(IServiceProvider services)
    {
        var searchCmd = new Command("search", "Bounded search across native strings, symbols, JNI bindings and function names in knowledge/native-binaries.json");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        var queryOption = new Option<string>("--query") { Description = "Case-insensitive substring to look for", Required = true };
        var limitOption = InRange(new Option<int>("--limit") { Description = "Maximum hits to print", DefaultValueFactory = _ => 50 }, 1, int.MaxValue);
        searchCmd.Add(projectOption);
        searchCmd.Add(queryOption);
        searchCmd.Add(limitOption);

        searchCmd.SetAction(async (parseResult, ct) =>
        {
            var project = parseResult.GetRequiredValue(projectOption);
            var query = parseResult.GetRequiredValue(queryOption);
            var limit = parseResult.GetValue(limitOption);

            var binaries = await LoadKnowledgeAsync(services, project, ct).ConfigureAwait(false);
            if (binaries is null)
                return;

            var hits = Search(binaries, query).ToList();
            foreach (var hit in hits.Take(limit))
                Print($"{hit.Binary}  {hit.Kind,-9} {hit.Value}");
            if (hits.Count > 0)
                Console.WriteLine();
            Console.WriteLine(hits.Count == 0 ? $"No matches for '{query}' in what is stored."
                : hits.Count > limit ? $"{limit} of {hits.Count} hits shown; raise --limit to see the rest." : $"{hits.Count} hit(s).");
            foreach (var gap in binaries.SelectMany(SearchGaps))
                Print($"Incomplete: {gap}");
            Console.WriteLine("Strings inside binaries are not stored in knowledge; strings referenced by functions need `iaet native analyze` with zword or Ghidra.");
        });

        return searchCmd;
    }

    private static Command CreateFunctionCmd(IServiceProvider services)
    {
        var fnCmd = new Command("function", "Print a function dossier (callers, callees, referenced strings, pseudocode) from knowledge, asking zword for what is not stored");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        var nameOption = new Option<string>("--name") { Description = "Function name, sub_<address> or 0x address", Required = true };
        var binaryOption = new Option<string?>("--binary") { Description = "Restrict to one binary file name (e.g. libnative.so)" };
        fnCmd.Add(projectOption);
        fnCmd.Add(nameOption);
        fnCmd.Add(binaryOption);
        var zwordPathOption = CreateZwordPathOption();
        var zwordTimeoutOption = CreateZwordTimeoutOption();
        fnCmd.Add(zwordPathOption);
        fnCmd.Add(zwordTimeoutOption);

        fnCmd.SetAction(async (parseResult, ct) =>
        {
            var project = parseResult.GetRequiredValue(projectOption);
            var name = parseResult.GetRequiredValue(nameOption);

            var binaries = await LoadKnowledgeAsync(services, project, ct).ConfigureAwait(false);
            if (binaries is null)
                return;

            var binaryName = parseResult.GetValue(binaryOption);
            if (binaryName is not null && !binaries.Any(b => Path.GetFileName(b.Path).Equals(binaryName, StringComparison.OrdinalIgnoreCase)))
            {
                Print($"There is no binary named '{binaryName}' in this project. It has: {string.Join(", ", binaries.Select(b => Path.GetFileName(b.Path)))}.");
                return;
            }

            using var scope = services.CreateScope();
            var projectDir = scope.ServiceProvider.GetRequiredService<IProjectStore>().GetProjectDirectory(project);
            var zword = NativeEngineSelection.Select(new NativeAnalysisOptions { Engine = NativeEngine.Zword, ZwordPath = parseResult.GetValue(zwordPathOption) });
            var lookup = new NativeFunctionLookup(projectDir, zword.Zword, zword.Error, TimeSpan.FromMinutes(parseResult.GetValue(zwordTimeoutOption)));
            var dossiers = await lookup.FindAsync(binaries, name, binaryName, ct).ConfigureAwait(false);

            foreach (var dossier in dossiers)
                Console.WriteLine(dossier);
            if (dossiers.Count == 0)
            {
                foreach (var miss in lookup.Misses)
                    Print(miss);
                Console.WriteLine(binaries.Any(b => b.Functions.Count > 0)
                    ? $"Try `iaet native search --project {project} --query {name}`."
                    : "No functions in knowledge. Run `iaet native analyze` with zword or Ghidra available (optionally --decompile).");
            }
            if (parseResult.GetValue(zwordPathOption) is null && ZwordLocator.EnvironmentWarning() is { } warning)
                Print($"Warning: {warning}");
            foreach (var note in lookup.Notes)
                Print($"Note: {note}");
        });

        return fnCmd;
    }

    private static Option<string?> CreateZwordPathOption() =>
        new("--zword-path") { Description = "zword executable or its folder (default: IAET_ZWORD_PATH / PATH)" };

    private static Option<int> CreateZwordTimeoutOption() =>
        InRange(new("--zword-timeout") { Description = "Wall-clock budget for one zword command, in minutes", DefaultValueFactory = _ => 10 }, 1, MaxTimeoutMinutes);

    /// <summary>Prints one line that can hold text from an analyzed binary.</summary>
    private static void Print(string line) => Console.WriteLine(TerminalText.Escape(line));

    /// <summary>True when the user named an engine and it recovered no functions. Call it before earlier results are added.</summary>
    internal static bool EngineFailed(NativeEngine engine, NativeBinaryInfo info) =>
        engine is NativeEngine.Zword or NativeEngine.Ghidra && NativeBinaryAnalyzer.FunctionEngine(info) is null;

    /// <summary>
    /// Why a named engine failed for an application, or null. An application has many files, so one in which the engine
    /// finds nothing is no error, and a file without code never is. An engine that breaks down on a file is.
    /// </summary>
    internal static string? AppEngineError(NativeEngine engine, IReadOnlyList<NativeBinaryInfo> results, IReadOnlyList<string> crashed)
    {
        if (engine is not (NativeEngine.Zword or NativeEngine.Ghidra))
            return null;
        var name = engine == NativeEngine.Ghidra ? "Ghidra" : "zword";
        var failed = results.Where(r => r.Engine?.Outcome == EngineOutcome.Failed).Select(r => r.Path).Concat(crashed).Select(p => Path.GetFileName(p)).ToList();
        if (failed.Count > 0)
            return $"{name} failed on {string.Join(", ", failed.Take(5))}{(failed.Count > 5 ? $" and {failed.Count - 5} more" : string.Empty)}; see the limitations above.";
        var withCode = results.Where(r => r.Engine?.Outcome != EngineOutcome.NoCode).ToList();
        return withCode.Count > 0 && withCode.All(r => r.Engine?.Outcome != EngineOutcome.FunctionsFound)
            ? $"{name} did not find functions in any file with code; see the limitations above." : null;
    }

    private const int MaxTimeoutMinutes = 7 * 24 * 60;

    private static Option<int> InRange(Option<int> option, int min, int max)
    {
        option.Validators.Add(result =>
        {
            // Text that is not a number is reported by the parser itself.
            if (result.Tokens.Count > 0 && long.TryParse(result.Tokens[0].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) && (value < min || value > max))
                result.AddError(max == int.MaxValue ? $"{option.Name} must be {min} or more." : $"{option.Name} must be from {min} to {max}.");
        });
        return option;
    }

    private static void RejectNumericEngine(System.CommandLine.Parsing.OptionResult result)
    {
        if (result.Tokens.Any(t => !Enum.GetNames<NativeEngine>().Contains(t.Value, StringComparer.OrdinalIgnoreCase)))
            result.AddError("--engine must be auto, zword, ghidra or none.");
    }

    internal static string EngineLabel(string? engine) => engine == "ghidra" ? "Ghidra" : engine ?? "none";

    internal static string DescribeSelection(NativeAnalysisOptions options, NativeEngineSelection selection)
    {
        if (options.Engine == NativeEngine.None)
            return "Engine: none (static providers only)";
        if (selection.Zword is null)
        {
            return selection.GhidraLauncher is null
                ? $"Engine: none found, running static providers only (put zword on PATH{(options.UseGhidra ? " or set GHIDRA_INSTALL_DIR" : string.Empty)} for functions and pseudocode)."
                : $"Engine: Ghidra ({selection.GhidraLauncher})";
        }
        var ghidraOptionsUnused = options.GhidraPath is not null || options.GhidraLanguageId is not null;
        return $"Engine: zword ({selection.Zword.ExecutablePath})"
            + (ghidraOptionsUnused ? Environment.NewLine + "Note: Ghidra options apply only if zword fails. Pass --engine ghidra to use Ghidra." : string.Empty);
    }

    internal static IEnumerable<(string Binary, string Kind, string Value)> Search(IReadOnlyList<NativeBinaryInfo> binaries, string query)
    {
        foreach (var b in binaries)
        {
            var name = Path.GetFileName(b.Path);
            foreach (var s in b.Exports.Where(s => s.Name.Contains(query, StringComparison.OrdinalIgnoreCase)))
                yield return (name, "export", s.Name);
            foreach (var s in b.Imports.Where(s => s.Name.Contains(query, StringComparison.OrdinalIgnoreCase)))
                yield return (name, "import", s.Name);
            foreach (var l in b.NeededLibraries.Concat(b.Libraries.Select(l => l.Library)).Distinct(StringComparer.OrdinalIgnoreCase).Where(l => l.Contains(query, StringComparison.OrdinalIgnoreCase)))
                yield return (name, "library", l);
            foreach (var j in b.JniBindings.Where(j => j.JavaClass.Contains(query, StringComparison.OrdinalIgnoreCase) || j.JavaMethod.Contains(query, StringComparison.OrdinalIgnoreCase)))
                yield return (name, "jni", $"{j.JavaClass}.{j.JavaMethod} -> {j.Symbol}");
            foreach (var u in b.Urls.Where(u => u.Url.Contains(query, StringComparison.OrdinalIgnoreCase)))
                yield return (name, "url", u.Url);
            foreach (var u in b.BleUuids.Where(u => u.Contains(query, StringComparison.OrdinalIgnoreCase)))
                yield return (name, "ble-uuid", u);
            foreach (var f in b.Functions)
            {
                if (f.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    yield return (name, "function", $"{f.Name} @ {f.EntryAddress}");
                foreach (var s in f.ReferencedStrings.Where(s => s.Contains(query, StringComparison.OrdinalIgnoreCase)))
                    yield return (name, "string", $"\"{s}\" in {f.Name}");
            }
        }
    }

    /// <summary>What a search of the stored data cannot find in this binary.</summary>
    internal static IEnumerable<string> SearchGaps(NativeBinaryInfo binary)
    {
        var name = Path.GetFileName(binary.Path);
        if (binary.Functions.Count == 0 && binary.Limitations.Contains(NativeBinaryAnalyzer.NoCode))
            yield return $"{name}: holds no code, so there are no functions to search.";
        else if (binary.Functions.Count == 0)
            yield return $"{name}: no functions are stored, so function names and the strings they use were not searched.";
        else if (binary.FunctionTotal > binary.Functions.Count)
            yield return $"{name}: only {binary.Functions.Count} of {binary.FunctionTotal} functions are stored (raise --max-functions in `iaet native analyze`).";
        foreach (var limitation in binary.Limitations.Where(l => l.Contains("tables were not read", StringComparison.Ordinal) || l.Contains(" incomplete: ", StringComparison.Ordinal) || l.StartsWith("ELF parse failed", StringComparison.Ordinal)))
            yield return $"{name}: {limitation}";
    }

    private static async Task<IReadOnlyList<NativeBinaryInfo>?> LoadKnowledgeAsync(IServiceProvider services, string project, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var projectStore = scope.ServiceProvider.GetRequiredService<IProjectStore>();
        var config = await projectStore.LoadAsync(project, ct).ConfigureAwait(false);
        if (config is null)
        {
            Console.WriteLine($"Project '{project}' not found.");
            return null;
        }

        var path = Path.Combine(projectStore.GetProjectDirectory(project), "knowledge", KnowledgeFile);
        if (!File.Exists(path))
            throw new CliException($"No native knowledge yet. Run `iaet native analyze --project {project}` first.");

        return await ReadBinariesAsync(path, ct).ConfigureAwait(false);
    }

    private static Task<List<NativeBinaryInfo>> ReadBinariesAsync(string path, CancellationToken ct) =>
        KnowledgeReader.ReadListAsync<NativeBinaryInfo>(path, "binaries", ct);

    private static Task<List<ResidualUnknown>> ReadUnknownsAsync(string path, CancellationToken ct) =>
        KnowledgeReader.ReadListAsync<ResidualUnknown>(path, "unknowns", ct);

    /// <summary>True for an <c>--app</c> copy that this run did not analyze, or that was another file before.</summary>
    private static bool IsFromEarlierAppRun(string path, List<NativeBinaryInfo> before, List<NativeBinaryInfo> now)
    {
        if (!NativeKnowledge.IsAppCopy(path))
            return false;
        var current = now.Find(b => b.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        var earlier = before.Find(b => b.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        return current is null || (earlier is not null && earlier.Sha256 != current.Sha256);
    }

    /// <summary>Replaces entries for re-analyzed paths and keeps everything else, so partial re-runs never drop knowledge.</summary>
    internal static List<NativeBinaryInfo> MergeBinaries(IEnumerable<NativeBinaryInfo> existing, IEnumerable<NativeBinaryInfo> fresh)
    {
        var freshList = fresh.ToList();
        var replaced = freshList.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var merged = existing.Where(e => !replaced.Contains(e.Path)).ToList();
        merged.AddRange(freshList);
        return merged.OrderBy(b => b.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Keeps two inputs that share a file name (e.g. arm64 and x86 builds of libcore.so) from overwriting each other.</summary>
    internal static string UniqueDestinationName(FileInfo file, IEnumerable<string> takenNames)
    {
        ArgumentNullException.ThrowIfNull(file);
        var taken = takenNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!taken.Contains(file.Name))
            return file.Name;

        var parent = file.Directory?.Name;
        var candidate = string.IsNullOrEmpty(parent) ? file.Name : $"{parent}_{file.Name}";
        var n = 2;
        while (taken.Contains(candidate))
            candidate = $"{Path.GetFileNameWithoutExtension(file.Name)}_{n++}{file.Extension}";
        return candidate;
    }

    private static readonly string[] AnalyzerSources = ["elf-reader", "format-detector", "strings"];

    // "ghidra" also covers the ghidra-missing entries written before zword was supported.
    private static readonly string[] EngineSources = ["decompiler", "zword", "ghidra"];

    private static readonly string[] AnalyzerIdPrefixes = ["decompiler-missing-", "zword-missing-", "zword-failed-", "ghidra-missing-", "ghidra-failed-", "elf-parse-", "jni-registration-"];

    internal sealed record UnknownsMerge(int Added, int Reopened, int KeptClosed);

    /// <summary>
    /// Appends new unknowns to knowledge/unknowns.json without disturbing entries resolved by hand. Analyzer-raised
    /// unknowns for a binary that was just re-analyzed and did not raise them again are marked resolved automatically.
    /// Those about a missing or failed decompiler are resolved only when some engine recovered functions this time.
    /// An entry that was resolved automatically reopens when it is raised again. Paths are relative to the project.
    /// Questions about a path for which <paramref name="isGone"/> is true are resolved too, whoever of the analyzers raised them.
    /// </summary>
    internal static async Task<UnknownsMerge> MergeUnknownsAsync(string path, IEnumerable<ResidualUnknown> fresh, IEnumerable<string> reanalyzedPaths, IEnumerable<string> decompiledPaths, CancellationToken ct, Func<string, bool>? isGone = null)
    {
        var existing = await ReadUnknownsAsync(path, ct).ConfigureAwait(false);

        var freshList = GiveEachFileItsOwnId(existing, fresh);
        var freshIds = freshList.Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        var reanalyzed = reanalyzedPaths.ToList();
        var decompiled = decompiledPaths.ToList();
        for (var i = 0; i < existing.Count; i++)
        {
            var u = existing[i];
            if (u.Status != UnknownStatus.Open || freshIds.Contains(u.Id))
                continue;
            var fromEngine = EngineSources.Contains(u.Source, StringComparer.Ordinal);
            if (!fromEngine && !AnalyzerSources.Contains(u.Source, StringComparer.Ordinal))
                continue;
            if ((fromEngine ? decompiled : reanalyzed).Any(path => IsAbout(u, path)) || (u.Context is not null && isGone?.Invoke(u.Context) == true))
                existing[i] = u with { Status = UnknownStatus.Resolved, ResolvedBy = ResidualUnknown.ResolvedByAnalyzer };
        }

        int added = 0, reopened = 0, keptClosed = 0;
        foreach (var u in freshList)
        {
            var index = existing.FindIndex(e => e.Id == u.Id);
            if (index < 0)
            {
                existing.Add(u);
                added++;
            }
            else if (existing[index] is { Status: UnknownStatus.Resolved, ResolvedBy: ResidualUnknown.ResolvedByAnalyzer })
            {
                existing[index] = u with { RaisedAt = existing[index].RaisedAt };
                reopened++;
            }
            else if (existing[index].Status != UnknownStatus.Open)
            {
                keptClosed++;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await AtomicFile.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            updatedAt = DateTimeOffset.UtcNow,
            open = existing.Count(u => u.Status == UnknownStatus.Open),
            unknowns = existing,
        }, JsonOptions), ct).ConfigureAwait(false);
        return new UnknownsMerge(added, reopened, keptClosed);
    }

    /// <summary>
    /// Analyzers build ids from the file name alone. When another file already uses the id (the same name in a
    /// different folder), the path is added, so neither question hides the other. Stable across runs.
    /// </summary>
    private static List<ResidualUnknown> GiveEachFileItsOwnId(List<ResidualUnknown> existing, IEnumerable<ResidualUnknown> fresh)
    {
        var owners = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var u in existing)
            owners.TryAdd(u.Id, u.Context);

        var result = new List<ResidualUnknown>();
        foreach (var u in fresh)
        {
            var taken = owners.TryGetValue(u.Id, out var owner) && owner is not null && u.Context is not null
                && !owner.Equals(u.Context, StringComparison.OrdinalIgnoreCase);
            var own = taken ? u with { Id = $"{u.Id}@{u.Context}" } : u;
            owners.TryAdd(own.Id, own.Context);
            result.Add(own);
        }
        return result;
    }

    /// <summary>Compares the recorded path; an entry without one must have exactly the id an analyzer gives this file.</summary>
    private static bool IsAbout(ResidualUnknown unknown, string projectRelativePath) => unknown.Context is { } context
        ? context.Equals(projectRelativePath, StringComparison.OrdinalIgnoreCase)
        : AnalyzerIdPrefixes.Any(prefix => unknown.Id == prefix + Path.GetFileName(projectRelativePath));

    internal static string BuildJniDiagram(string project, IReadOnlyList<(string Library, JniBinding Binding)> bindings)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"---\ntitle: {project} — Java ↔ native (JNI) bridge\n---");
        sb.AppendLine("graph LR");
        var classIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var libIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (lib, b) in bindings.Take(60))
        {
            if (!classIds.TryGetValue(b.JavaClass, out var cid))
            {
                cid = $"J{classIds.Count}";
                classIds[b.JavaClass] = cid;
                sb.AppendLine(CultureInfo.InvariantCulture, $"    {cid}[\"{b.JavaClass}\"]");
            }
            if (!libIds.TryGetValue(lib, out var lid))
            {
                lid = $"N{libIds.Count}";
                libIds[lib] = lid;
                sb.AppendLine(CultureInfo.InvariantCulture, $"    {lid}[(\"{lib}\")]");
            }
            sb.AppendLine(CultureInfo.InvariantCulture, $"    {cid} -->|{b.JavaMethod}| {lid}");
        }
        if (bindings.Count > 60)
            sb.AppendLine(CultureInfo.InvariantCulture, $"    More[\"... {bindings.Count - 60} more bindings in knowledge/native-binaries.json\"]");
        return sb.ToString();
    }
}
