using System.Text.Json;
using Iaet.Core.Models;

namespace Iaet.Native;

/// <summary>What a project knows about native code: the analyzed binaries, the application folder and open questions.</summary>
public sealed record NativeKnowledge
{
    public const string BinariesFile = "native-binaries.json";
    public const string InventoryFile = "app-inventory.json";
    public const string UnknownsFile = "unknowns.json";

    /// <summary>In the order of the inventory, main programs first; binaries passed one by one come last.</summary>
    public IReadOnlyList<NativeBinaryInfo> Binaries { get; init; } = [];
    public AppInventory? Inventory { get; init; }

    /// <summary>Open unknowns about native code; those of other analyzers are left out.</summary>
    public IReadOnlyList<ResidualUnknown> OpenUnknowns { get; init; } = [];

    /// <summary>Knowledge files that exist but could not be read.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    private static readonly string[] NativeSources = ["elf-reader", "format-detector", "strings", "decompiler", "zword", "ghidra"];

    public static bool Exists(string knowledgeDirectory) =>
        File.Exists(Path.Combine(knowledgeDirectory, BinariesFile)) || File.Exists(Path.Combine(knowledgeDirectory, InventoryFile));

    /// <summary>The inventory entry a binary was analyzed for; null for binaries that were passed one by one.</summary>
    public AppFile? FileOf(NativeBinaryInfo binary)
    {
        ArgumentNullException.ThrowIfNull(binary);
        return Inventory?.Files.FirstOrDefault(f => binary.Path.Equals(f.AnalyzedAs, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The name to show: the path inside the application folder, or the file name.</summary>
    public string DisplayName(NativeBinaryInfo binary)
    {
        ArgumentNullException.ThrowIfNull(binary);
        return FileOf(binary)?.Path ?? Path.GetFileName(binary.Path);
    }

    /// <summary>Returns null when the project has no native knowledge.</summary>
    public static async Task<NativeKnowledge?> LoadAsync(string knowledgeDirectory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(knowledgeDirectory);
        if (!Exists(knowledgeDirectory))
            return null;

        var problems = new List<string>();
        var inventory = await ReadAsync<AppInventory>(InventoryFile, null).ConfigureAwait(false);
        var binaries = await ReadAsync<List<NativeBinaryInfo>>(BinariesFile, "binaries").ConfigureAwait(false) ?? [];
        var unknowns = await ReadAsync<List<ResidualUnknown>>(UnknownsFile, "unknowns").ConfigureAwait(false) ?? [];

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
            OpenUnknowns = unknowns.Where(u => u.Status == UnknownStatus.Open && NativeSources.Contains(u.Source, StringComparer.Ordinal)).ToList(),
            Problems = problems,
        };

        async Task<T?> ReadAsync<T>(string file, string? property) where T : class
        {
            var path = Path.Combine(knowledgeDirectory, file);
            if (!File.Exists(path))
                return null;
            try
            {
                var stream = File.OpenRead(path);
                await using (stream.ConfigureAwait(false))
                {
                    if (property is null)
                        return await JsonSerializer.DeserializeAsync<T>(stream, NativeBinaryAnalyzer.JsonOptions, ct).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                    return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(property, out var value)
                        ? value.Deserialize<T>(NativeBinaryAnalyzer.JsonOptions)
                        : null;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                problems.Add($"knowledge/{file} could not be read, so what it holds is missing here: {ex.Message}");
                return null;
            }
        }
    }
}
