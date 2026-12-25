using System.Text.Json;
using System.Text.Json.Serialization;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Native.Elf;
using Prybar.Native.Extractors;
using Prybar.Native.Ghidra;
using Prybar.Native.Zword;

namespace Prybar.Native;

/// <summary>Which decompiler engine recovers functions. Static header and strings analysis always runs.</summary>
public enum NativeEngine
{
    /// <summary>
    /// Zword when found, else Ghidra, else static analysis only. For 32-bit x86 Windows programs Ghidra comes first, and
    /// zword reads their tables.
    /// </summary>
    Auto,
    Zword,
    Ghidra,
    None,
}

public sealed record NativeAnalysisOptions
{
    public NativeEngine Engine { get; init; } = NativeEngine.Auto;

    /// <summary>Explicit zword executable or folder; null means auto-locate via <see cref="ZwordLocator"/>.</summary>
    public string? ZwordPath { get; init; }

    /// <summary>Replaces the located zword executable (used by tests).</summary>
    public IZwordRunner? ZwordRunner { get; init; }

    /// <summary>Wall-clock budget for one zword command.</summary>
    public TimeSpan ZwordTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Explicit analyzeHeadless path; null means auto-locate via <see cref="GhidraLocator"/>.</summary>
    public string? GhidraPath { get; init; }

    /// <summary>False means never use Ghidra, whatever <see cref="Engine"/> says.</summary>
    public bool UseGhidra { get; init; } = true;

    public bool Decompile { get; init; }
    public int MaxFunctions { get; init; } = 2000;
    public bool UseCache { get; init; } = true;
    public int MinStringLength { get; init; } = 5;

    /// <summary>Directory for caches, engine stores and logs (defaults to <c>&lt;project&gt;/native/work</c>).</summary>
    public string? WorkDirectory { get; init; }

    /// <summary>Ghidra language id override (e.g. <c>ARM:LE:32:v8</c>) when auto-detection picks the wrong processor.</summary>
    public string? GhidraLanguageId { get; init; }

    /// <summary>The debug file (PDB) of the program, as <see cref="DebugFiles.ProvideAsync"/> returns it; null for none.</summary>
    public ProvidedDebugFile? DebugFile { get; init; }

    /// <summary>Wall-clock budget for one headless Ghidra run.</summary>
    public TimeSpan GhidraTimeout { get; init; } = TimeSpan.FromMinutes(30);
}

