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
        var maxFilesOption = new Option<int>("--max-files") { Description = "With --app, the maximum number of native files to analyze (0 only lists the files and keeps earlier results of unchanged ones)", DefaultValueFactory = _ => AppInventoryScanner.DefaultMaxFiles };
        var engineOption = new Option<NativeEngine>("--engine") { Description = "Decompiler engine: auto (zword if found, else Ghidra, else static only), zword, ghidra, or none", DefaultValueFactory = _ => NativeEngine.Auto };
        var zwordPathOption = CreateZwordPathOption();
        var zwordTimeoutOption = CreateZwordTimeoutOption();
        var ghidraPathOption = new Option<string?>("--ghidra-path") { Description = "Ghidra install dir or analyzeHeadless path (default: IAET_GHIDRA_PATH / GHIDRA_INSTALL_DIR / PATH)" };
        var noGhidraOption = new Option<bool>("--no-ghidra") { Description = "Never use Ghidra, even as the fallback when zword fails" };
        var decompileOption = new Option<bool>("--decompile") { Description = "Export decompiled pseudocode per function (requires zword or Ghidra)" };
        var maxFunctionsOption = new Option<int>("--max-functions") { Description = "Maximum functions to keep per binary", DefaultValueFactory = _ => 2000 };
        var noCacheOption = new Option<bool>("--no-cache") { Description = "Analyze again: ignore cached results, and give zword an empty temporary store" };
        var languageOption = new Option<string?>("--language") { Description = "Ghidra language id override when auto-detection picks the wrong processor (e.g. ARM:LE:32:v8)" };
        var timeoutOption = new Option<int>("--ghidra-timeout") { Description = "Wall-clock budget per binary for the Ghidra run, in minutes", DefaultValueFactory = _ => 30 };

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
            var maxFiles = Math.Max(0, parseResult.GetValue(maxFilesOption));
            var options = new NativeAnalysisOptions
            {
                Engine = parseResult.GetValue(engineOption),
                ZwordPath = parseResult.GetValue(zwordPathOption),
                ZwordTimeout = Minutes(parseResult.GetValue(zwordTimeoutOption)),
                GhidraPath = parseResult.GetValue(ghidraPathOption),
                UseGhidra = !parseResult.GetValue(noGhidraOption),
                Decompile = parseResult.GetValue(decompileOption),
                MaxFunctions = parseResult.GetValue(maxFunctionsOption),
                UseCache = !parseResult.GetValue(noCacheOption),
                GhidraLanguageId = parseResult.GetValue(languageOption),
                GhidraTimeout = Minutes(parseResult.GetValue(timeoutOption)),
            };
            if (options is { Engine: NativeEngine.Ghidra, UseGhidra: false })
            {
                await Console.Error.WriteLineAsync("Error: --engine ghidra and --no-ghidra contradict each other.").ConfigureAwait(false);
                return 1;
            }
            if (appFolder is not null && (binaries.Length > 0 || !appFolder.Exists))
            {
                await Console.Error.WriteLineAsync(appFolder.Exists ? "Error: use either --app or --binary, not both." : $"Error: folder not found: {appFolder.FullName}").ConfigureAwait(false);
                return 1;
            }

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

            // Both files are merged and written back at the end, so a damaged one is found before the work, not after it.
            var knowledgeDir = Path.Combine(projectDir, "knowledge");
            var knowledgePath = Path.Combine(knowledgeDir, KnowledgeFile);
            var unknownsPath = Path.Combine(knowledgeDir, UnknownsFile);
            AppInventory? earlierInventory = null;
            try
            {
                await ReadBinariesAsync(knowledgePath, ct).ConfigureAwait(false);
                await ReadUnknownsAsync(unknownsPath, ct).ConfigureAwait(false);
                // Only a run that lists needs the old inventory, to keep earlier results. Any other run replaces it.
                if (appFolder is not null && maxFiles == 0)
                    earlierInventory = await KnowledgeReader.ReadObjectAsync<AppInventory>(Path.Combine(knowledgeDir, NativeKnowledge.InventoryFile), ct).ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                await Console.Error.WriteLineAsync($"Error: {TerminalText.Escape(ex.Message)}{Environment.NewLine}Repair the file in {knowledgeDir} or move it away, then run this again. Nothing was analyzed or changed.").ConfigureAwait(false);
                return 1;
            }

            var targets = new List<(string Path, string? Abi)>();
            NativeAppRun? app = null;
            if (appFolder is not null)
            {
                try
                {
                    var folder = NativeAppRun.RealPath(appFolder.FullName);
                    if (NativeAppRun.IsProjectData(folder, projectDir))
                    {
                        await Console.Error.WriteLineAsync($"Error: {appFolder.FullName} holds IAET's own project data. Pass the folder where the application is installed.").ConfigureAwait(false);
                        return 1;
                    }
                    app = NativeAppRun.Start(folder, projectDir, maxFiles, ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await Console.Error.WriteLineAsync($"Error: cannot read {appFolder.FullName}: {ex.Message}").ConfigureAwait(false);
                    return 1;
                }
                targets.AddRange(app.Copies.Select(c => (c, (string?)null)));
                Console.WriteLine(TerminalText.Escape(app.Describe(), keepLines: true));
            }
            else if (binaries.Length > 0)
            {
                foreach (var b in binaries)
                {
                    if (!b.Exists)
                    {
                        Console.WriteLine($"Binary not found: {b.FullName}");
                        continue;
                    }
                    // Copy into the project so the analysis stays reproducible after the source moves.
                    var dest = Path.Combine(nativeDir, "binaries", UniqueDestinationName(b, targets.Select(t => Path.GetFileName(t.Path))));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(b.FullName, dest, overwrite: true);
                    targets.Add((dest, null));
                }
            }
            else
            {
                var libs = NativeBinaryAnalyzer.DiscoverApkLibraries(Path.Combine(projectDir, "apk"));
                if (libs.Count == 0)
                {
                    Console.WriteLine("No native libraries found under apk/. Pass --binary <path> or run 'iaet apk decompile' first.");
                    return 0;
                }
                Console.WriteLine($"Discovered {libs.Count} native librar{(libs.Count == 1 ? "y" : "ies")} in the APK (best ABI per library).");
                targets.AddRange(libs.Select(l => (l.Path, (string?)l.Abi)));
            }

            // A missing engine that was asked for by name is an error, but the static analysis and its unknowns are still recorded.
            var selection = NativeEngineSelection.Select(options);
            if (selection.Error is not null)
                await Console.Error.WriteLineAsync($"Error: {selection.Error} Running static providers only.").ConfigureAwait(false);
            else
                Console.WriteLine(DescribeSelection(options, selection));

            var results = new List<NativeBinaryInfo>();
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
                    Print($"  not analyzed: {ex.Message}");
                    continue;
                }
                results.Add(info);
                app?.RecordResult(path, rel);
                Print($"  {info.Format} {info.Architecture} {info.Bitness}-bit | imports {info.Imports.Count}, exports {info.Exports.Count}, JNI {info.JniBindings.Count}, URLs {info.Urls.Count}, BLE UUIDs {info.BleUuids.Count(Iaet.Native.Extractors.NativeArtifactExtractor.IsBluetoothBaseUuid)}, libs {string.Join('/', info.Libraries.Select(l => l.Library))}");
                if (info.Functions.Count > 0)
                    Console.WriteLine($"  {EngineLabel(NativeBinaryAnalyzer.FunctionEngine(info))}: {info.Functions.Count} functions{(info.Functions.Any(f => f.Pseudocode is not null) ? " with pseudocode" : string.Empty)}");
                foreach (var lim in info.Limitations)
                    Print($"  limitation: {lim}");
            }

            Directory.CreateDirectory(knowledgeDir);
            var existing = await ReadBinariesAsync(knowledgePath, ct).ConfigureAwait(false);
            // The inventory describes one application, so results of an earlier --app run do not stay next to it.
            var unchanged = app is not null && earlierInventory is not null ? app.KeepUnchanged(earlierInventory, existing, ct) : [];
            var kept = app is null ? existing : existing.Where(b => !NativeKnowledge.IsAppCopy(b.Path) || unchanged.Contains(b)).ToList();
            var dropped = existing.Count(b => !kept.Contains(b) && !results.Any(r => r.Path.Equals(b.Path, StringComparison.OrdinalIgnoreCase)));
            var merged = MergeBinaries(kept, results);
            if (merged.Count > 0 || existing.Count > 0)
            {
                await File.WriteAllTextAsync(
                    knowledgePath,
                    JsonSerializer.Serialize(new { analyzedAt = DateTimeOffset.UtcNow, binaries = merged }, JsonOptions),
                    ct).ConfigureAwait(false);
            }

            if (app is not null)
            {
                var inventoryPath = Path.Combine(knowledgeDir, NativeKnowledge.InventoryFile);
                await File.WriteAllTextAsync(inventoryPath, JsonSerializer.Serialize(app.ToInventory(), JsonOptions), ct).ConfigureAwait(false);
            }

            var unknowns = await MergeUnknownsAsync(
                unknownsPath,
                results.SelectMany(r => r.Unknowns),
                results.Select(r => r.Path),
                results.Where(r => NativeBinaryAnalyzer.FunctionEngine(r) is not null).Select(r => r.Path),
                ct,
                app is null ? null : path => IsFromEarlierAppRun(path, existing, [.. results, .. unchanged])).ConfigureAwait(false);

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
                Console.WriteLine($"               {unchanged.Count} from an earlier --app run kept, because the files are unchanged");
            if (dropped > 0)
                Console.WriteLine($"               {dropped} from an earlier --app run removed, because {(maxFiles == 0 ? "the files are gone or changed" : "this run did not analyze them")}");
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
            return selection.Error is null ? 0 : 1;
        });

        return analyzeCmd;
    }

    private static Command CreateSearchCmd(IServiceProvider services)
    {
        var searchCmd = new Command("search", "Bounded search across native strings, symbols, JNI bindings and function names in knowledge/native-binaries.json");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        var queryOption = new Option<string>("--query") { Description = "Case-insensitive substring to look for", Required = true };
        var limitOption = new Option<int>("--limit") { Description = "Maximum hits to print", DefaultValueFactory = _ => 50 };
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

            var hits = Search(binaries, query).Take(limit).ToList();
            if (hits.Count == 0)
            {
                Console.WriteLine($"No matches for '{query}'.");
                return;
            }
            foreach (var hit in hits)
                Print($"{hit.Binary}  {hit.Kind,-9} {hit.Value}");
            Console.WriteLine();
            Console.WriteLine($"{hits.Count} hit(s) shown (limit {limit}). Strings inside binaries are not stored in knowledge; strings referenced by functions need `iaet native analyze` with zword or Ghidra.");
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

            using var scope = services.CreateScope();
            var projectDir = scope.ServiceProvider.GetRequiredService<IProjectStore>().GetProjectDirectory(project);
            var zword = NativeEngineSelection.Select(new NativeAnalysisOptions { Engine = NativeEngine.Zword, ZwordPath = parseResult.GetValue(zwordPathOption) });
            var lookup = new NativeFunctionLookup(projectDir, zword.Zword, zword.Error, Minutes(parseResult.GetValue(zwordTimeoutOption)));
            var dossiers = await lookup.FindAsync(binaries, name, parseResult.GetValue(binaryOption), ct).ConfigureAwait(false);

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
            foreach (var note in lookup.Notes)
                Print($"Note: {note}");
        });

        return fnCmd;
    }

    private static Option<string?> CreateZwordPathOption() =>
        new("--zword-path") { Description = "zword executable or its folder (default: IAET_ZWORD_PATH / PATH)" };

    private static Option<int> CreateZwordTimeoutOption() =>
        new("--zword-timeout") { Description = "Wall-clock budget for one zword command, in minutes", DefaultValueFactory = _ => 10 };

    /// <summary>Prints one line that can hold text from an analyzed binary.</summary>
    private static void Print(string line) => Console.WriteLine(TerminalText.Escape(line));

    private static TimeSpan Minutes(int minutes) => TimeSpan.FromMinutes(Math.Max(1, minutes));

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
        {
            Console.WriteLine($"No native knowledge yet. Run `iaet native analyze --project {project}` first.");
            return null;
        }

        try
        {
            return await ReadBinariesAsync(path, ct).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            await Console.Error.WriteLineAsync($"Error: {TerminalText.Escape(ex.Message)}").ConfigureAwait(false);
            return null;
        }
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
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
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
