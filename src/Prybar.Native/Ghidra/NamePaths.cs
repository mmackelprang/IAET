using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Prybar.Native.Zword;

namespace Prybar.Native.Ghidra;

/// <summary>
/// Cuts the path that clang puts into the name of a lambda or of a type without a name, such as
/// <c>apply&lt;(lambda at /home/someone/orders.cpp:7:42)&gt;</c>, to the name of the file. The folder can hold the name of
/// a person. Clang always writes a line and a column, so only a path with both is cut, or one from the root with which a
/// name ends that was too long. The text can come from a hostile file, so every part of it is read once.
/// </summary>
internal sealed partial class NamePaths
{
    /// <summary>Stands for a path when nothing tells where its file name starts, or when its end is missing.</summary>
    private const string Unknown = "path";

    /// <summary>What ends a path. The decompiler also writes an underscore for a space.</summary>
    private static readonly SearchValues<char> NotInPath = SearchValues.Create("<>|?*\"");
    private static readonly SearchValues<char> NotInCodePath = SearchValues.Create("<>|?*\" \t\r\n");

    /// <summary>The length of the file name for each path, as the decompiler prints it.</summary>
    private readonly Dictionary<string, int> _fileLengths = new(StringComparer.Ordinal);

    /// <summary>The paths without an end, as the decompiler prints them.</summary>
    private readonly HashSet<string> _withoutEnd = new(StringComparer.Ordinal);

    /// <summary>How much of a text after a mark, without a line and a column, is a path. The second value tells whether the whole text ends there.</summary>
    private delegate int PathWithoutEnd(ReadOnlySpan<char> text, bool isLast);

    /// <param name="names">Every name in the export, uncut. They tell which part of a path in the code is the file name.</param>
    public NamePaths(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            Cut(name, isCode: false, path =>
            {
                var file = FileName(path);
                var printed = Printed(path);
                // Two paths can be printed alike. Then the shorter file name is right for one and hides more of the other.
                _fileLengths[printed] = Math.Min(file.Length, _fileLengths.GetValueOrDefault(printed, int.MaxValue));
                return file;
            }, (text, isLast) =>
            {
                var length = LengthInName(text, isLast);
                if (length > 0)
                    _withoutEnd.Add(Printed(text[..length].ToString()));
                return length;
            });
        }
    }

    /// <summary>For a name or a signature, where the path stands as clang wrote it.</summary>
    public static string CutName(string name) => Cut(name, isCode: false, FileName, LengthInName);

    /// <summary>For a signature. What follows the name in it would hide that the name ends in a path.</summary>
    public static string CutSignature(string signature, string name)
    {
        var cut = CutName(name);
        return CutName(cut == name ? signature : signature.Replace(name, cut, StringComparison.Ordinal));
    }

    /// <summary>
    /// For pseudocode. The decompiler writes an underscore for a separator in the name of a function, so the paths of the
    /// known names are looked up. It leaves the class before that name as it is. Texts of the program stay as they are.
    /// </summary>
    public string CutCode(string code) => !Mark().IsMatch(code) ? code
        : new PseudocodeLiterals(code).ChangeAllButLiterals((part, isComment) => isComment
            ? Cut(part, isCode: false, FileName, (_, _) => 0) // A comment can say anything, so only a line and a column show a path.
            : Cut(part, isCode: true, FileNameInCode, LengthInCode));

    private static string Cut(string text, bool isCode, Func<string, string> shorten, PathWithoutEnd withoutEnd)
    {
        var result = new StringBuilder(text.Length);
        var done = 0;
        for (var mark = Mark().Match(text); mark.Success;)
        {
            var start = mark.Index + mark.Length;
            mark = mark.NextMatch();
            if (isCode && text[start - 1] != '_')
                continue; // A name in code has no space: this is a variable, and a slash after it divides.
            var rest = text.AsSpan(start, (mark.Success ? mark.Index : text.Length) - start);
            if (rest.IndexOfAny(isCode ? NotInCodePath : NotInPath) is var end and >= 0)
                rest = rest[..end];
            var length = LineAndColumn(rest);
            var hasEnd = length > 0;
            if (!hasEnd)
                length = withoutEnd(rest, start + rest.Length == text.Length);
            if (length <= 0)
                continue;
            result.Append(text, done, start - done).Append(hasEnd ? shorten(text.Substring(start, length)) : Unknown);
            done = start + length;
        }
        return done == 0 ? text : result.Append(text, done, text.Length - done).ToString();
    }

    /// <summary>Where the first <c>:line:column</c> starts, or -1.</summary>
    private static int LineAndColumn(ReadOnlySpan<char> text)
    {
        var number = -1; // Where the colon and digits before this position start.
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == ':')
            {
                if (i + 1 == text.Length || !char.IsAsciiDigit(text[i + 1]))
                    number = -1;
                else if (number >= 0)
                    return number;
                else
                    number = i;
            }
            else if (!char.IsAsciiDigit(text[i]))
            {
                number = -1;
            }
        }
        return -1;
    }

    private static string FileName(string path) => path[(path.AsSpan().LastIndexOfAny('/', '\\') + 1)..];

    /// <summary>Whether it starts at a root, with the separators that clang wrote.</summary>
    private static bool IsRooted(ReadOnlySpan<char> path) =>
        path.Length > 0 && (path[0] is '/' or '\\' || (path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\'));

    private static int LengthInName(ReadOnlySpan<char> text, bool isLast) => isLast && IsRooted(text) ? text.Length : 0;

    private int LengthInCode(ReadOnlySpan<char> text, bool isLast)
    {
        // The name of a folder can hold these characters too, so they count after the last separator only.
        var file = text.LastIndexOfAny('/', '\\') + 1;
        var length = text[file..].IndexOfAny("(),;") is var end and >= 0 ? file + end : text.Length;
        return IsRooted(text) || (_withoutEnd.Count > 0 && _withoutEnd.Contains(Printed(text[..length].ToString()))) ? length : 0;
    }

    private string FileNameInCode(string path) =>
        IsRooted(path) ? FileName(path)
        : _fileLengths.TryGetValue(Printed(path), out var length) ? path[^length..]
        // Without a name, only a path from the root is recognized.
        : path[0] == '_' || (path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '_') ? Unknown
        : path;

    /// <summary>The decompiler keeps letters and digits. Whether it keeps another character depends on where it stands, so none counts here.</summary>
    private static string Printed(string path) => string.Create(path.Length, path, (printed, from) =>
    {
        for (var i = 0; i < printed.Length; i++)
            printed[i] = char.IsLetter(from[i]) || char.IsAsciiDigit(from[i]) ? from[i] : '_';
    });

    /// <summary>Forms of clang 19 and, with "anonymous", of older versions. Ghidra writes an underscore for a space, and wraps comments at one.</summary>
    [GeneratedRegex(@"(?:lambda|(?:anonymous|unnamed)(?:_|\s+)(?:class|struct|union|enum|interface))(?:_|\s+)at(?:_|\s+)", RegexOptions.CultureInvariant)]
    private static partial Regex Mark();
}
