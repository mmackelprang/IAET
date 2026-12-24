using System.Text.RegularExpressions;
using Prybar.Core.Models;
using Prybar.Native;
using Prybar.Native.DotNet;

namespace Prybar.Cli.Commands;

/// <summary>Finds the decompiled source file of a .NET type. ILSpy names files after the outermost type and folders after namespaces.</summary>
internal static partial class DotNetTypeSource
{
    private const int MaxTypes = 5;
    private const long MaxFile = 8 * 1024 * 1024;

    /// <summary>One line per type with this full or last name, up to a limit. Empty when the file has none.</summary>
    public static IReadOnlyList<string> Find(string projectDirectory, NativeBinaryInfo binary, string name, CancellationToken ct)
    {
        var wanted = Plain(name);
        var types = binary.Types.Where(t => Plain(t.Name) is var full && (full.Equals(wanted, StringComparison.OrdinalIgnoreCase) || full.EndsWith("." + wanted, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(t => t.Name).ToList();
        if (types.Count == 0)
            return [];
        var file = Path.GetFileName(binary.Path);
        var lines = new List<string>();
        var sources = SourcesOf(projectDirectory, binary);
        foreach (var type in types.Take(MaxTypes))
        {
            ct.ThrowIfCancellationRequested();
            var found = sources is null ? [] : FilesOf(Plain(type.Name), sources);
            var start = $"{file}: {type.Name} is a .NET {type.Kind}, not a function. ";
            lines.Add(start + (binary.SourceFolder is null ? "There is no C# source for it; run `prybar native analyze` with --app or --program and ilspycmd."
                : sources is null ? "Its C# source is not in the project any more; run the same `prybar native analyze` command again."
                : found.Count == 0 ? $"Its C# source is in {binary.SourceFolder}, but the file was not found by its name; use `prybar native search`."
                : $"Its C# source: {string.Join(", ", found.Select(f => Path.GetRelativePath(projectDirectory, f).Replace('\\', '/')))}"));
        }
        if (types.Count > MaxTypes)
            lines.Add($"{file}: {types.Count - MaxTypes} more types have this name. Give the full name.");
        return lines;
    }

    /// <summary>A name without the number of type parameters: <c>Cache`1</c>.</summary>
    private static string Plain(string name) => Arity().Replace(name.Replace('+', '.'), string.Empty);

    [GeneratedRegex(@"`[0-9]{1,3}", RegexOptions.CultureInvariant)]
    private static partial Regex Arity();

    /// <summary>The source files by name. Null when the folder is gone, or not one of the project: the path comes from a file that can be edited.</summary>
    private static ILookup<string, FileInfo>? SourcesOf(string projectDirectory, NativeBinaryInfo binary)
    {
        if (binary.SourceFolder is null)
            return null;
        var folder = Path.GetFullPath(Path.Combine(projectDirectory, binary.SourceFolder));
        return AppInventoryScanner.IsInside(Path.GetFullPath(Path.Combine(projectDirectory, DotNetAnalyzer.SourceFolder)), folder) && Directory.Exists(folder)
            ? new DirectoryInfo(folder).EnumerateFiles("*.cs", SearchOption.AllDirectories).ToLookup(f => Plain(Path.GetFileNameWithoutExtension(f.Name)), StringComparer.OrdinalIgnoreCase)
            : null;
    }

    /// <summary>The files named after a part of the full name that declare the namespace before it and the type itself.</summary>
    private static List<string> FilesOf(string type, ILookup<string, FileInfo> sources)
    {
        var parts = type.Split('.');
        for (var outer = parts.Length - 1; outer >= 0; outer--)
        {
            var space = string.Join('.', parts.Take(outer));
            var found = sources[parts[outer]].Where(f => f.Length <= MaxFile && File.ReadAllText(f.FullName) is var text
                && (space.Length == 0 || DeclaresNamespace(text, space)) && text.Contains(parts[^1], StringComparison.Ordinal)).ToList();
            if (found.Count > 0)
                return [.. found.Take(MaxTypes).Select(f => f.FullName)];
        }
        return [];
    }

    private static bool DeclaresNamespace(string source, string space)
    {
        var text = "namespace " + space;
        for (var at = source.IndexOf(text, StringComparison.Ordinal); at >= 0; at = source.IndexOf(text, at + 1, StringComparison.Ordinal))
        {
            // Not "Shop.Views" for "Shop".
            if (at + text.Length == source.Length || source[at + text.Length] is ';' or '{' || char.IsWhiteSpace(source[at + text.Length]))
                return true;
        }
        return false;
    }
}
