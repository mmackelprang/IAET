using System.Text;
using System.Text.RegularExpressions;
using Prybar.Native.Zword;

namespace Prybar.Native.Ghidra;

/// <summary>
/// Cuts the path that clang puts into the name of a lambda or of a type without a name, such as
/// <c>apply&lt;(lambda at /home/someone/orders.cpp:7:42)&gt;</c>, to the name of the file. The folder can hold the name of
/// a person. The same name is cut in the same way wherever it stands.
/// </summary>
internal sealed partial class NamePaths
{
    /// <summary>Stands for a path in code when no name tells where its file name starts.</summary>
    private const string Unknown = "path";

    private readonly List<(string Path, int FolderLength)> _paths;

    /// <param name="names">Every name in the export, uncut. They tell which part of a path in the code is the file name.</param>
    public NamePaths(IEnumerable<string> names) => _paths = names
        .SelectMany(PathsIn)
        .Distinct()
        .OrderByDescending(p => p.Path.Length)
        .ToList();

    /// <summary>For a name, a signature or a comment, where the path stands as clang wrote it.</summary>
    public static string CutName(string name) => Cut(name, p => (FolderLength(name, p), string.Empty));

    /// <summary>
    /// For pseudocode. The decompiler writes an underscore for a separator, so the paths of the known names are looked for.
    /// Texts of the program stay as they are.
    /// </summary>
    public string CutCode(string code) => !Mark().IsMatch(code) ? code
        : new PseudocodeLiterals(code).ChangeAllButLiterals((part, isComment) => isComment ? CutName(part) : Cut(part, p => InCode(part, p)));

    private static string Cut(string text, Func<int, (int Length, string Instead)> find)
    {
        var result = new StringBuilder(text.Length);
        var done = 0;
        for (var mark = Mark().Match(text); mark.Success; mark = Mark().Match(text, done))
        {
            var start = mark.Index + mark.Length;
            var (length, instead) = find(start);
            result.Append(text, done, start - done).Append(instead);
            done = start + length;
        }
        return done == 0 ? text : result.Append(text, done, text.Length - done).ToString();
    }

    private (int Length, string Instead) InCode(string code, int start)
    {
        foreach (var (path, folderLength) in _paths)
        {
            var end = start + path.Length;
            if (end <= code.Length && (end == code.Length || !char.IsLetterOrDigit(code[end])) && Shows(code.AsSpan(start, path.Length), path))
                return (folderLength, string.Empty);
        }
        // Only a path from the root is recognized without its name.
        return RootedInCode().Match(code, start) is { Success: true } rooted ? (rooted.Length, Unknown) : (0, string.Empty);
    }

    /// <summary>Whether the code shows this path. The decompiler keeps a character or writes an underscore for it.</summary>
    private static bool Shows(ReadOnlySpan<char> code, string path)
    {
        for (var i = 0; i < path.Length; i++)
        {
            if (code[i] != path[i] && (code[i] != '_' || char.IsLetterOrDigit(path[i])))
                return false;
        }
        return true;
    }

    private static IEnumerable<(string Path, int FolderLength)> PathsIn(string name)
    {
        for (var mark = Mark().Match(name); mark.Success; mark = mark.NextMatch())
        {
            var start = mark.Index + mark.Length;
            var folder = FolderLength(name, start);
            var file = File().Match(name, start + folder).Length;
            if (file > 0)
                yield return (name.Substring(start, folder + file), folder);
        }
    }

    private static int FolderLength(string text, int start) => Folder().Match(text, start).Length;

    /// <summary>Forms of clang 19 and, with "anonymous", of older versions. Ghidra writes an underscore for a space, and wraps comments at one.</summary>
    [GeneratedRegex(@"(?:lambda|(?:anonymous|unnamed)(?:_|\s+)(?:class|struct|union|enum|interface))(?:_|\s+)at(?:_|\s+)", RegexOptions.CultureInvariant)]
    private static partial Regex Mark();

    /// <summary>Up to the last separator before the line number. The limit keeps the search short in a hostile file.</summary>
    [GeneratedRegex(@"\G(?:[^<>|?*"":]|:(?!\d)){0,4096}[\\/]", RegexOptions.CultureInvariant)]
    private static partial Regex Folder();

    [GeneratedRegex(@"\G[^<>|?*"":\r\n]{0,1024}", RegexOptions.CultureInvariant)]
    private static partial Regex File();

    [GeneratedRegex(@"\G(?:[A-Za-z]:)?_\w*", RegexOptions.CultureInvariant)]
    private static partial Regex RootedInCode();
}
