using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Export;
using Prybar.Export.Generators;
using Prybar.Native;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Prybar.Explorer.Api;

/// <summary>
/// Native findings in parts: an overview, one binary, one function. The knowledge file can hold the pseudocode of
/// many thousand functions, which is too much for one page. Credentials are hidden as in the native report.
/// </summary>
internal static class NativeApi
{
    /// <summary>The knowledge read last, so that opening a function does not parse the whole file again.</summary>
    private static Loaded? _last;

    private sealed record Loaded(string Key, NativeKnowledge? Knowledge);

    internal static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/projects/{name}/native", async (string name, IProjectStore store, RedactedCatalog catalog, CancellationToken ct) =>
        {
            var knowledge = await LoadAsync(name, store, ct).ConfigureAwait(false);
            if (knowledge is null)
                return NoKnowledge();
            knowledge = (await catalog.CreateForFilesAsync(ct).ConfigureAwait(false)).RedactOverview(knowledge);
            return Json(new
            {
                knowledge.Inventory,
                Unknowns = knowledge.OpenUnknowns,
                knowledge.Problems,
                knowledge.Unfinished,
                Binaries = knowledge.Binaries.Select(b => new { b.Path, Name = knowledge.Label(b), Problem = NativeBinaryAnalyzer.ProblemOf(b) }),
            });
        });

        app.MapGet("/api/projects/{name}/native/binary", async (string name, string path, IProjectStore store, RedactedCatalog catalog, CancellationToken ct) =>
        {
            var knowledge = await LoadAsync(name, store, ct).ConfigureAwait(false);
            var redactor = await catalog.CreateForFilesAsync(ct).ConfigureAwait(false);
            if (Find(knowledge, redactor, path) is not { } original)
                return NoKnowledge();
            // The label is looked up by the path, and both are redacted in the overview.
            var overview = redactor.RedactOverview(knowledge! with { Binaries = [original] });
            var binary = redactor.RedactDetails(original);

            var paths = NativeFacts.ServerPaths(binary).ToHashSet<ExtractedUrl>(ReferenceEqualityComparer.Instance);
            var exported = NativeFacts.ExportedNames(binary);
            var ordered = NativeFacts.NotableFunctions(original).Concat(original.Functions).Distinct(ReferenceEqualityComparer.Instance).Cast<NativeFunction>()
                .Select(f => f with { Name = redactor.RedactFieldPath(f.Name) });
            return Json(new
            {
                binary.Path,
                Name = overview.Label(binary),
                binary.Kind,
                Format = binary.Kind == AppFileKind.Native ? NativeFacts.FormatName(binary.Format) : NativeFacts.DescribeMachine(binary),
                binary.Types,
                binary.TypeTotal,
                binary.SourceFolder,
                binary.SourceFileCount,
                binary.UnreadLibraries,
                binary.Package,
                Assemblies = binary.Assemblies.Select(a => new { a.Name, a.Version, BuiltFor = NativeFacts.TargetFramework(a), a.References, a.ReferenceTotal }),
                binary.Architecture,
                binary.Bitness,
                binary.SizeBytes,
                binary.Sha256,
                binary.Abi,
                Engine = NativeBinaryAnalyzer.FunctionEngine(binary),
                binary.FunctionTotal,
                binary.Limitations,
                binary.Libraries,
                // As in the report: the likely ones, and paths that names in the source connect with a server.
                Urls = binary.Urls.Where(u => u.Confidence != ConfidenceLevel.Low && !paths.Contains(u)).Select(NativeFacts.Address),
                ServerPaths = paths.Select(u => new { u.Url, Place = NativeFacts.Place(u) }),
                UrlsLeftOut = binary.Urls.Count(u => u.Confidence == ConfidenceLevel.Low && !paths.Contains(u)),
                UrlMarks = NativeFacts.MarksIn(binary.Urls),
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

        app.MapGet("/api/projects/{name}/native/function", async (string name, string path, string address, IProjectStore store, RedactedCatalog catalog, CancellationToken ct) =>
        {
            var knowledge = await LoadAsync(name, store, ct).ConfigureAwait(false);
            var redactor = await catalog.CreateForFilesAsync(ct).ConfigureAwait(false);
            if (Find(knowledge, redactor, path) is not { } binary || binary.Functions.FirstOrDefault(f => f.EntryAddress == address) is not { } original)
                return NoKnowledge();
            var function = redactor.RedactDetails(original);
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

    private static NativeBinaryInfo? Find(NativeKnowledge? knowledge, TrafficRedactor redactor, string path) =>
        knowledge?.Binaries.FirstOrDefault(b => redactor.RedactBinaryPath(b.Path).Equals(path, StringComparison.Ordinal));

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
