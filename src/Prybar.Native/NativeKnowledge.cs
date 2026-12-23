using Prybar.Core.Models;

namespace Prybar.Native;

/// <summary>What a project knows about native code: the analyzed binaries, the application folder and open questions.</summary>
public sealed record NativeKnowledge
{
    public const string BinariesFile = "native-binaries.json";
    public const string InventoryFile = "app-inventory.json";
    public const string UnknownsFile = "unknowns.json";

    /// <summary>
    /// Where <c>--app</c> puts its copies, relative to the project. Not inside <c>native/binaries</c>, where the copies
    /// of <c>--binary</c> are and any name can occur.
    /// </summary>
    public const string AppBinariesFolder = "native/app-binaries/";

    /// <summary>In the order of the inventory, main programs first; binaries passed one by one come last.</summary>
    public IReadOnlyList<NativeBinaryInfo> Binaries { get; init; } = [];
    public AppInventory? Inventory { get; init; }

    /// <summary>Open unknowns about the files of the application; those of other analyzers are left out.</summary>
    public IReadOnlyList<ResidualUnknown> OpenUnknowns { get; init; } = [];

    /// <inheritdoc cref="StoredBinaries"/>
    public IReadOnlyList<string> NotReached { get; init; } = [];

    /// <summary>Says that an analysis is not finished and how many files are left; null when nothing is.</summary>
    public string? Unfinished
    {
        get
        {
            var app = Inventory is { IsUnfinished: true } ? Inventory : null;
            if (app is null && NotReached.Count == 0)
                return null;
            var withoutResults = (app?.NotAnalyzed.GetValueOrDefault(AppInventory.NotReachedReason) ?? 0)
                + NotReached.Count(path => !Binaries.Any(b => b.Path.Equals(path, StringComparison.OrdinalIgnoreCase)));
            var total = Math.Max(withoutResults, (app?.NotReached ?? 0) + NotReached.Count);
            var earlier = total - withoutResults;
            return "An analysis is not finished: it was stopped, or is still going on."
                + (total == 0 ? string.Empty : $" {total} {(total == 1 ? "file was" : "files were")} not reached yet")
                + (earlier == 0 ? string.Empty : $"; {(total == 1 ? "it" : $"{earlier} of them")} {(earlier == 1 ? "has" : "have")} results of an earlier run")
                + (total == 0 ? string.Empty : ".");
        }
    }

    /// <summary>Knowledge files that exist but could not be read.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    /// <summary>What raises questions about files that are not machine code.</summary>
    public static IReadOnlyList<string> AppSources { get; } = [DotNet.DotNetAnalyzer.MetadataProvider, DotNet.DotNetAnalyzer.IlspyProvider, Electron.ElectronAnalyzer.ArchiveProvider, InventorySource];

    private static readonly string[] NativeSources = ["elf-reader", "format-detector", "strings", "decompiler", "zword", "ghidra", .. AppSources];

    /// <summary>Questions about files that no analyzer read. Their context starts with <see cref="InventoryContext"/>.</summary>
    public const string InventorySource = "app-inventory";
    public const string InventoryContext = "app-file:";

    public static bool Exists(string knowledgeDirectory) =>
        File.Exists(Path.Combine(knowledgeDirectory, BinariesFile)) || File.Exists(Path.Combine(knowledgeDirectory, InventoryFile));

    /// <summary>The inventory entry a binary was analyzed for; null for binaries that were passed one by one.</summary>
    public AppFile? FileOf(NativeBinaryInfo binary)
    {
        ArgumentNullException.ThrowIfNull(binary);
        return Inventory?.Files.FirstOrDefault(f => binary.Path.Equals(f.AnalyzedAs, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// True for a file that does not belong to the inventoried application: one passed with <c>--binary</c> or found
    /// in an APK. Always false without an inventory.
    /// </summary>
    public bool IsOutsideApp(NativeBinaryInfo binary)
    {
        ArgumentNullException.ThrowIfNull(binary);
        return Inventory is not null && FileOf(binary) is null && !(Inventory.FilesNotListed > 0 && IsAppCopy(binary.Path));
    }

    /// <summary>The name to show, with a remark when the file is not part of the application.</summary>
    public string Label(NativeBinaryInfo binary) => DisplayName(binary) + (IsOutsideApp(binary) ? OutsideAppRemark : string.Empty);

    public const string OutsideAppRemark = " (not part of the application)";

    /// <summary>Whether a project-relative path is one of the copies that <c>--app</c> makes.</summary>
    public static bool IsAppCopy(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.StartsWith(AppBinariesFolder, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The name to show: the path inside the application folder, or the file name. A copy that had to be renamed also
    /// shows its real name, which is the one a program has to load. The folder it came from stays private.
    /// </summary>
    public string DisplayName(NativeBinaryInfo binary)
    {
        ArgumentNullException.ThrowIfNull(binary);
        var stored = Path.GetFileName(binary.Path);
        var real = binary.SourcePath is { } source ? source[(source.LastIndexOfAny(['/', '\\']) + 1)..] : stored;
        return FileOf(binary)?.Path ?? (real.Equals(stored, StringComparison.OrdinalIgnoreCase) ? stored : $"{real} (stored as {stored})");
    }

    /// <summary>Returns null when the project has no native knowledge.</summary>
    public static async Task<NativeKnowledge?> LoadAsync(string knowledgeDirectory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(knowledgeDirectory);
        if (!Exists(knowledgeDirectory))
            return null;

        var problems = new List<string>();
        var inventory = await KnowledgeReader.ReadObjectAsync<AppInventory>(Path.Combine(knowledgeDirectory, InventoryFile), problems, ct).ConfigureAwait(false);
        var (binaries, notReached) = await KnowledgeReader.ReadBinariesAsync(Path.Combine(knowledgeDirectory, BinariesFile), problems, ct).ConfigureAwait(false);
        var unknowns = await KnowledgeReader.ReadListAsync<ResidualUnknown>(Path.Combine(knowledgeDirectory, UnknownsFile), "unknowns", problems, ct).ConfigureAwait(false);

        var position = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in inventory?.Files ?? [])
        {
            if (file.AnalyzedAs is not null)
                position.TryAdd(file.AnalyzedAs, position.Count);
        }
        return new NativeKnowledge
        {
            Binaries = binaries.OrderBy(b => position.GetValueOrDefault(b.Path, int.MaxValue)).ToList(),
            Inventory = inventory,
            NotReached = notReached,
            OpenUnknowns = unknowns.Where(u => u.Status == UnknownStatus.Open && NativeSources.Contains(u.Source, StringComparer.Ordinal)).ToList(),
            Problems = problems,
        };
    }
}
