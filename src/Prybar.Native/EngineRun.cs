using System.Globalization;
using System.Text.Json;
using Prybar.Core.Models;
using Prybar.Native.Ghidra;
using Prybar.Native.Zword;

namespace Prybar.Native;

/// <summary>
/// Runs the selected decompiler engine for one binary and records its evidence, limitations and unknowns in the
/// lists of <see cref="NativeBinaryAnalyzer"/>.
/// </summary>
internal sealed class EngineRun(
    string binaryPath,
    string artifact,
    string sha,
    BinaryDetection detection,
    byte[] image,
    RecordedDebugFile? debugFile,
    NativeAnalysisOptions options,
    List<string> providers,
    List<Evidence> evidence,
    List<ResidualUnknown> unknowns,
    List<string> limitations)
{
    private const string AnalyzeCommand = "prybar native analyze --project <name> --decompile";

    // These texts are stored in knowledge and compared later; do not reword.
    internal const string GhidraRunFailed = "Ghidra run failed: ";
    internal const string ZwordRunFailed = "zword run failed: ";
    internal const string NoPseudocode = "Pseudocode not exported — re-run with --decompile to include it.";

    /// <summary>See <see cref="AnalysisSeconds"/>: up to half an hour, the option does not change the time for the analysis.</summary>
    internal const string MoreTime = "Raise --ghidra-timeout (in minutes; the analysis only gets more time with a value above 30) and run the analysis again.";
    internal const string AnalysisTimedOut = "Ghidra stopped its analysis at the time limit; functions, calls and names can be missing. " + MoreTime;

    private readonly string _fileName = Path.GetFileName(binaryPath);
    private readonly List<string> _zwordNotes = [];
    private readonly List<EngineGap> _gaps = [];
    private readonly List<string> _functionNotes = [];
    private EngineOutcome _outcome;
    private bool _tablesTried;
    private bool _zwordStoodIn;
    private IReadOnlySet<ulong> _starts = new HashSet<ulong>();
    private RecordedDebugFile? _debugFile = debugFile;

    /// <summary>Whether Ghidra loaded a debug file; null as long as there are no functions from Ghidra.</summary>
    private bool? _debugFileLoaded;

    /// <summary>The engine read the file and found nothing in it, which is no failure.</summary>
    private bool _foundNothing;
    private readonly string _workDir = options.WorkDirectory ?? Path.Combine(Path.GetTempPath(), "prybar-native");

    public IReadOnlyList<NativeFunction> Functions { get; private set; } = [];

    public int? FunctionTotal { get; private set; }

    /// <summary>Null when the program names no debug file.</summary>
    public DebugFileInfo? DebugFile => _debugFile?.InfoFor(_debugFileLoaded);

    /// <summary>PE or Mach-O tables read by zword; null when none could be read.</summary>
    public ZwordTables? Tables { get; private set; }

    /// <summary>Where the engines are on this computer.</summary>
    public IReadOnlyList<string?> EnginePaths { get; private set; } = [];

    public EngineReport Report => new(Functions.Count > 0 ? EngineOutcome.FunctionsFound : _outcome, _gaps) { FunctionNotes = _functionNotes, ZwordStoodIn = _zwordStoodIn, Starts = _starts,
        GhidraRuledOut = options.Engine == NativeEngine.Zword || !options.UseGhidra,
        DebugFileNote = DebugFile?.State == DebugFileState.NotFound ? null : _debugFile?.NoteFor(_debugFileLoaded) };

    /// <summary>Records why there are no functions. The reason alone is used when functions of an earlier run stay.</summary>
    private void AddGap(string limitation, string? reason)
    {
        limitations.Add(limitation);
        _gaps.Add(new EngineGap(limitation, reason));
    }

    /// <summary>
    /// True for a 32-bit x86 Windows program when the user named no engine. Zword misses many call arguments there.
    /// A .NET file can have the same header, so the caller checks for that.
    /// </summary>
    internal static bool PrefersGhidra(BinaryDetection detection, NativeEngine engine) =>
        engine == NativeEngine.Auto && detection is { Format: BinaryFormat.Pe, Bitness: 32, Architecture: "x86" };

    /// <summary>Whether Ghidra is the first engine for this program, not only the one that steps in when zword fails.</summary>
    internal static bool StartsWithGhidra(byte[] image, string fileName, NativeAnalysisOptions options)
    {
        var selection = NativeEngineSelection.Select(options);
        var detection = BinaryFormatDetector.Detect(image);
        return selection.GhidraLauncher is not null && !CodeCheck.HasNoCode(image, detection.Format)
            && (selection.Zword is null || (PrefersGhidra(detection, options.Engine) && !IsDotNet(image, fileName)));
    }

    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (options.Engine == NativeEngine.None)
        {
            AddGap("Functions, call graph and pseudocode were not looked for (--engine none).", "they were not looked for (--engine none).");
            return;
        }

        var selection = NativeEngineSelection.Select(options);
        EnginePaths = [selection.Zword?.ExecutablePath, selection.GhidraLauncher];
        if (CodeCheck.HasNoCode(image, detection.Format))
        {
            // Zword still reads the tables: a library can consist of forwarded exports only.
            var error = selection.Zword is null ? null : await RunZwordAsync(selection.Zword, ct).ConfigureAwait(false);
            if (Functions.Count > 0)
                return;
            _outcome = EngineOutcome.NoCode;
            if (error is not null && !_foundNothing)
            {
                _outcome = EngineOutcome.Failed;
                AddGap(ZwordRunFailed + error, ZwordRunFailed + error);
            }
            AddGap(NativeBinaryAnalyzer.NoCode, NativeBinaryAnalyzer.NoCode);
            return;
        }

        _outcome = EngineOutcome.Failed;
        if (selection.MissingEngine is not null)
        {
            AddGap($"{selection.Error} Functions, call graph and pseudocode were not recovered.", selection.Error);
            AddUnknown($"{selection.MissingEngine}-missing", $"What does the native code in {_fileName} actually do? (no decompiler ran)", selection.MissingEngine,
                $"{selection.Error} Then re-run `{AnalyzeCommand}`.");
            return;
        }

        var prefersGhidra = PrefersGhidra(detection, options.Engine) && !IsDotNet(image, _fileName);
        if (prefersGhidra && selection.GhidraLauncher is not null)
        {
            await RunGhidraFirstAsync(selection.GhidraLauncher, selection.Zword, ct).ConfigureAwait(false);
            return;
        }

        string? zwordError = null;
        if (selection.Zword is not null)
        {
            zwordError = await RunZwordAsync(selection.Zword, ct).ConfigureAwait(false);
            if (zwordError is null)
            {
                if (prefersGhidra && options.UseGhidra)
                {
                    _zwordStoodIn = true;
                    AddGap("Ghidra gives better code for 32-bit programs, but it was not found. Install it and set GHIDRA_INSTALL_DIR or pass --ghidra-path, then run the analysis again.",
                        "Ghidra was not found. Set GHIDRA_INSTALL_DIR or pass --ghidra-path.");
                }
                return;
            }
            AddGap(ZwordRunFailed + zwordError, ZwordRunFailed + zwordError);
        }

        if (selection.GhidraLauncher is not null)
        {
            if (zwordError is not null)
                AddGap("Fell back to Ghidra for functions because zword failed.", null);
            if (await RunGhidraAsync(selection.GhidraLauncher, ct).ConfigureAwait(false) is { } ghidraError)
                AddGhidraUnknown(ghidraError);
        }
        else if (zwordError is not null)
        {
            AddUnknown("zword-failed", $"zword could not analyze {_fileName}: {zwordError}", "zword",
                FailureAction(zwordError, "--zword-timeout", "Check that the file is complete and not packed." + (options.UseGhidra ? " Ghidra can be tried with `--engine ghidra`." : string.Empty)));
        }
        else
        {
            _outcome = EngineOutcome.NotRun;
            var reason = $"No decompiler ran ({(options.UseGhidra ? "zword and Ghidra not available" : "zword not available, Ghidra ruled out by --no-ghidra")})";
            AddGap(reason + ", so functions, call graph and pseudocode were not recovered.", reason);
            AddUnknown("decompiler-missing", $"What does the native code in {_fileName} actually do? (no decompiler ran)", "decompiler",
                MissingDecompilerAction(options.UseGhidra));
        }
    }

    /// <summary>The native code of a .NET file is only a start-up stub, which is not worth a slow Ghidra run.</summary>
    private static bool IsDotNet(byte[] image, string fileName)
    {
        using var stream = new MemoryStream(image, writable: false);
        return AppFileClassifier.Classify(stream, fileName).Kind == AppFileKind.DotNet;
    }

    /// <summary>
    /// Ghidra looks for the functions, and zword, when it is there, only reads the tables. If Ghidra has no functions,
    /// zword looks for them too, in the store it already has.
    /// </summary>
    private async Task RunGhidraFirstAsync(string launcher, IZwordRunner? runner, CancellationToken ct)
    {
        ZwordSession? zword = null;
        string? zwordError = null;
        if (runner is not null)
            (zword, zwordError) = await OpenZwordAsync(runner, ct).ConfigureAwait(false);
        using (zword)
        {
            if (zword is not null)
                await ReadTablesAsync(zword, sha, ct).ConfigureAwait(false);

            var ghidraError = await RunGhidraAsync(launcher, ct).ConfigureAwait(false);
            if (ghidraError is null)
            {
                if (zwordError is not null)
                    limitations.Add($"zword could not read the import and export tables: {zwordError}");
                return;
            }

            if (zword is not null)
                zwordError = await SweepWithZwordAsync(zword, ct).ConfigureAwait(false);
            if (zword is not null && zwordError is null)
            {
                const string UsedZword = "Used zword for functions because Ghidra failed.";
                limitations.Add(UsedZword);
                _functionNotes.Add(UsedZword);
                _zwordStoodIn = true;
                return;
            }
            if (zwordError is not null)
                AddGap(ZwordRunFailed + zwordError, ZwordRunFailed + zwordError);
            AddGhidraUnknown(ghidraError);
        }
    }

    private void AddUnknown(string idPrefix, string question, string source, string action) => unknowns.Add(new ResidualUnknown
    {
        Id = $"{idPrefix}-{_fileName}",
        Question = question,
        Source = source,
        Context = artifact,
        SuggestedAction = action,
    });

    private void AddEvidence(EvidenceKind kind, string provider, string location, ConfidenceLevel confidence, IReadOnlyList<string> limits) => evidence.Add(new Evidence
    {
        Kind = kind,
        Provider = provider,
        Artifact = artifact,
        ArtifactSha256 = sha,
        Location = location,
        Confidence = confidence,
        Limitations = limits,
    });

    /// <summary>Returns null when functions were recovered, else why not. Tables that could be read are kept either way.</summary>
    private async Task<string?> RunZwordAsync(IZwordRunner runner, CancellationToken ct)
    {
        var (zword, error) = await OpenZwordAsync(runner, ct).ConfigureAwait(false);
        using (zword)
            return zword is null ? error : await SweepWithZwordAsync(zword, ct).ConfigureAwait(false);
    }

    /// <summary>A zword store that holds the binary. Its run folder can hold the store, so it lives as long as this.</summary>
    private sealed record ZwordSession(ZwordClient Client, string Version, RunDirectory Run) : IDisposable
    {
        public void Dispose() => Run.Dispose();
    }

    private async Task<(ZwordSession? Session, string? Error)> OpenZwordAsync(IZwordRunner runner, CancellationToken ct)
    {
        var (version, versionError) = await new ZwordClient(runner, _workDir, options.ZwordTimeout).GetVersionAsync(ct).ConfigureAwait(false);
        if (version is null)
            return (null, versionError);
        if (ZwordClient.UntestedVersionNote(version) is { } note)
        {
            limitations.Add(note);
            _zwordNotes.Add(note);
        }

        RunDirectory? run = null;
        try
        {
            run = new RunDirectory(_workDir);
            // Zword returns stored results from an existing store, so only an empty one really analyzes again.
            var store = options.UseCache ? NativeBinaryAnalyzer.ZwordStorePath(_workDir, version) : Path.Combine(run.FullPath, "store");
            var client = new ZwordClient(runner, store, options.ZwordTimeout);
            var (id, importError) = await client.ImportAsync(binaryPath, ct).ConfigureAwait(false);
            if (importError is not null)
                return (null, importError);
            if (id != sha)
                return (null, $"zword imported different bytes than Prybar read (id {id})");
            var session = new ZwordSession(client, version, run);
            run = null;
            return (session, null);
        }
        finally
        {
            run?.Dispose();
        }
    }

    internal static string MissingDecompilerAction(bool useGhidra) =>
        $"Put zword on PATH (or set {ZwordLocator.EnvironmentVariable}){(useGhidra ? ", or install Ghidra and set GHIDRA_INSTALL_DIR" : string.Empty)}, then re-run `{AnalyzeCommand}`.";

    /// <summary>What can be done about a failed engine. More time only helps when time was the reason.</summary>
    private string FailureAction(string? error, string timeoutOption, string otherwise)
    {
        if (detection.Format == BinaryFormat.Unknown)
            return "This is not a PE, ELF or Mach-O file. Check that it is the right file, or unpack or decrypt it first." + (options.UseGhidra ? " For raw firmware, name the processor with `--engine ghidra --language <ghidra language id>`." : string.Empty);
        return error?.Contains(ZwordRunner.TimedOut, StringComparison.Ordinal) == true
            ? $"Raise `{timeoutOption} <minutes>`; a file of 40 MB can need 40 minutes or more. Repeating the run with the same limit is not enough, because zword keeps its analysis but writes the result file from the start. `prybar native function` can still be asked for single functions."
            : otherwise;
    }

    private async Task<string?> SweepWithZwordAsync(ZwordSession zword, CancellationToken ct)
    {
        var (client, version, run) = zword;
        (var summary, var sweep, var sweepError, _foundNothing) = await SweepAsync(client, version, run, ct).ConfigureAwait(false);
        var imageId = summary?.ImageId ?? sha;
        if (sweep?.TotalFunctions == 0)
        {
            _foundNothing = sweep.MalformedRows == 0;
            sweepError = $"the zword export has no readable function rows ({sweep.MalformedRows} malformed)";
            sweep = null;
        }
        if (_foundNothing)
            _outcome = EngineOutcome.NothingFound;

        if (!_tablesTried)
            await ReadTablesAsync(zword, imageId, ct).ConfigureAwait(false);

        if (sweep is not null)
        {
            MarkExports(sweep.Starts);
            var (names, namesError) = await client.ReadFunctionNamesAsync(imageId, options.MaxFunctions, ct).ConfigureAwait(false);
            Functions = ApplyNames(sweep.Functions, names);
            FunctionTotal = sweep.TotalFunctions;
            RecordFunctions(summary!, sweep, version, namesError);
        }

        if (sweep is not null)
            AddZwordProvider();
        return sweep is null ? sweepError ?? "unknown error" : null;
    }

    /// <summary>
    /// Sweeps the binary, or reuses the exported file of an earlier sweep. The file does not depend on Prybar's options,
    /// and exporting again from zword's store is much slower than the first sweep, so it is kept.
    /// </summary>
    private async Task<(ZwordSweepSummary? Summary, ZwordSweep? Sweep, string? Error, bool FoundNothing)> SweepAsync(ZwordClient client, string version, RunDirectory run, CancellationToken ct)
    {
        var cache = new NativeAnalysisCache(Path.Combine(_workDir, "cache"));
        var key = NativeAnalysisCache.ComputeKey(sha, "zword-sweep", version, string.Empty);
        var tsvPath = Path.ChangeExtension(cache.PathFor(key), ".tsv");
        if (options.UseCache)
        {
            try
            {
                if (File.Exists(tsvPath) && cache.TryGet(key, out var cached))
                {
                    using var doc = JsonDocument.Parse(cached);
                    if (ZwordClient.ParseSweepSummary(doc.RootElement, sha) is { } reused)
                        return (reused, ReadSweep(tsvPath), null, false);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // Corrupt entry, or another run is replacing it: sweep again.
            }
        }

        var fresh = Path.Combine(run.FullPath, "sweep.tsv");
        var (summary, json, error, foundNothing) = await client.SweepAsync(sha, fresh, ct).ConfigureAwait(false);
        if (summary is null)
            return (null, null, error, foundNothing);
        var sweep = ReadSweep(fresh);
        if (options.UseCache)
            await StoreSweepAsync(cache, key, fresh, tsvPath, summary, json, ct).ConfigureAwait(false);
        return (summary, sweep, null, false);
    }

    private ZwordSweep ReadSweep(string path) => ZwordSweepParser.ParseFile(path, options.MaxFunctions, options.Decompile, image);

    private static async Task StoreSweepAsync(NativeAnalysisCache cache, string key, string fresh, string tsvPath, ZwordSweepSummary summary, string json, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(cache.CacheDirectory);
            File.Move(fresh, tsvPath, overwrite: true);
            // Without its summary the file is not reused, so an unfinished sweep is resumed next time.
            if (summary.Pending == 0)
                await cache.PutAsync(key, json, ct).ConfigureAwait(false);
            else
                File.Delete(cache.PathFor(key));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another run is reading the same entry. This run already has its result, and theirs is for the same bytes.
        }
    }

    private void AddZwordProvider()
    {
        if (!providers.Contains("zword"))
            providers.Add("zword");
    }

    /// <summary>Reads the tables of a PE or Mach-O file. ELF tables are read by <see cref="NativeBinaryAnalyzer"/>.</summary>
    private async Task ReadTablesAsync(ZwordSession zword, string imageId, CancellationToken ct)
    {
        _tablesTried = true;
        if (detection.Format is not (BinaryFormat.Pe or BinaryFormat.MachO or BinaryFormat.MachOFat))
            return;
        var tables = await zword.Client.ReadTablesAsync(imageId, detection.Format, ct).ConfigureAwait(false);
        limitations.AddRange(tables.Problems);
        if (!tables.AnyRead)
            return;

        Tables = tables;
        AddZwordProvider();
        AddEvidence(EvidenceKind.Observation, "zword", $"zword {zword.Version}, import and export tables",
            tables.Problems.Count == 0 ? ConfidenceLevel.High : ConfidenceLevel.Medium, [.. _zwordNotes, .. tables.Problems]);
    }

    private void MarkExports(IReadOnlySet<ulong> starts)
    {
        _starts = starts;
        Tables = Tables is null ? null : Tables with { Exports = WithTypes(Tables.Exports, starts) };
    }

    /// <summary>An export is only called a function when an engine found a function start at its address.</summary>
    internal static List<NativeSymbol> WithTypes(IReadOnlyList<NativeSymbol> exports, IReadOnlySet<ulong> starts) =>
        exports.Select(e => e with { Type = e.Address is { } a && starts.Contains(a) ? "function" : "unknown" }).ToList();

    private List<NativeFunction> ApplyNames(IReadOnlyList<NativeFunction> functions, IReadOnlyDictionary<string, string> names)
    {
        var exportNames = (Tables?.Exports ?? [])
            .Where(e => e.Address is not null)
            .GroupBy(e => ZwordSweepParser.FormatAddress(e.Address!.Value), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.Ordinal);
        return functions
            .Select(f => f with { Name = exportNames.GetValueOrDefault(f.EntryAddress) ?? names.GetValueOrDefault(f.EntryAddress) ?? f.Name })
            .Select(f => f with { IsGeneratedName = f.Name.StartsWith("sub_", StringComparison.Ordinal) })
            .ToList();
    }

    private void RecordFunctions(ZwordSweepSummary summary, ZwordSweep sweep, string version, string? namesError)
    {
        var found = new List<string>();
        if (summary.SliceArchitecture is { } slice)
            found.Add($"Universal file: zword analyzed only the {slice} slice.");
        if (summary.DiscoveryStatus != "complete")
            found.Add(string.Create(CultureInfo.InvariantCulture, $"Function discovery was {summary.DiscoveryStatus} ({summary.UnexploredBytes} bytes unexplored); functions may be missing."));
        if (summary.Pending > 0)
            found.Add(string.Create(CultureInfo.InvariantCulture, $"The sweep stopped with {summary.Pending} functions not analyzed; re-run to resume."));
        if (sweep.Fragments > 0)
            found.Add(string.Create(CultureInfo.InvariantCulture, $"{sweep.Fragments} of {sweep.TotalFunctions} entries are split-off parts of another function, not functions of their own."));
        if (sweep.NotDecompiled > 0)
            found.Add(string.Create(CultureInfo.InvariantCulture, $"{sweep.NotDecompiled} of {sweep.TotalFunctions} functions could not be decompiled."));
        if (sweep.MalformedRows > 0 || sweep.TotalFunctions != summary.Exported)
            found.Add(string.Create(CultureInfo.InvariantCulture, $"Read {sweep.TotalFunctions} of {summary.Exported} exported functions ({sweep.MalformedRows} malformed rows skipped)."));
        if (sweep.TotalFunctions > sweep.Functions.Count)
            found.Add(string.Create(CultureInfo.InvariantCulture, $"Function list truncated to {sweep.Functions.Count} of {sweep.TotalFunctions} (raise --max-functions)."));
        if (namesError is not null)
            found.Add($"zword function names incomplete: {namesError}");
        found.Add("Callers and callees are not stored for zword; `prybar native function` asks for one function. Referenced strings come from the pseudocode and can be incomplete.");
        if (!options.Decompile)
            found.Add(NoPseudocode);
        if (_debugFile?.NoteFor(null) is { } note)
            found.Add(note);

        // Everything a reader must know about the functions goes into the evidence too, because that is what a later run keeps.
        string[] general = [.. _zwordNotes, "Static analysis; function starts, types and call arguments are inferred, also where the status is complete", "Referenced strings are those zword resolved in the pseudocode; others can be missing"];
        if (sweep.Complete > 0)
        {
            AddEvidence(EvidenceKind.Derivation, "zword", string.Create(CultureInfo.InvariantCulture, $"zword {version}, {sweep.Complete} functions with status complete"),
                ConfidenceLevel.High, [.. general, .. found]);
        }
        if (sweep.Partial > 0)
        {
            var partial = string.Create(CultureInfo.InvariantCulture, $"{sweep.Partial} of {sweep.TotalFunctions} functions were decompiled only partially (status partial).");
            AddEvidence(EvidenceKind.Derivation, "zword", string.Create(CultureInfo.InvariantCulture, $"zword {version}, {sweep.Partial} functions with status partial"),
                ConfidenceLevel.Medium, [.. general, partial, .. found]);
            found.Insert(0, partial);
        }

        limitations.AddRange(found);
        _functionNotes.AddRange(found);
    }

    /// <summary>Returns null when functions were recovered, else why not.</summary>
    private async Task<string?> RunGhidraAsync(string launcher, CancellationToken ct)
    {
        var ghidra = await ExportWithGhidraAsync(launcher, ct).ConfigureAwait(false);
        if (ghidra.Export is { Functions.Count: 0 })
        {
            // An analysis that was stopped does not show that there are none.
            _outcome = ghidra.TimedOut ? EngineOutcome.Failed : EngineOutcome.NothingFound;
            ghidra = new GhidraOutcome(null, false, ghidra.TimedOut ? "it stopped its analysis at the time limit and had found no functions" : "the export has no functions");
        }
        if (ghidra.Export is null)
        {
            var error = ghidra.Error ?? "unknown error";
            AddGap(GhidraRunFailed + error, GhidraRunFailed + error);
            return error;
        }

        providers.Add("ghidra");
        Functions = ghidra.Export.Functions;
        FunctionTotal = ghidra.Export.FunctionCount;
        MarkExports(ghidra.Export.Starts);
        _debugFileLoaded = ghidra.Export.DebugFileLoaded;
        if (options.DebugFile is { } provided)
            _debugFile?.Remember(provided, sha, ghidra.Export.DebugFileLoaded);
        AddEvidence(EvidenceKind.Derivation, "ghidra", $"language={ghidra.Export.LanguageId} imageBase={ghidra.Export.ImageBase}",
            ConfidenceLevel.High, BuildGhidraLimitations(ghidra));
        var notes = new List<string>();
        if (ghidra.TimedOut)
            notes.Add(AnalysisTimedOut);
        if (_debugFile?.NoteFor(_debugFileLoaded) is { } note)
            notes.Add(note);
        if (ghidra.Export.Truncated)
            notes.Add($"Ghidra export truncated to {options.MaxFunctions} of {ghidra.Export.FunctionCount} functions (raise --max-functions). Library code and stubs are left out first.");
        if (!options.Decompile)
            notes.Add(NoPseudocode);
        else if (Functions.All(f => f.Pseudocode is null))
            notes.Add("Ghidra exported no pseudocode for any function.");
        limitations.AddRange(notes);
        _functionNotes.AddRange(notes);
        return null;
    }

    private void AddGhidraUnknown(string error) => AddUnknown("ghidra-failed", $"Ghidra could not analyze {_fileName}: {error}", "ghidra",
        detection.Format == BinaryFormat.Unknown
            ? FailureAction(null, string.Empty, string.Empty)
            : $"Read {GhidraHeadlessRunner.LogFileName} in native/work/work/{sha[..12]} when it exists, try `--language <ghidra language id>` (e.g. ARM:LE:32:v8), or raise `--ghidra-timeout <minutes>`.");

    private List<string> BuildGhidraLimitations(GhidraOutcome ghidra)
    {
        var export = ghidra.Export!;
        var list = new List<string> { "Static analysis — call graph edges are resolved calls only; indirect/virtual calls are not followed" };
        // A later run finds this statement here and knows that its own functions may replace these.
        if (ghidra.TimedOut)
            list.Add(AnalysisTimedOut);
        if (export.Truncated)
            list.Add(string.Create(CultureInfo.InvariantCulture, $"Function list truncated to {options.MaxFunctions}; library code and stubs are left out first"));
        if (!options.Decompile)
            list.Add(NoPseudocode);
        // A later run that keeps these functions finds the statement here.
        if (_debugFile?.NoteFor(export.DebugFileLoaded) is { } note)
            list.Add(note);
        if (ghidra.FromCache)
            list.Add("Served from snapshot cache (same bytes, options and script version)");
        return list;
    }

    private sealed record GhidraOutcome(GhidraExport? Export, bool FromCache, string? Error)
    {
        /// <summary>Set when the program should be analyzed again without the debug file.</summary>
        public RecordedDebugFile? Without { get; init; }

        /// <summary>The analysis was stopped at its time limit, so the export can lack functions.</summary>
        public bool TimedOut { get; init; }

        public string? Log { get; init; }

        public bool HasFunctions => Export is { Functions.Count: > 0 };
    }

    /// <summary>
    /// A damaged debug file can take all memory or time of Ghidra, which must not cost the functions that it finds
    /// without one. A later run tries the file again.
    /// </summary>
    private async Task<GhidraOutcome> ExportWithGhidraAsync(string launcher, CancellationToken ct)
    {
        var given = _debugFile;
        var first = await ExportOnceAsync(launcher, given?.Usable, ct).ConfigureAwait(false);
        if (first.Without is null)
            return first;
        _debugFile = first.Without;
        if (first.Log is { } log)
            await GhidraHeadlessRunner.KeepDebugFileLogAsync(RunFolder, first.Error, log, ct).ConfigureAwait(false);
        var second = await ExportOnceAsync(launcher, null, ct).ConfigureAwait(false);
        // When Ghidra fails without it too, the debug file is not the reason.
        if (!second.HasFunctions)
            _debugFile = given;
        return second;
    }

    private string RunFolder => Path.Combine(_workDir, "work", sha[..12]);

    /// <summary>
    /// A third of the time limit for the analysis, the rest for the start and the export. No less than ten minutes, so
    /// that a limit of up to half an hour changes only when Ghidra is stopped from outside.
    /// </summary>
    private static int AnalysisSeconds(TimeSpan limit) => (int)Math.Clamp(limit.TotalSeconds / 3, 600, int.MaxValue);

    private async Task<GhidraOutcome> ExportOnceAsync(string launcher, RecordedDebugFile? debugFile, CancellationToken ct)
    {
        var cache = new NativeAnalysisCache(Path.Combine(_workDir, "cache"));
        var runOptions = new GhidraRunOptions
        {
            Decompile = options.Decompile,
            MaxFunctions = options.MaxFunctions,
            LanguageId = options.GhidraLanguageId,
            ProcessTimeout = options.GhidraTimeout,
            AnalysisTimeoutSeconds = AnalysisSeconds(options.GhidraTimeout),
            DebugFilePath = debugFile?.Path,
            DebugFileSha256 = debugFile?.Sha256,
        };
        var key = NativeAnalysisCache.ComputeKey(sha, "ghidra-export", GhidraHeadlessRunner.ScriptVersion, runOptions.ParameterKey());

        if (options.UseCache)
        {
            try
            {
                if (cache.TryGet(key, out var cached))
                    return new GhidraOutcome(GhidraExportParser.Parse(cached), FromCache: true, null);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // Corrupt, or another run is writing it — fall through and regenerate.
            }
        }

        var runner = new GhidraHeadlessRunner(launcher);
        var result = await runner.RunAsync(binaryPath, RunFolder, runOptions, ct).ConfigureAwait(false);
        // Without Java or with an old Ghidra, a second run would only fail again.
        var withoutDebugFile = result.CannotWork ? null : result.DebugFileFailed ? debugFile?.Unreadable() : debugFile?.Harmful();
        if (!result.Success || result.ExportJson is not { } json)
            return new GhidraOutcome(null, false, result.ErrorMessage ?? "unknown error") { Without = withoutDebugFile, Log = result.Log };

        GhidraExport export;
        try
        {
            export = GhidraExportParser.Parse(json);
        }
        catch (JsonException ex)
        {
            return new GhidraOutcome(null, false, $"export JSON unreadable: {ex.Message}") { Without = withoutDebugFile, Log = result.Log };
        }
        if (debugFile is not null && (export.Functions.Count == 0 || (result.AnalysisTimedOut && !export.DebugFileLoaded)))
            return new GhidraOutcome(null, false, "the analysis with the debug file did not finish") { Without = withoutDebugFile, Log = result.Log };

        // Stored, it would also be served to a run with more time.
        if (options.UseCache && !result.AnalysisTimedOut)
        {
            try
            {
                await cache.PutAsync(key, json, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another run uses the same entry, or it cannot be stored. This run already has its result.
            }
        }
        return new GhidraOutcome(export, false, null) { TimedOut = result.AnalysisTimedOut };
    }
}
