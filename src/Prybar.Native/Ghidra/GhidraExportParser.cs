using System.Text.Json;
using Prybar.Core.Models;
using Prybar.Native.Zword;

namespace Prybar.Native.Ghidra;

public sealed record GhidraExport
{
    public string ScriptVersion { get; init; } = string.Empty;
    public string ProgramName { get; init; } = string.Empty;
    public string ExecutableFormat { get; init; } = string.Empty;
    public string LanguageId { get; init; } = string.Empty;
    public string ImageBase { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public IReadOnlyList<NativeFunction> Functions { get; init; } = [];
    public IReadOnlyList<(string Address, string Value)> Strings { get; init; } = [];
    public IReadOnlyList<NativeSymbol> Externals { get; init; } = [];
    public int FunctionCount { get; init; }
    public bool Truncated { get; init; }

    /// <summary>Whether Ghidra loaded the program's debug file (PDB).</summary>
    public bool DebugFileLoaded { get; init; }

    /// <summary>Entry addresses of all functions, including those past the limit.</summary>
    public IReadOnlySet<ulong> Starts { get; init; } = new HashSet<ulong>();
}

/// <summary>Reads the JSON written by <c>PrybarGhidraExport.java</c> into Prybar models.</summary>
public static class GhidraExportParser
{
    public static GhidraExport Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Parse(doc.RootElement);
    }

    public static GhidraExport Parse(JsonElement root)
    {
        var program = root.TryGetProperty("program", out var p) ? p : default;

        var functions = new List<NativeFunction>();
        if (root.TryGetProperty("functions", out var fns) && fns.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in fns.EnumerateArray())
            {
                var name = Str(f, "name");
                var fullName = Str(f, "fullName") is { Length: > 0 } full ? full : name;
                var sourcePath = FunctionOrigin.SourceOf(StrList(f, "sourcePaths")) ?? string.Empty;
                functions.Add(new NativeFunction
                {
                    Name = name,
                    FullName = fullName == name ? null : fullName,
                    Signature = NullIfEmpty(Str(f, "signature")),
                    IsGeneratedName = Str(f, "nameSource") == "DEFAULT",
                    Origin = FunctionOrigin.Of(sourcePath, Bool(f, "functionId"), fullName),
                    // The folder can hold the name of a person, so it goes no further than this.
                    SourceFile = NullIfEmpty(sourcePath[(sourcePath.LastIndexOfAny(['/', '\\']) + 1)..]),
                    EntryAddress = Str(f, "entry"),
                    Size = f.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var size) ? size : 0,
                    IsThunk = Bool(f, "isThunk"),
                    IsExternal = Bool(f, "isExternal"),
                    Callers = StrList(f, "callers"),
                    Callees = StrList(f, "callees"),
                    ReferencedStrings = StrList(f, "strings"),
                    Pseudocode = f.TryGetProperty("pseudocode", out var pc) && pc.ValueKind == JsonValueKind.String ? pc.GetString() : null,
                    Status = f.TryGetProperty("decompileError", out var failure) && failure.ValueKind == JsonValueKind.String ? "failed" : null,
                });
            }
        }

        functions = WithoutPathsInNames(functions);

        var strings = new List<(string, string)>();
        if (root.TryGetProperty("strings", out var strs) && strs.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in strs.EnumerateArray())
                strings.Add((Str(s, "address"), Str(s, "value")));
        }

        var externals = new List<NativeSymbol>();
        if (root.TryGetProperty("externals", out var ext) && ext.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in ext.EnumerateArray())
                externals.Add(new NativeSymbol { Name = Str(e, "name"), Type = Str(e, "type") is "function" ? "function" : "object" });
        }

        return new GhidraExport
        {
            ScriptVersion = Str(root, "scriptVersion"),
            ProgramName = Str(program, "name"),
            ExecutableFormat = Str(program, "executableFormat"),
            LanguageId = Str(program, "languageId"),
            ImageBase = Str(program, "imageBase"),
            Sha256 = Str(program, "sha256"),
            Functions = functions,
            Strings = strings,
            Externals = externals,
            FunctionCount = root.TryGetProperty("functionCount", out var fc) && fc.TryGetInt32(out var count) ? count : functions.Count,
            Truncated = Bool(root, "truncated"),
            DebugFileLoaded = Bool(program, "pdbLoaded"),
            Starts = root.TryGetProperty("starts", out _) ? Addresses(StrList(root, "starts")) : StartsOf(functions),
        };
    }

    private static List<NativeFunction> WithoutPathsInNames(List<NativeFunction> functions)
    {
        var paths = new NamePaths(functions.SelectMany(f => f.Callers.Concat(f.Callees).Append(f.Name).Append(f.FullName ?? string.Empty).Append(f.Signature ?? string.Empty)));
        return functions.ConvertAll(f => f with
        {
            Name = NamePaths.CutName(f.Name),
            FullName = f.FullName is null ? null : NamePaths.CutName(f.FullName),
            Signature = f.Signature is null ? null : NamePaths.CutSignature(f.Signature, f.Name),
            Callers = [.. f.Callers.Select(NamePaths.CutName)],
            Callees = [.. f.Callees.Select(NamePaths.CutName)],
            Pseudocode = f.Pseudocode is null ? null : paths.CutCode(f.Pseudocode),
        });
    }

    /// <summary>Entry addresses, without external functions, whose address is not one in this file.</summary>
    internal static HashSet<ulong> StartsOf(IEnumerable<NativeFunction> functions) =>
        Addresses(functions.Where(f => !f.IsExternal).Select(f => f.EntryAddress));

    private static HashSet<ulong> Addresses(IEnumerable<string> texts) => texts
        .Select(t => ZwordSweepParser.TryParseAddress(t, out var address) ? address : (ulong?)null)
        .OfType<ulong>().ToHashSet();

    private static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static List<string> StrList(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array)
            return [];
        return v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();
    }
}
