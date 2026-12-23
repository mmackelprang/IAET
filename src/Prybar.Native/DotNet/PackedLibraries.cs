using System.Diagnostics;
using System.Text.Json;

namespace Prybar.Native.DotNet;

/// <summary>
/// Puts the libraries that are packed into one program in the order in which they say most about it: its own ones first,
/// well-known ones of others last.
/// </summary>
internal static class PackedLibraries
{
    private const int MaxDependencyFile = 16 * 1024 * 1024;

    /// <summary>Parts of the .NET runtime that are not .NET code themselves.</summary>
    private static readonly string[] RuntimeNames =
        ["coreclr", "clrjit", "clrgc", "clretwrc", "mscordaccore", "mscordbi", "mscorrc", "hostpolicy", "hostfxr", "msquic", "ucrtbase", "api-ms-win-", "vcruntime", "D3DCompiler_47_cor3", "PenImc_cor3", "PresentationNative_cor3", "wpfgfx_cor3", "Accessibility.", "DirectWriteForwarder.", "ReachFramework."];

    private static readonly string[] KnownNames =
    [
        "Autofac", "AutoMapper", "Avalonia", "AWSSDK.", "Azure.", "BouncyCastle.", "Castle.", "CommandLine.", "CommunityToolkit.", "ControlzEx", "Costura", "CsvHelper", "Dapper", "DevExpress.",
        "EntityFramework", "FluentValidation", "Google.", "Grpc.", "HarfBuzzSharp", "HtmlAgilityPack", "Humanizer", "ICSharpCode.", "log4net", "MahApps.", "MaterialDesign", "MediatR", "MessagePack", "Mono.",
        "MySql.", "NAudio", "Newtonsoft.", "NLog", "Npgsql", "Ookii.", "Polly", "Prism.", "protobuf-net", "ReactiveUI", "RestSharp", "Serilog", "SharpCompress", "SkiaSharp", "Splat", "SQLitePCLRaw.", "StackExchange.",
        "Telerik.", "TagLibSharp", "Xceed.", "YamlDotNet",
    ];

    /// <summary>True for a part of .NET and for a translation, which say little about the application.</summary>
    public static bool IsPartOfDotNet(string path) => DotNetAnalyzer.IsFrameworkName(path) || StartsWith(path, RuntimeNames);

    private static bool StartsWith(string path, string[] names) => names.Any(n => Path.GetFileName(path).StartsWith(n, StringComparison.OrdinalIgnoreCase));

    /// <param name="main">The main assembly, or null when it is not known.</param>
    /// <param name="files">The assemblies.</param>
    /// <param name="folder">Where the program was unpacked; its <c>.deps.json</c> says which libraries come from packages.</param>
    public static IReadOnlyList<string> Order(string? main, IEnumerable<string> files, string folder)
    {
        var all = files.ToList();
        var types = LibraryTypes(folder);
        var distance = Distances(main, all);
        var company = main is null ? null : CompanyOf(main);
        var family = main is null ? null : FamilyOf(main);
        return all.OrderBy(Rank).ThenBy(f => distance.GetValueOrDefault(f, int.MaxValue)).ThenBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

        int Rank(string file)
        {
            if (file == main)
                return 0;
            var type = types.GetValueOrDefault(Path.GetFileNameWithoutExtension(file));
            if (type is not null and not "package" || (company is not null && company.Equals(CompanyOf(file), StringComparison.OrdinalIgnoreCase)) || (family is { Length: > 2 } && family.Equals(FamilyOf(file), StringComparison.OrdinalIgnoreCase)))
                return 1;
            return type == "package" || StartsWith(file, KnownNames) ? 3 : 2;
        }
    }

    /// <summary>The first part of a name like <c>Vendor.Shop.Core</c>.</summary>
    private static string FamilyOf(string file) => Path.GetFileNameWithoutExtension(file).Split('.')[0];

    private static string? CompanyOf(string file)
    {
        try
        {
            return FileVersionInfo.GetVersionInfo(file).CompanyName?.Trim() is { Length: > 0 } company ? company : null;
        }
#pragma warning disable CA1031 // Only the order depends on it.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>Over how many references the main assembly leads to each file.</summary>
    private static Dictionary<string, int> Distances(string? main, List<string> files)
    {
        var distances = new Dictionary<string, int>(StringComparer.Ordinal);
        if (main is null)
            return distances;
        var byName = files.GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var next = new Queue<string>([main]);
        distances[main] = 0;
        while (next.TryDequeue(out var file))
        {
            foreach (var name in AssemblyFacts.ReferencesOf(file))
            {
                if (byName.TryGetValue(name, out var found) && distances.TryAdd(found, distances[file] + 1))
                    next.Enqueue(found);
            }
        }
        return distances;
    }

    /// <summary>"project", "package" and so on by the name of the library, from the list that .NET puts next to a program.</summary>
    private static Dictionary<string, string> LibraryTypes(string folder)
    {
        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.deps.json").Where(f => f.Length <= MaxDependencyFile))
        {
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllBytes(file.FullName));
                foreach (var library in json.RootElement.GetProperty("libraries").EnumerateObject())
                {
                    var type = library.Value.GetProperty("type").GetString()!;
                    types.TryAdd(library.Name.Split('/')[0], type);
                }
                // A package can hold files with other names than its own.
                foreach (var library in json.RootElement.GetProperty("targets").EnumerateObject().SelectMany(t => t.Value.EnumerateObject()))
                {
                    if (!types.TryGetValue(library.Name.Split('/')[0], out var type) || !library.Value.TryGetProperty("runtime", out var runtime))
                        continue;
                    foreach (var path in runtime.EnumerateObject())
                        types.TryAdd(path.Name[(path.Name.LastIndexOf('/') + 1)..] is var name && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name, type);
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IOException)
            {
                // Then the names, companies and references decide.
            }
        }
        return types;
    }
}
