using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Prybar.Native.Zword;

namespace Prybar.Native.Ghidra;

/// <summary>
/// Cuts the path that clang puts into the name of a lambda or of a type without a name, such as
/// <c>apply&lt;(lambda at /home/someone/orders.cpp:7:42)&gt;</c>, to the name of the file. The folder can hold the name of
/// a person. Only a path with a line and a column is cut, which clang always writes. The text can come from a hostile
/// file, so every part of it is read once.
/// </summary>
internal sealed partial class NamePaths
{
    /// <summary>Stands for a path in code when no name tells where its file name starts.</summary>
    private const string Unknown = "path";

    /// <summary>What ends a path. The decompiler also writes an underscore for a space.</summary>
    private static readonly SearchValues<char> NotInPath = SearchValues.Create("<>|?*\"");
    private static readonly SearchValues<char> NotInCodePath = SearchValues.Create("<>|?*\" \t\r\n");

    /// <summary>The length of the file name for each path, as the decompiler prints it.</summary>
    private readonly Dictionary<string, int> _fileLengths = new(StringComparer.Ordinal);

    /// <param name="names">Every name in the export, uncut. They tell which part of a path in the code is the file name.</param>
    public NamePaths(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            Cut(name, NotInPath, path =>
            {
                var file = FileName(path);
                var printed = Printed(path);
                // Two paths can be printed alike. Then the shorter file name is right for one and hides more of the other.
                _fileLengths[printed] = Math.Min(file.Length, _fileLengths.GetValueOrDefault(printed, int.MaxValue));
                return file;
            });
        }
    }

    /// <summary>For a name, a signature or a comment, where the path stands as clang wrote it.</summary>
    public static string CutName(string name) => Cut(name, NotInPath, FileName);

    /// <summary>
    /// For pseudocode. The decompiler writes an underscore for a separator, so the paths of the known names are looked up.
    /// Texts of the program stay as they are.
    /// </summary>
    public string CutCode(string code) => !Mark().IsMatch(code) ? code
        : new PseudocodeLiterals(code).ChangeAllButLiterals((part, isComment) => isComment ? CutName(part) : Cut(part, NotInCodePath, FileNameInCode));

    private static string Cut(string text, SearchValues<char> notInPath, Func<string, string> shorten)
    {
        var result = new StringBuilder(text.Length);
        var done = 0;
        for (var mark = Mark().Match(text); mark.Success;)
        {
            var start = mark.Index + mark.Length;
            mark = mark.NextMatch();
            var rest = text.AsSpan(start, (mark.Success ? mark.Index : text.Length) - start);
            if (rest.IndexOfAny(notInPath) is var end and >= 0)
                rest = rest[..end];
            if (LineAndColumn(rest) is not (> 0 and var length))
                continue;
            result.Append(text, done, start - done).Append(shorten(text.Substring(start, length)));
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

    private string FileNameInCode(string path) =>
        _fileLengths.TryGetValue(Printed(path), out var length) ? path[^length..]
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
