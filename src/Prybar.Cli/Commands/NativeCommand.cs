// CA1303: CLI output strings are intentionally not localized.
#pragma warning disable CA1303

using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Export;
using Prybar.Native;
using Prybar.Native.DotNet;
using Prybar.Native.Zword;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Commands;

/// <summary>
/// <c>prybar native</c> — native binary analysis (APK <c>lib/*.so</c>, desktop executables, firmware blobs).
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
        var analyzeCmd = new Command("analyze", "Analyze native binaries: auto-discovers APK lib/*.so, or takes explicit --binary paths or an application folder with --app, or one program of a folder with --program");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        var binaryOption = new Option<FileInfo[]>("--binary") { Description = "Binary file(s) to analyze (repeatable). Default: native libraries found under the project's apk/ directory", AllowMultipleArgumentsPerToken = true };
        var appOption = new Option<DirectoryInfo?>("--app") { Description = "Application folder: list and classify every file, then give each to the analyzer for its kind (native code, .NET, Electron), main programs first" };
        var programOption = new Option<FileInfo?>("--program") { Description = "One .NET program in a folder that can hold others: analyzes it, the assemblies next to it that it refers to, and its settings file. All other files are only counted" };
        var maxFilesOption = InRange(new Option<int>("--max-files") { Description = "With --app or --program, the maximum number of files of each kind (native, .NET, Electron) to analyze (0 only lists the files). Files over it keep earlier results when they are unchanged", DefaultValueFactory = _ => AppInventoryScanner.DefaultMaxFiles }, 0, int.MaxValue);
        var engineOption = new Option<NativeEngine>("--engine") { Description = "Decompiler engine for native code: auto (zword if found, else Ghidra, else static only; for 32-bit Windows programs Ghidra first, then zword), zword, ghidra, or none (no external tool at all, ilspycmd included)", DefaultValueFactory = _ => NativeEngine.Auto };
        engineOption.Validators.Add(RejectNumericEngine);
        var zwordPathOption = CreateZwordPathOption();
        var zwordTimeoutOption = CreateZwordTimeoutOption();
        var ilspyPathOption = new Option<string?>("--ilspy-path") { Description = "With --app or --program, ilspycmd executable or its folder, for the C# source of .NET files (default: PRYBAR_ILSPY_PATH / PATH)" };
        var ilspyTimeoutOption = InRange(new Option<int>("--ilspy-timeout") { Description = "Wall-clock budget for one ilspycmd command, in minutes", DefaultValueFactory = _ => 10 }, 1, MaxTimeoutMinutes);
        var maxPackedOption = InRange(new Option<int>("--max-packed") { Description = "With --app or --program, the maximum number of libraries to read of those packed into one .NET program. The application's own come first", DefaultValueFactory = _ => DotNetOptions.DefaultMaxPacked }, 1, 1000);
        var acceptMissingOption = new Option<bool>("--accept-missing") { Description = "With --app or --program, go on when most of the files that were analyzed before are gone, or when the project holds another program, and remove their results" };
        var ghidraPathOption = new Option<string?>("--ghidra-path") { Description = "Ghidra install dir or analyzeHeadless path (default: PRYBAR_GHIDRA_PATH / GHIDRA_INSTALL_DIR / PATH)" };
        var noGhidraOption = new Option<bool>("--no-ghidra") { Description = "Never use Ghidra, not for 32-bit Windows programs and not as the fallback when zword fails" };
        var decompileOption = new Option<bool>("--decompile") { Description = "Export decompiled pseudocode per function (requires zword or Ghidra)" };
        var maxFunctionsOption = new Option<int>("--max-functions") { Description = "Maximum functions to keep per binary", DefaultValueFactory = _ => 2000 };
        var noCacheOption = new Option<bool>("--no-cache") { Description = "Analyze again: ignore cached results, and give zword an empty temporary store" };
        var languageOption = new Option<string?>("--language") { Description = "Ghidra language id override when auto-detection picks the wrong processor (e.g. ARM:LE:32:v8)" };
        var timeoutOption = InRange(new Option<int>("--ghidra-timeout") { Description = "Wall-clock budget for one run of Ghidra, in minutes. A file can need two runs: when Ghidra fails with a debug file, it runs again without it", DefaultValueFactory = _ => 30 }, 1, MaxTimeoutMinutes);

        analyzeCmd.Add(projectOption);
        analyzeCmd.Add(binaryOption);
        analyzeCmd.Add(appOption);
        analyzeCmd.Add(programOption);
        analyzeCmd.Add(maxFilesOption);
        analyzeCmd.Add(acceptMissingOption);
        analyzeCmd.Add(engineOption);
        analyzeCmd.Add(zwordPathOption);
        analyzeCmd.Add(zwordTimeoutOption);
        analyzeCmd.Add(ilspyPathOption);
        analyzeCmd.Add(ilspyTimeoutOption);
        analyzeCmd.Add(maxPackedOption);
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
            var programFile = parseResult.GetValue(programOption);
            if (programFile is not null && (appFolder is not null || binaries.Length > 0))
                throw new CliException("Use --program alone, without --app and --binary. Nothing was analyzed.");
            if (appFolder is not null && binaries.Length > 0)
                throw new CliException("Use either --app or --binary, not both.");
            if (appFolder is not null && File.Exists(appFolder.FullName))
                throw new CliException($"{appFolder.FullName} is a file, and --app takes the folder of an application. For a single file use --binary. Nothing was analyzed.");
            if (appFolder?.Exists == false)
                throw new CliException($"Folder not found: {appFolder.FullName}. Nothing was analyzed.");
            var program = programFile is null ? null : NativeProgram.Find(programFile);
            var source = appFolder?.FullName ?? programFile?.FullName;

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

            using var appLock = source is null ? null : KnowledgeLock.AcquireForApp(nativeDir);

            // Both files are merged and written back later, so a damaged one is found before the work, not after it.
            var knowledgeDir = Path.Combine(projectDir, "knowledge");
            var knowledgePath = Path.Combine(knowledgeDir, KnowledgeFile);
            var unknownsPath = Path.Combine(knowledgeDir, UnknownsFile);
            AppInventory? earlierInventory = null;
            List<NativeBinaryInfo> existing;
            try
            {
                existing = await ReadBinariesAsync(knowledgePath, ct).ConfigureAwait(false);
                await ReadUnknownsAsync(unknownsPath, ct).ConfigureAwait(false);
                if (source is not null)
                    earlierInventory = await KnowledgeReader.ReadObjectAsync<AppInventory>(Path.Combine(knowledgeDir, NativeKnowledge.InventoryFile), ct).ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                throw new CliException($"{ex.Message}{Environment.NewLine}Repair the file in {knowledgeDir} or move it away, then run this again. Nothing was analyzed or changed.", ex);
            }
            catch (IOException ex)
            {
                throw new CliException($"{ex.Message} Run this again when it can be read. Nothing was analyzed or changed.", ex);
            }

            var copies = new NativeBinaryCopies(projectDir, existing);
            var targets = new List<(string Path, string? Abi)>();
            NativeAppRun? app = null;
            if (source is not null)
            {
                try
                {
                    var folder = program?.Folder ?? NativeAppRun.RealPath(source);
                    if (NativeAppRun.IsProjectData(folder, projectDir))
                        throw new CliException($"{folder} holds Prybar's own project data. Pass the folder where the application is installed.");
                    app = NativeAppRun.Start(folder, projectDir, maxFiles, earlierInventory, existing, ct, parseResult.GetValue(acceptMissingOption), program);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new CliException($"Cannot read {source}: {ex.Message}", ex);
                }
                if (program is not null)
                    await program.CopySettingsAsync(projectDir, ct).ConfigureAwait(false);
                targets.AddRange(app.Copies.Select(c => (c, (string?)null)));
                Console.WriteLine(TerminalText.Escape(app.Describe(), keepLines: true));
                foreach (var failure in app.CopyFailures)
                    await Console.Error.WriteLineAsync($"Warning: {TerminalText.Escape(failure)}").ConfigureAwait(false);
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
                    throw new CliException("No native libraries found under apk/, so nothing was analyzed. Pass --binary <path> or run 'prybar apk decompile' first.");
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

            var dotNet = new DotNetOptions { ProjectDirectory = projectDir, UseCache = options.UseCache, MaxPacked = parseResult.GetValue(maxPackedOption), Timeout = TimeSpan.FromMinutes(parseResult.GetValue(ilspyTimeoutOption)) };
            string? ilspyError = null;
            if (app is not null && app.Copies.Any(c => app.FileOf(c) is { Kind: AppFileKind.DotNet } or { IsDotNetBundle: true }))
                (dotNet, ilspyError) = await FindIlspyAsync(dotNet, options.Engine, parseResult.GetValue(ilspyPathOption), scope.ServiceProvider.GetService<IIlspyRunner>(), ct).ConfigureAwait(false);

            // Other programs in the folder must not decide what ILSpy may look at.
            using var references = dotNet.Ilspy is null ? null : program?.TryCopyReferences(projectDir, ct);
            if (program?.ReferencesProblem is { } problem)
                await Console.Error.WriteLineAsync($"Warning: {TerminalText.Escape($"{NativeProgram.NoReferences} {problem}")}").ConfigureAwait(false);

            string InProject(string path) => Path.GetRelativePath(projectDir, path).Replace('\\', '/');
            var results = new NativeResults(projectDir, app, app is null ? targets.Select(t => InProject(t.Path)).ToList() : [], project);
            var engineFailed = false;
            try
            {
                // From now on a run that is stopped leaves knowledge that says so.
                await results.SaveAsync(isFinished: false, ct).ConfigureAwait(false);
                foreach (var (path, abi) in targets)
                {
                    var rel = InProject(path);
                    Print($"Analyzing {rel}{(abi is null ? string.Empty : $" [{abi}]")}...");
                    NativeBinaryInfo info;
                    var before = existing.Find(e => e.Path.Equals(rel, StringComparison.OrdinalIgnoreCase));
                    try
                    {
                        var file = app?.FileOf(path);
                        var forDotNet = app is null ? dotNet : program is null ? dotNet with { ReferenceDirectory = app.SourceDirectoryOf(path) }
                            : dotNet with { ReferenceDirectory = references?.FullPath, NoReferencesReason = NativeProgram.NoReferences };
                        // On another thread, because parts of the analysis do not wait for anything, and finished files are saved meanwhile.
                        var analysis = Task.Run(async () =>
                        {
                            var forNative = file is { Kind: not AppFileKind.Native } ? options : options with
                            {
                                DebugFile = await DebugFiles.ProvideAsync(path, app is null ? copies.SourceFoldersOf(path) : [app.SourceDirectoryOf(path)], nativeDir, options, ct).ConfigureAwait(false),
                            };
                            return file is null
                                ? await NativeBinaryAnalyzer.AnalyzeAsync(path, rel, abi, forNative, ct).ConfigureAwait(false)
                                : await AppFileAnalyzer.AnalyzeAsync(path, rel, file, forNative, forDotNet, ct).ConfigureAwait(false);
                        }, ct);
                        info = await results.WhileAsync(analysis, ct).ConfigureAwait(false);
                        var analyzed = info;
                        info = copies.Describe(EarlierResults.Keep(before, info));
                        engineFailed |= app is null && EngineFailed(options.Engine, analyzed);
                    }
#pragma warning disable CA1031 // One damaged file must not lose the results of the others; the reason is recorded.
                    catch (Exception ex) when (app is not null && ex is not OperationCanceledException)
#pragma warning restore CA1031
                    {
                        app.RecordFailure(path, ex);
                        Print($"  not analyzed: {ex.Message}");
                        continue;
                    }
                    // Ctrl+C also stops the decompiler, and what it left is not a result.
                    ct.ThrowIfCancellationRequested();
                    if (before is not null && before.Sha256 != info.Sha256)
                        Print("  the file changed since the last analysis, so its earlier results are replaced");
                    app?.RecordResult(path, rel, AppFileAnalyzer.AnalyzerOf(info));
                    if (info.Kind == AppFileKind.Native)
                        Print($"  {info.Format} {info.Architecture} {info.Bitness}-bit | imports {info.Imports.Count}, exports {info.Exports.Count}, JNI {info.JniBindings.Count}, URLs {info.Urls.Count}, BLE UUIDs {info.BleUuids.Count(Prybar.Native.Extractors.NativeArtifactExtractor.IsBluetoothBaseUuid)}, libs {string.Join('/', info.Libraries.Select(l => l.Library))}");
                    if (info.Functions.Count > 0)
                        Console.WriteLine($"  {EngineLabel(NativeBinaryAnalyzer.FunctionEngine(info))}: {info.Functions.Count} functions{(info.Functions.Any(f => f.Pseudocode is not null) ? " with pseudocode" : string.Empty)}");
                    if (DescribeDebugFile(info) is { } debugFile)
                        Console.WriteLine($"  {debugFile}");
                    if (info.Kind != AppFileKind.Native || info.TypeTotal > 0 || info.SourceFolder is not null)
                        Print(DescribeCode(info));
                    foreach (var lim in info.Limitations)
                        Print($"  limitation: {info.Engine?.FullMessages.GetValueOrDefault(lim) ?? lim}");
                    await results.AddAsync(info, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                if (results.Unsaved > 0)
                    await results.TrySaveAsync(results.ShortPatience, CancellationToken.None).ConfigureAwait(false);
                await Console.Error.WriteLineAsync($"Stopped before the end: {results.All.Count} of {targets.Count} files were analyzed, and {(results.Unsaved == 0 ? "they are saved" : $"{results.Unsaved} of them could not be saved")}. Run the same command again for the rest.").ConfigureAwait(false);
                throw;
            }

            await results.SaveAsync(isFinished: true, ct).ConfigureAwait(false);

            // Diagram: Java ↔ native bridge, when JNI bindings exist.
            var jniBindings = results.All.SelectMany(r => r.JniBindings.Select(j => (Library: Path.GetFileName(r.Path), Binding: j))).ToList();
            if (jniBindings.Count > 0)
            {
                var diagramsDir = Path.Combine(projectDir, "output", "diagrams");
                Directory.CreateDirectory(diagramsDir);
                await File.WriteAllTextAsync(Path.Combine(diagramsDir, "jni-bridge.mmd"), BuildJniDiagram(project, jniBindings), ct).ConfigureAwait(false);
                Console.WriteLine($"  Diagram:     {Path.Combine(diagramsDir, "jni-bridge.mmd")}");
            }

            Console.WriteLine();
            Console.WriteLine(app?.IsEmpty == true ? "Nothing to analyze: the folder holds no files." : "Native analysis complete. Knowledge base updated.");
            Console.WriteLine($"  Binaries:    {results.All.Count} analyzed, {results.Stored} in knowledge");
            if (results.Kept > 0)
                Console.WriteLine($"               {results.Kept} from an earlier run kept: not analyzed this time, and not known to have changed");
            if (results.Dropped > 0)
                Console.WriteLine($"               {results.Dropped} from an earlier run removed: gone or changed");
            Console.WriteLine($"  JNI exports: {results.All.Sum(r => r.JniBindings.Count)}");
            Console.WriteLine($"  URLs:        {results.All.Sum(r => r.Urls.Count)}");
            Console.WriteLine($"  {DescribeFunctionCount([.. results.All.Select(r => r.Functions)])}");
            var unknowns = results.Unknowns;
            Console.WriteLine($"  Unknowns:    {unknowns.Added} new{(unknowns.Reopened > 0 ? $", {unknowns.Reopened} reopened" : string.Empty)} (knowledge/{UnknownsFile})");
            if (unknowns.KeptClosed > 0)
                Console.WriteLine($"               {unknowns.KeptClosed} raised again but left closed, because they were not closed by a re-analysis");
            if (app is not null)
            {
                var notAnalyzed = app.ToInventory(isFinished: true).NotAnalyzed;
                Console.WriteLine($"  App files:   {notAnalyzed.Values.Sum()} not analyzed (knowledge/{NativeKnowledge.InventoryFile})");
                foreach (var (reason, count) in notAnalyzed)
                    Print($"    {count,6}  {reason}");
                Console.WriteLine("  Read by:");
                foreach (var line in NativeAppRun.DescribeAnalyzers(app.ToInventory(isFinished: true)))
                    Print($"    {line}");
                if (!app.IsEmpty)
                    Console.WriteLine($"  Next:        prybar export native-report --project {project}");
            }

            await projectStore.RefreshStatusAsync(project, ct).ConfigureAwait(false);
            if (app is not null && selection.Error is null && AppEngineError(options.Engine, results.All, app.Failed) is { } appError)
            {
                await Console.Error.WriteLineAsync($"Error: {TerminalText.Escape(appError)}").ConfigureAwait(false);
                return 1;
            }
            if (engineFailed && selection.Error is null)
                await Console.Error.WriteLineAsync($"Error: {EngineLabel(options.Engine == NativeEngine.Ghidra ? "ghidra" : "zword")} did not recover functions from every file; see the limitations above.").ConfigureAwait(false);
            return selection.Error is null && ilspyError is null && !engineFailed ? 0 : 1;
        });

        return analyzeCmd;
    }

    /// <summary>Looks for ilspycmd and says what was found. Returns an error only when a path was given that does not work.</summary>
    private static async Task<(DotNetOptions Options, string? Error)> FindIlspyAsync(DotNetOptions options, NativeEngine engine, string? path, IIlspyRunner? replacement, CancellationToken ct)
    {
        if (engine == NativeEngine.None)
        {
            Console.WriteLine("ILSpy: not used, because of --engine none (types, P/Invoke and texts of .NET files only)");
            return (options with { NoToolReason = "no external tool was used, because of --engine none", NextStep = "Run the same `prybar native analyze` command again without --engine none." }, null);
        }
        if (path is null && replacement is null && IlspyLocator.EnvironmentWarning() is { } warning)
            await Console.Error.WriteLineAsync($"Warning: {warning}").ConfigureAwait(false);
        var runner = replacement ?? (IlspyLocator.Find(path) is { } found ? new IlspyRunner(found) : null);
        var (tool, problem) = runner is null ? (null, null) : await IlspyTool.StartAsync(runner, ct).ConfigureAwait(false);
        if (tool is not null)
        {
            Console.WriteLine($"ILSpy: ilspycmd {tool.Version} ({runner!.ExecutablePath}){(tool.UntestedVersionNote is { } note ? Environment.NewLine + "Note: " + note : string.Empty)}");
            return (options with { Ilspy = tool }, null);
        }
        var reason = problem ?? $"ilspycmd was not found{(path is null ? string.Empty : $" at '{path}'")}";
        if (path is null)
        {
            Print($"ILSpy: {reason}, so .NET files are read without their C# source. {IlspyLocator.InstallHint}.");
            return (options with { NoToolReason = reason }, null);
        }
        await Console.Error.WriteLineAsync(TerminalText.Escape($"Error: {reason}. .NET files are read without their C# source.")).ConfigureAwait(false);
        return (options with { NoToolReason = reason }, reason);
    }

    /// <param name="files">The functions of each file.</param>
    internal static string DescribeFunctionCount(IReadOnlyCollection<IReadOnlyCollection<NativeFunction>> files)
    {
        const string Indent = "               ";
        // A file whose origins were never determined has no unknown functions, only functions that nobody asked about.
        List<NativeFunction> known = [.. files.Where(OriginCounts.AreKnown).SelectMany(f => f)];
        var total = files.Sum(f => f.Count);
        var stubs = known.Count(f => f is { IsThunk: true, Origin: CodeOrigin.Unknown });
        return $"Functions:   {total}{OriginCounts.Describe(known)}"
            + (stubs == 0 ? string.Empty : $"{Environment.NewLine}{Indent}{stubs} of the unknown ones {(stubs == 1 ? "is a stub, which only jumps" : "are stubs, which only jump")} to another function")
            + (known.Count == 0 || known.Count == total ? string.Empty : $"{Environment.NewLine}{Indent}{total - known.Count} more {(total - known.Count == 1 ? "is" : "are")} in files for which nothing says whose code it is, such as those that zword read");
    }

    /// <summary>Null when there is nothing to say, or when a limitation says it.</summary>
    internal static string? DescribeDebugFile(NativeBinaryInfo info) => info.DebugFile switch
    {
        { State: DebugFileState.Used } file => $"debug file: {TerminalText.Escape(file.Name)}, used for names, types and source files",
        { State: DebugFileState.NotUsed } file when info.Functions.Count > 0 && NativeBinaryAnalyzer.OnlyGhidraCouldUseDebugFile(info) =>
            $"debug file: {TerminalText.Escape(file.Name)} was found, but {(NativeBinaryAnalyzer.GhidraFailed(info) ? "Ghidra failed, and only Ghidra can use it" : "only Ghidra can use it (--engine ghidra)")}",
        _ => null,
    };

    private static string DescribeCode(NativeBinaryInfo info)
    {
        var calls = info.Urls.Count(u => u.HttpMethod is not null);
        var found = info.Kind is AppFileKind.ElectronArchive or AppFileKind.ElectronFolder
            ? "JavaScript"
            : $".NET | types {info.TypeTotal}, P/Invoke {info.Imports.Count(i => i.DeclaredBy is not null)}";
        return $"  {found} | HTTP calls {(calls == 0 ? "none recognized" : calls)}, other addresses {info.Urls.Count - calls}{(info.SourceFolder is null ? string.Empty : $" | {info.SourceFileCount} C# files in {info.SourceFolder}")}";
    }

    private static Command CreateSearchCmd(IServiceProvider services)
    {
        var searchCmd = new Command("search", "Bounded search across native strings, symbols, JNI bindings and function names in knowledge/native-binaries.json, and the C# source in native/source");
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

            foreach (var line in await SearchAsync(services, project, query, limit, ct).ConfigureAwait(false))
                Print(line);
        });

        return searchCmd;
    }

    /// <summary>The lines that <c>native search</c> prints. They can hold text from the files, so they are not safe for a terminal yet.</summary>
    internal static async Task<IReadOnlyList<string>> SearchAsync(IServiceProvider services, string project, string query, int limit, CancellationToken ct)
    {
        var binaries = await LoadKnowledgeAsync(services, project, ct).ConfigureAwait(false);
        if (binaries is null)
            return [];

        using var scope = services.CreateScope();
        // People and agents copy these lines, so credentials are hidden as in an export.
        var redactor = await ExportCommand.CreateRedactorForFilesAsync(scope.ServiceProvider).ConfigureAwait(false);
        var source = new SourceSearch(scope.ServiceProvider.GetRequiredService<IProjectStore>().GetProjectDirectory(project), binaries, query, code => redactor.RedactFound("source", code));
        var hits = Search([.. binaries.Select(b => b with { Functions = [.. b.Functions.Select(f => f with { ReferencedStrings = TrafficRedactor.RedactNamed(f.ReferencedStrings, f.Pseudocode) })] })], query, redactor.RedactFound).Concat(source.Find(ct)).ToList();
        var shown = hits.Take(limit).Select(h => $"{redactor.RedactFound("name", h.Binary)}  {h.Kind,-9} {h.Value}").ToList();
        var lines = new List<string>(shown);
        if (hits.Count > 0)
            lines.Add(string.Empty);
        lines.Add(hits.Count == 0 ? $"No matches for '{query}' in what is stored."
            : hits.Count > limit ? $"{limit} of {hits.Count} hits shown; raise --limit to see the rest." : $"{hits.Count} hit(s).");
        if (shown.Sum(TrafficRedactor.CountHidden) > 0)
            lines.Add(ExportCommand.DescribeRedaction(string.Join('\n', shown), redactor));
        lines.AddRange(binaries.SelectMany(SearchGaps).Concat(source.Gaps).Select(gap => $"Incomplete: {redactor.RedactFound("note", gap)}"));
        lines.Add("Strings inside binaries are not stored in knowledge; strings referenced by functions need `prybar native analyze` with zword or Ghidra.");
        return lines;
    }

    private static Command CreateFunctionCmd(IServiceProvider services)
    {
        var fnCmd = new Command("function", "Print a function dossier (origin, signature, callers, callees, referenced strings, pseudocode) from knowledge, asking zword for what is not stored");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        var nameOption = new Option<string>("--name") { Description = "Function name, with or without its class or namespace, sub_<address> or 0x address. When several functions have the name, they are listed with their addresses", Required = true };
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

            foreach (var text in await DescribeFunctionAsync(services, project, name, parseResult.GetValue(binaryOption), parseResult.GetValue(zwordPathOption),
                TimeSpan.FromMinutes(parseResult.GetValue(zwordTimeoutOption)), ct).ConfigureAwait(false))
                Console.WriteLine(text);
        });

        return fnCmd;
    }

    /// <summary>What <c>native function</c> prints. The texts are safe for a terminal, and credentials are hidden as in an export.</summary>
    internal static async Task<IReadOnlyList<string>> DescribeFunctionAsync(IServiceProvider services, string project, string name, string? binaryName, string? zwordPath, TimeSpan timeout, CancellationToken ct)
    {
        var binaries = await LoadKnowledgeAsync(services, project, ct).ConfigureAwait(false);
        if (binaries is null)
            return [];
        if (binaryName is not null && !binaries.Any(b => Path.GetFileName(b.Path).Equals(binaryName, StringComparison.OrdinalIgnoreCase)))
            return [TerminalText.Escape($"There is no binary named '{binaryName}' in this project. It has: {string.Join(", ", binaries.Select(b => Path.GetFileName(b.Path)))}.")];

        using var scope = services.CreateScope();
        var redactor = await ExportCommand.CreateRedactorForFilesAsync(scope.ServiceProvider).ConfigureAwait(false);
        var projectDir = scope.ServiceProvider.GetRequiredService<IProjectStore>().GetProjectDirectory(project);
        var zword = NativeEngineSelection.Select(new NativeAnalysisOptions { Engine = NativeEngine.Zword, ZwordPath = zwordPath });
        var lookup = new NativeFunctionLookup(projectDir, zword.Zword, zword.Error, timeout, redactor.RedactFound);
        var dossiers = await lookup.FindAsync(binaries, name, binaryName, ct).ConfigureAwait(false);

        var texts = new List<string>(dossiers);
        if (dossiers.Count == 0)
        {
            texts.AddRange(lookup.Misses.Select(Safe));
            if (!lookup.IsType)
            {
                texts.Add(binaries.Any(b => b.Functions.Count > 0)
                    ? $"Try `prybar native search --project {project} --query {name}`."
                    : "No functions in knowledge. Run `prybar native analyze` with zword or Ghidra available (optionally --decompile).");
            }
        }
        if (dossiers.Sum(TrafficRedactor.CountHidden) > 0)
            texts.Add(ExportCommand.DescribeRedaction(string.Join('\n', dossiers), redactor));
        if (zwordPath is null && ZwordLocator.EnvironmentWarning() is { } warning)
            texts.Add(TerminalText.Escape($"Warning: {warning}"));
        texts.AddRange(lookup.Notes.Select(note => $"Note: {Safe(note)}"));
        return texts;

        string Safe(string text) => TerminalText.Escape(redactor.RedactFound("note", text));
    }

    private static Option<string?> CreateZwordPathOption() =>
        new("--zword-path") { Description = "zword executable or its folder (default: PRYBAR_ZWORD_PATH / PATH)" };

    private static Option<int> CreateZwordTimeoutOption() =>
        InRange(new("--zword-timeout") { Description = "Wall-clock budget for one zword command, in minutes", DefaultValueFactory = _ => 10 }, 1, MaxTimeoutMinutes);

    /// <summary>Prints one line that can hold text from an analyzed binary.</summary>
    private static void Print(string line) => Console.WriteLine(TerminalText.Escape(line));

    /// <summary>True when the user named an engine and it recovered no functions from a file with code. Call it before earlier results are added.</summary>
    internal static bool EngineFailed(NativeEngine engine, NativeBinaryInfo info) =>
        engine is NativeEngine.Zword or NativeEngine.Ghidra && NativeBinaryAnalyzer.FunctionEngine(info) is null && info.Engine?.Outcome != EngineOutcome.NoCode;

    /// <summary>
    /// Why a named engine failed for an application, or null. An application has many files, so one in which the engine
    /// finds nothing is no error, and a file without code never is. An engine that breaks down on a file is.
    /// </summary>
    internal static string? AppEngineError(NativeEngine engine, IReadOnlyList<NativeBinaryInfo> results, IReadOnlyList<string> notAnalyzed)
    {
        if (engine is not (NativeEngine.Zword or NativeEngine.Ghidra))
            return null;
        var name = engine == NativeEngine.Ghidra ? "Ghidra" : "zword";
        // The other kinds do not go to this engine.
        results = results.Where(r => r.Kind == AppFileKind.Native).ToList();
        var failed = results.Where(r => r.Engine?.Outcome == EngineOutcome.Failed).Select(r => Path.GetFileName(r.Path)).ToList();
        if (failed.Count > 0)
            return $"{name} failed on {Some(failed)}; see the limitations above.";
        if (notAnalyzed.Count > 0)
            return $"These files could not be copied or analyzed: {Some(notAnalyzed)}. The reasons are above.";
        var withCode = results.Where(r => r.Engine?.Outcome != EngineOutcome.NoCode).ToList();
        return withCode.Count > 0 && withCode.All(r => r.Engine?.Outcome != EngineOutcome.FunctionsFound)
            ? $"{name} did not find functions in any file with code; see the limitations above." : null;

        static string Some(IReadOnlyList<string> names) => string.Join(", ", names.Take(5)) + (names.Count > 5 ? $" and {names.Count - 5} more" : string.Empty);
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
        var ghidraNotFound = options is { Engine: NativeEngine.Auto, UseGhidra: true } && !string.IsNullOrWhiteSpace(options.GhidraPath) && selection.GhidraLauncher is null
            ? $"{Environment.NewLine}Note: Ghidra was not found at '{options.GhidraPath}', so it is not used." : null;
        if (selection.Zword is null)
        {
            return selection.GhidraLauncher is null
                ? $"Engine: none found, running static providers only (put zword on PATH{(options.UseGhidra ? " or set GHIDRA_INSTALL_DIR" : string.Empty)} for functions and pseudocode).{ghidraNotFound}"
                : $"Engine: Ghidra ({selection.GhidraLauncher})";
        }
        var hasGhidraOptions = options.GhidraPath is not null || options.GhidraLanguageId is not null;
        if (selection.GhidraLauncher is not null)
        {
            return $"Engine: zword ({selection.Zword.ExecutablePath}); for 32-bit Windows programs Ghidra ({selection.GhidraLauncher})"
                + (hasGhidraOptions ? Environment.NewLine + "Note: Ghidra options apply only to 32-bit Windows programs and to files on which zword fails. Pass --engine ghidra to use Ghidra for all files." : string.Empty);
        }
        return $"Engine: zword ({selection.Zword.ExecutablePath})"
            + (ghidraNotFound ?? (hasGhidraOptions ? Environment.NewLine + "Note: Ghidra options apply only if zword fails. Pass --engine ghidra to use Ghidra." : string.Empty));
    }

    /// <param name="binaries">What is stored.</param>
    /// <param name="query">The text to look for.</param>
    /// <param name="hide">Hides credentials in a text of the given kind.</param>
    internal static IEnumerable<(string Binary, string Kind, string Value)> Search(IReadOnlyList<NativeBinaryInfo> binaries, string query, Func<string, string, string> hide)
    {
        foreach (var b in binaries)
        {
            var name = Path.GetFileName(b.Path);
            foreach (var t in b.Types.Where(t => t.Name.Contains(query, StringComparison.OrdinalIgnoreCase)))
                yield return (name, "type", $"{t.Kind} {hide("type", t.Name)}");
            foreach (var s in b.Exports.Where(s => s.Name.Contains(query, StringComparison.OrdinalIgnoreCase)))
                yield return (name, "export", hide("export", s.Name));
            foreach (var s in b.Imports.Where(s => s.Name.Contains(query, StringComparison.OrdinalIgnoreCase)))
                yield return (name, "import", hide("import", s.DeclaredBy is null ? s.Name : $"{s.Name} in {s.Library}, declared by {s.DeclaredBy}"));
            foreach (var l in b.NeededLibraries.Concat(b.Libraries.Select(l => l.Library)).Distinct(StringComparer.OrdinalIgnoreCase).Where(l => l.Contains(query, StringComparison.OrdinalIgnoreCase)))
                yield return (name, "library", hide("library", l));
            foreach (var j in b.JniBindings.Where(j => j.JavaClass.Contains(query, StringComparison.OrdinalIgnoreCase) || j.JavaMethod.Contains(query, StringComparison.OrdinalIgnoreCase)))
                yield return (name, "jni", hide("jni", $"{j.JavaClass}.{j.JavaMethod} -> {j.Symbol}"));
            foreach (var u in b.Urls.Where(u => u.Url.Contains(query, StringComparison.OrdinalIgnoreCase)))
                yield return (name, "url", u.HttpMethod is null ? hide("url", u.Url) : $"{u.HttpMethod} {hide("url", u.Url)} ({hide("name", u.SourceFile ?? "unknown")}:{u.LineNumber})");
            foreach (var u in b.BleUuids.Where(u => u.Contains(query, StringComparison.OrdinalIgnoreCase)))
                yield return (name, "ble-uuid", u);
            foreach (var f in b.Functions)
            {
                var function = f.FullName ?? f.Name;
                if (f.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || function.Contains(query, StringComparison.OrdinalIgnoreCase))
                    yield return (name, "function", $"{hide("function", function)} @ {f.EntryAddress}");
                foreach (var s in f.ReferencedStrings.Where(s => s.Contains(query, StringComparison.OrdinalIgnoreCase)))
                    yield return (name, "string", $"\"{CStringEscapes.Encode(hide("string", s))}\" in {hide("function", function)}");
            }
        }
    }

    /// <summary>What a search of the stored data cannot find in this binary.</summary>
    internal static IEnumerable<string> SearchGaps(NativeBinaryInfo binary)
    {
        var name = Path.GetFileName(binary.Path);
        if (binary.UnreadLibraries.Count > 0)
            yield return $"{name}: {binary.UnreadLibraries.Count} {(binary.UnreadLibraries.Count == 1 ? "library" : "libraries")} packed inside were not read, so not searched: {string.Join(", ", binary.UnreadLibraries.Take(40))}{(binary.UnreadLibraries.Count > 40 ? $" and {binary.UnreadLibraries.Count - 40} more" : string.Empty)}.";
        if (binary.Kind == AppFileKind.DotNet && binary.SourceFolder is null)
            yield return $"{name}: there is no C# source, so only names and addresses from the metadata were searched.";
        if (binary.Kind != AppFileKind.Native)
        {
            if (binary.TypeTotal > binary.Types.Count)
                yield return $"{name}: only {binary.Types.Count} of {binary.TypeTotal} types are stored; the source in {binary.SourceFolder ?? "a decompiler"} has all of them.";
            yield break;
        }
        if (binary.Functions.Count == 0 && binary.Limitations.Contains(NativeBinaryAnalyzer.NoCode))
            yield return $"{name}: nothing in it is marked as code, so there are no functions to search.";
        else if (binary.Functions.Count == 0)
            yield return $"{name}: no functions are stored, so function names and the strings they use were not searched.";
        else if (binary.FunctionTotal > binary.Functions.Count)
            yield return $"{name}: only {binary.Functions.Count} of {binary.FunctionTotal} functions are stored (raise --max-functions in `prybar native analyze`).";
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
            throw new CliException($"No native knowledge yet. Run `prybar native analyze --project {project}` first.");

        return await ReadBinariesAsync(path, ct).ConfigureAwait(false);
    }

    private static async Task<List<NativeBinaryInfo>> ReadBinariesAsync(string path, CancellationToken ct) =>
        [.. (await KnowledgeReader.ReadBinariesAsync(path, ct).ConfigureAwait(false)).Binaries];

    private static Task<List<ResidualUnknown>> ReadUnknownsAsync(string path, CancellationToken ct) =>
        KnowledgeReader.ReadListAsync<ResidualUnknown>(path, "unknowns", ct);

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

    private static readonly string[] AnalyzerSources = ["elf-reader", "format-detector", "strings", .. NativeKnowledge.AppSources];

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
