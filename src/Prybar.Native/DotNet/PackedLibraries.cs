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

    private static readonly string[] KnownNames =
    [
        "Autofac", "AutoMapper", "Avalonia", "AWSSDK.", "Azure.", "BouncyCastle.", "Castle.", "CommandLine.", "CommunityToolkit.", "ControlzEx", "Costura", "CsvHelper", "Dapper", "DevExpress.",
        "EntityFramework", "FluentValidation", "Google.", "Grpc.", "HarfBuzzSharp", "HtmlAgilityPack", "Humanizer", "ICSharpCode.", "log4net", "MahApps.", "MaterialDesign", "MediatR", "MessagePack", "Mono.",
        "MySql.", "NAudio", "Newtonsoft.", "NLog", "Npgsql", "Ookii.", "Polly", "Prism.", "protobuf-net", "ReactiveUI", "RestSharp", "Serilog", "SharpCompress", "SkiaSharp", "Splat", "SQLitePCLRaw.", "StackExchange.",
        "Telerik.", "TagLibSharp", "Microsoft.", "System.", "Xceed.", "YamlDotNet",
    ];

    private static readonly string[] MicrosoftNames = ["Microsoft.", "System."];

    private static bool StartsWith(string path, string[] names) => names.Any(n => Path.GetFileName(path).StartsWith(n, StringComparison.OrdinalIgnoreCase));

    /// <param name="main">The main assembly, or null when it is not known.</param>
    /// <param name="files">The assemblies.</param>
    /// <param name="types">The result of <see cref="LibraryTypes"/>.</param>
    /// <param name="ct">Cancels the work.</param>
    public static IReadOnlyList<string> Order(string? main, IEnumerable<string> files, Dictionary<string, string> types, CancellationToken ct)
    {
        var all = files.ToList();
        var distance = Distances(main, all, ct);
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
            // Everyone can look up what these do.
            return StartsWith(file, MicrosoftNames) ? 4 : type == "package" || StartsWith(file, KnownNames) ? 3 : 2;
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
    private static Dictionary<string, int> Distances(string? main, List<string> files, CancellationToken ct)
    {
        var distances = new Dictionary<string, int>(StringComparer.Ordinal);
        if (main is null)
            return distances;
        var byName = files.GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var next = new Queue<string>([main]);
        distances[main] = 0;
        while (next.TryDequeue(out var file))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var name in AssemblyFacts.ReferencesOf(file))
            {
                if (byName.TryGetValue(name, out var found) && distances.TryAdd(found, distances[file] + 1))
                    next.Enqueue(found);
            }
        }
        return distances;
    }

    /// <summary>The properties of a library that name its files.</summary>
    private static readonly string[] FileLists = ["runtime", "native"];

    /// <summary>"project", "package", "runtimepack" and so on by the name of the library, from the list (<c>.deps.json</c>) that .NET puts next to a program.</summary>
    public static Dictionary<string, string> LibraryTypes(string folder)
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
                    if (!types.TryGetValue(library.Name.Split('/')[0], out var type))
                        continue;
                    foreach (var path in FileLists.Where(p => library.Value.TryGetProperty(p, out _)).SelectMany(p => library.Value.GetProperty(p).EnumerateObject()))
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