/// <summary>
/// Orchestrates native binary analysis: cheap, always-on static providers (format detection,
/// ELF symbol tables, strings, artifact extraction, library fingerprints) plus one optional
/// decompiler engine: zword or Ghidra headless. Each provider's contribution is recorded as <see cref="Evidence"/>;
/// what could not be established becomes a <see cref="ResidualUnknown"/>.
/// </summary>
public static class NativeBinaryAnalyzer
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The limitation of a file for which no engine is needed. It states what was checked, not more.</summary>
    public const string NoCode = "No section or segment of this file is marked as code and it has no entry point, so there are no functions to recover. Code inside resources or data was not looked for.";

    // Part of a text that is stored in knowledge and compared later; do not reword. The CLI looks for it too.
    internal const string TablesNotRead = "import and export tables were not read";

    private static readonly string[] PreferredAbiOrder = ["arm64-v8a", "armeabi-v7a", "x86_64", "x86", "armeabi"];

    /// <summary>
    /// Finds native libraries belonging to a decompiled APK. jadx writes resources under
    /// <c>decompiled/resources/lib/&lt;abi&gt;/*.so</c>; apktool under <c>resources/lib/&lt;abi&gt;/*.so</c>.
    /// Only the most capable ABI is returned per library name so each is analyzed once.
    /// </summary>
    public static IReadOnlyList<(string Path, string Abi)> DiscoverApkLibraries(string apkDir)
    {
        ArgumentNullException.ThrowIfNull(apkDir);
        var candidates = new List<(string Path, string Abi)>();
        foreach (var libRoot in new[] { Path.Combine(apkDir, "decompiled", "resources", "lib"), Path.Combine(apkDir, "resources", "lib"), Path.Combine(apkDir, "lib") })
        {
            if (!Directory.Exists(libRoot))
                continue;
            foreach (var abiDir in Directory.EnumerateDirectories(libRoot))
            {
                var abi = Path.GetFileName(abiDir);
                foreach (var so in Directory.EnumerateFiles(abiDir, "*.so", SearchOption.TopDirectoryOnly))
                    candidates.Add((so, abi));
            }
        }

        return candidates
            .GroupBy(c => Path.GetFileName(c.Path), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(c => AbiRank(c.Abi)).First())
            .OrderBy(c => Path.GetFileName(c.Path), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int AbiRank(string abi)
    {
        var idx = Array.IndexOf(PreferredAbiOrder, abi);
        return idx < 0 ? PreferredAbiOrder.Length : idx;
    }

    public static async Task<NativeBinaryInfo> AnalyzeAsync(string binaryPath, string projectRelativePath, string? abi, NativeAnalysisOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(binaryPath);
        ArgumentNullException.ThrowIfNull(options);

        var bytes = await File.ReadAllBytesAsync(binaryPath, ct).ConfigureAwait(false);
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var evidence = new List<Evidence>();
        var unknowns = new List<ResidualUnknown>();
        var limitations = new List<string>();
        var providers = new List<string>();
        var fileName = Path.GetFileName(binaryPath);

        var detection = BinaryFormatDetector.Detect(bytes);
        providers.Add("format-detector");
        evidence.Add(new Evidence
        {
            Kind = EvidenceKind.Derivation,
            Provider = "format-detector",
            Artifact = projectRelativePath,
            ArtifactSha256 = sha,
            Location = "header",
            Confidence = detection.Format == BinaryFormat.Unknown ? ConfidenceLevel.Low : ConfidenceLevel.High,
            Limitations = detection.Format == BinaryFormat.Unknown ? ["Magic bytes not recognized — may be packed, encrypted, or not a native image"] : [],
        });

        ElfInfo? elf = null;
        if (detection.Format == BinaryFormat.Elf)
        {
            try
            {
                elf = ElfReader.Parse(bytes);
                providers.Add("elf-reader");
                evidence.Add(new Evidence
                {
                    Kind = EvidenceKind.Observation,
                    Provider = "elf-reader",
                    Artifact = projectRelativePath,
                    ArtifactSha256 = sha,
                    Location = ".dynsym/.dynamic",
                    Confidence = ConfidenceLevel.High,
                    Limitations = elf.Warnings,
                });
                limitations.AddRange(elf.Warnings);
            }
            catch (InvalidDataException ex)
            {
                limitations.Add($"{ElfFailed}: {ex.Message}");
                unknowns.Add(new ResidualUnknown
                {
                    Id = $"elf-parse-{fileName}",
                    Question = $"Why does {fileName} fail ELF parsing? (packed, truncated, or non-standard layout)",
                    Source = "elf-reader",
                    Context = projectRelativePath,
                    SuggestedAction = "Run `prybar native analyze --engine ghidra` so Ghidra's loaders can attempt the import, or inspect with `readelf -h`.",
                });
            }
        }

        var strings = BinaryStringExtractor.Extract(bytes, options.MinStringLength);
        providers.Add("strings");
        var urls = NativeArtifactExtractor.ExtractUrls(strings, projectRelativePath);
        var uuids = NativeArtifactExtractor.ExtractBleUuids(strings);
        var symbols = (elf?.Imports ?? []).Concat(elf?.Exports ?? []).ToList();
        var libraries = LibraryFingerprinter.Fingerprint(strings, symbols);

        if (urls.Count > 0)
        {
            evidence.Add(new Evidence
            {
                Kind = EvidenceKind.Observation,
                Provider = "strings",
                Artifact = projectRelativePath,
                ArtifactSha256 = sha,
                Location = "string table",
                Confidence = ConfidenceLevel.Medium,
                Limitations = ["URL literals prove the host is referenced, not that it is contacted at runtime", "Format-string URLs need runtime substitution"],
            });
        }
        foreach (var lib in libraries)
        {
            evidence.Add(new Evidence
            {
                Kind = EvidenceKind.Inference,
                Provider = "library-fingerprinter",
                Artifact = projectRelativePath,
                ArtifactSha256 = sha,
                Location = string.Join(',', lib.MatchedIndicators.Take(3)),
                Confidence = lib.Confidence,
                Limitations = ["Fingerprints match embedded strings/symbols; a vendored or modified copy may differ from the upstream library"],
            });
        }

        var debugFile = detection.Format == BinaryFormat.Pe ? await RecordedDebugFile.ReadAsync(bytes, options.DebugFile?.Path, ct).ConfigureAwait(false) : null;
        var run = new EngineRun(binaryPath, projectRelativePath, sha, detection, bytes, debugFile, options, providers, evidence, unknowns, limitations);
        await run.ExecuteAsync(ct).ConfigureAwait(false);
        var report = WithoutPaths(run.Report, evidence, unknowns, limitations,
            [binaryPath, options.WorkDirectory, options.ZwordPath, options.GhidraPath, options.DebugFile?.Path, .. run.EnginePaths]);

        // ElfReader stays the source for ELF; zword reads the PE and Mach-O tables.
        var tables = run.Tables;
        if (tables is null && detection.Format is BinaryFormat.Pe or BinaryFormat.MachO or BinaryFormat.MachOFat)
            limitations.Add($"{detection.Format} {TablesNotRead} ({(options.Engine == NativeEngine.Ghidra ? "--engine ghidra does not use zword; run once without --engine to read them" : "this needs zword")}), so empty lists do not mean there are none.");
        var exports = elf?.Exports ?? tables?.Exports ?? [];
        var jni = NativeArtifactExtractor.ExtractJniBindings(exports);

        if (jni.Count == 0 && elf is not null && elf.Exports.Count > 0 && abi is not null)
        {
            // Java can still reach the library via RegisterNatives; the symbol table alone cannot tell.
            unknowns.Add(new ResidualUnknown
            {
                Id = $"jni-registration-{fileName}",
                Question = $"{fileName} exports no Java_* symbols — does it register natives dynamically (RegisterNatives) or is it only used by other native libs?",
                Source = "elf-reader",
                Context = projectRelativePath,
                SuggestedAction = "Search decompiled Java for System.loadLibrary(\"" + LoadLibraryName(fileName) + "\") and `native` method declarations; run `prybar native search --query RegisterNatives`.",
            });
        }

        return new NativeBinaryInfo
        {
            Path = projectRelativePath,
            Sha256 = sha,
            SizeBytes = bytes.LongLength,
            Format = detection.Format,
            Architecture = elf?.Architecture ?? detection.Architecture,
            Bitness = elf?.Bitness ?? detection.Bitness,
            LittleEndian = elf?.LittleEndian ?? detection.LittleEndian,
            Abi = abi,
            NeededLibraries = elf?.NeededLibraries ?? tables?.Libraries ?? [],
            Imports = elf?.Imports ?? tables?.Imports ?? [],
            Exports = exports,
            JniBindings = jni,
            Urls = urls,
            BleUuids = uuids,
            Libraries = libraries,
            StringCount = strings.Count,
            Functions = run.Functions,
            FunctionTotal = run.FunctionTotal,
            DebugFile = run.DebugFile ?? (detection.Format == BinaryFormat.Pe ? new DebugFileInfo(string.Empty, DebugFileState.NotRecorded, null) : null),
            Providers = providers,
            Evidence = evidence,
            Unknowns = unknowns,
            Limitations = limitations,
            Engine = report,
        };
    }

    /// <summary>
    /// Messages of engines and of the system can hold paths of this computer. What is stored goes into reports and
    /// prompts, so the paths are taken out here, and the full messages are only returned for the console.
    /// </summary>
    private static EngineReport WithoutPaths(EngineReport report, List<Evidence> evidence, List<ResidualUnknown> unknowns, List<string> limitations, IReadOnlyList<string?> known)
    {
        string Hide(string text) => LocalPaths.Hide(text, known);
        var full = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < limitations.Count; i++)
        {
            var hidden = Hide(limitations[i]);
            if (hidden != limitations[i])
                full.TryAdd(hidden, limitations[i]);
            limitations[i] = hidden;
        }
        for (var i = 0; i < evidence.Count; i++)
            evidence[i] = evidence[i] with { Limitations = evidence[i].Limitations.Select(Hide).ToList() };
        for (var i = 0; i < unknowns.Count; i++)
            unknowns[i] = unknowns[i] with { Question = Hide(unknowns[i].Question), SuggestedAction = unknowns[i].SuggestedAction is { } action ? Hide(action) : null };
        return report with
        {
            Gaps = report.Gaps.Select(g => new EngineGap(Hide(g.Limitation), g.Reason is null ? null : Hide(g.Reason))).ToList(),
            FunctionNotes = report.FunctionNotes.Select(Hide).ToList(),
            FullMessages = full,
        };
    }

    /// <summary>One store per zword version, because a new version cannot always reuse old sweeps.</summary>
    public static string ZwordStorePath(string workDirectory, string zwordVersion) => Path.Combine(workDirectory, "zword-store", zwordVersion);

    /// <summary>
    /// Whether a debug file that was found was left aside only because the functions are not from Ghidra. When the file
    /// itself was the reason, a limitation says so.
    /// </summary>
    public static bool OnlyGhidraCouldUseDebugFile(NativeBinaryInfo binary)
    {
        ArgumentNullException.ThrowIfNull(binary);
        return binary.DebugFile?.State == DebugFileState.NotUsed && FunctionEngine(binary) != "ghidra"
            && !binary.Limitations.Any(l => l.StartsWith(RecordedDebugFile.NoteStart, StringComparison.Ordinal));
    }

    /// <summary>Whether the last run tried Ghidra without success. Advice to use Ghidra would then lead nowhere.</summary>
    public static bool GhidraFailed(NativeBinaryInfo binary)
    {
        ArgumentNullException.ThrowIfNull(binary);
        return binary.Limitations.Any(l => l.StartsWith(EngineRun.GhidraRunFailed, StringComparison.Ordinal));
    }

    /// <summary>
    /// The engine the functions of <paramref name="binary"/> came from ("zword" or "ghidra"), or null when no engine
    /// recovered any. Zword can contribute import tables without functions.
    /// </summary>
    public static string? FunctionEngine(NativeBinaryInfo binary)
    {
        ArgumentNullException.ThrowIfNull(binary);
        if (binary.Functions.Count == 0)
            return null;
        return binary.Providers.Contains("ghidra", StringComparer.Ordinal) ? "ghidra"
            : binary.Providers.Contains("zword", StringComparer.Ordinal) ? "zword" : null;
    }

    /// <summary>What stopped a part of the analysis of this file, in a few words; null when nothing did.</summary>
    public static string? ProblemOf(NativeBinaryInfo binary)
    {
        ArgumentNullException.ThrowIfNull(binary);
        if (binary.Evidence.FirstOrDefault(e => e.Kind == EvidenceKind.Unknown && e.Provider is DotNet.DotNetAnalyzer.IlspyProvider or Electron.ElectronAnalyzer.ArchiveProvider) is { } gap)
        {
            return gap.Provider == Electron.ElectronAnalyzer.ArchiveProvider ? "the archive could not be read"
                : binary.Kind == AppFileKind.Native ? "the .NET code inside was not read" : "there is no C# source";
        }
        if (binary.Limitations.Any(l => l.StartsWith(ElfFailed, StringComparison.Ordinal)))
            return "its structure could not be read";
        return binary.Functions.Count == 0 && binary.Limitations.Any(l => l.StartsWith(EngineRun.ZwordRunFailed, StringComparison.Ordinal) || l.StartsWith(EngineRun.GhidraRunFailed, StringComparison.Ordinal))
            ? "the decompiler failed on it" : null;
    }

    private const string ElfFailed = "ELF parse failed";

    /// <summary>Maps <c>libfoo.so</c> to the name Java passes to <c>System.loadLibrary</c> (<c>foo</c>).</summary>
    public static string LoadLibraryName(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        var name = Path.GetFileNameWithoutExtension(fileName);
        return name.StartsWith("lib", StringComparison.Ordinal) && name.Length > 3 ? name[3..] : name;
    }
}
