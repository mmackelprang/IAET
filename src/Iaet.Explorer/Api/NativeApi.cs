using Iaet.Core.Abstractions;
using Iaet.Core.Models;
using Iaet.Export.Generators;
using Iaet.Native;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Iaet.Explorer.Api;

/// <summary>
/// Native findings in parts: an overview, one binary, one function. The knowledge file can hold the pseudocode of
/// many thousand functions, which is too much for one page.
/// </summary>
internal static class NativeApi
{
    /// <summary>The knowledge read last, so that opening a function does not parse the whole file again.</summary>
    private static Loaded? _last;

    private sealed record Loaded(string Key, NativeKnowledge? Knowledge);

    internal static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/projects/{name}/native", async (string name, IProjectStore store, CancellationToken ct) =>
        {
            var knowledge = await LoadAsync(name, store, ct).ConfigureAwait(false);
            if (knowledge is null)
                return NoKnowledge();
            return Json(new
            {
                knowledge.Inventory,
                Unknowns = knowledge.OpenUnknowns,
                knowledge.Problems,
                knowledge.Unfinished,
                Binaries = knowledge.Binaries.Select(b => new { b.Path, Name = knowledge.Label(b), Problem = NativeBinaryAnalyzer.ProblemOf(b) }),
            });
        });

        app.MapGet("/api/projects/{name}/native/binary", async (string name, string path, IProjectStore store, CancellationToken ct) =>
        {
            var knowledge = await LoadAsync(name, store, ct).ConfigureAwait(false);
            if (Find(knowledge, path) is not { } binary)
                return NoKnowledge();

            var exported = NativeFacts.ExportedNames(binary);
            var ordered = NativeFacts.NotableFunctions(binary).Concat(binary.Functions).Distinct(ReferenceEqualityComparer.Instance).Cast<NativeFunction>();
            return Json(new
            {
                binary.Path,
                Name = knowledge!.Label(binary),
                Format = NativeFacts.FormatName(binary.Format),
                binary.Architecture,
                binary.Bitness,
                binary.SizeBytes,
                binary.Sha256,
                binary.Abi,
                Engine = NativeBinaryAnalyzer.FunctionEngine(binary),
                binary.FunctionTotal,
                binary.Limitations,
                binary.Libraries,
                Urls = binary.Urls.Where(u => u.Confidence != ConfidenceLevel.Low).Select(u => u.Url),
                Exports = binary.Exports.Select(e => new { e.Name, e.ForwardsTo }),
                Imports = GroupImports(binary),
                Functions = ordered.Select(f => new
                {
                    f.Name,
                    Address = f.EntryAddress,
                    f.Status,
                    Exported = exported.Contains(f.Name),
                    Part = NativeFacts.IsFragment(f),
                }),
            });
        });

        app.MapGet("/api/projects/{name}/native/function", async (string name, string path, string address, IProjectStore store, CancellationToken ct) =>
        {
            var knowledge = await LoadAsync(name, store, ct).ConfigureAwait(false);
            if (Find(knowledge, path) is not { } binary || binary.Functions.FirstOrDefault(f => f.EntryAddress == address) is not { } function)
                return NoKnowledge();
            // Zword's stored functions never hold callers or callees, so an empty list there means "not asked".
            var callsKnown = NativeBinaryAnalyzer.FunctionEngine(binary) != "zword";
            return Json(new
            {
                function.Name,
                function.Status,
                function.Pseudocode,
                Strings = function.ReferencedStrings,
                Callers = callsKnown ? function.Callers : null,
                Callees = callsKnown ? function.Callees : null,
            });
        });
    }

    private static IEnumerable<object> GroupImports(NativeBinaryInfo binary)
    {
        var byLibrary = binary.Imports.ToLookup(i => i.Library, i => i.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var library in binary.NeededLibraries.Concat(byLibrary.Select(g => g.Key).OfType<string>()).Distinct(StringComparer.OrdinalIgnoreCase))
            yield return new { Library = library, Purpose = NativeFacts.PurposeOf(library), Names = byLibrary[library] };
        // ELF files do not record which library a symbol comes from.
        if (byLibrary.Contains(null))
            yield return new { Library = (string?)null, Purpose = (string?)null, Names = byLibrary[null] };
    }

    private static NativeBinaryInfo? Find(NativeKnowledge? knowledge, string path) =>
        knowledge?.Binaries.FirstOrDefault(b => b.Path.Equals(path, StringComparison.Ordinal));

    private static IResult Json(object value) => Results.Json(value, NativeBinaryAnalyzer.JsonOptions);

    private static IResult NoKnowledge() => Results.NotFound(new { message = "No native knowledge found for this request." });

    private static async Task<NativeKnowledge?> LoadAsync(string name, IProjectStore store, CancellationToken ct)
    {
        if (!ProjectsApi.IsValidFileName(name))
            return null;
        var directory = Path.Combine(store.GetProjectDirectory(name), "knowledge");
        var key = string.Join('|', new[] { NativeKnowledge.BinariesFile, NativeKnowledge.InventoryFile, NativeKnowledge.UnknownsFile }
            .Select(f => new FileInfo(Path.Combine(directory, f)))
            .Select(f => f.Exists ? $"{f.FullName}:{f.Length}:{f.LastWriteTimeUtc.Ticks}" : f.FullName));
        if (_last is { } last && last.Key == key)
            return last.Knowledge;
        var knowledge = await NativeKnowledge.LoadAsync(directory, ct).ConfigureAwait(false);
        // A file that could not be read may only have been in use, so that result is not kept.
        if (knowledge?.Problems.Count == 0)
            _last = new Loaded(key, knowledge);
        return knowledge;
    }
}
