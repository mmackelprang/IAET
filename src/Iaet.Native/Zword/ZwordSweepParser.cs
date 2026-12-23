using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Iaet.Core.Models;
using Iaet.Core.Utilities;

namespace Iaet.Native.Zword;

/// <summary>Functions read from one <c>zword sweep-export</c> file, plus the counts that say how complete they are.</summary>
public sealed record ZwordSweep
{
    /// <summary>At most the requested number of functions, in address order, named <c>sub_&lt;address&gt;</c>.</summary>
    public IReadOnlyList<NativeFunction> Functions { get; init; } = [];

    /// <summary>Every valid row in the file, including those past the limit.</summary>
    public int TotalFunctions { get; init; }

    /// <summary>Start address of every valid row, including those past the limit.</summary>
    public IReadOnlySet<ulong> Starts { get; init; } = new HashSet<ulong>();
    public int Complete { get; init; }
    public int Partial { get; init; }

    /// <summary>Rows with any other status (failed, unsupported, pending).</summary>
    public int NotDecompiled { get; init; }

    /// <summary>Rows that are a split-off part of another function (PE chained unwind data), not functions of their own.</summary>
    public int Fragments { get; init; }
    public int MalformedRows { get; init; }
}

/// <summary>
/// Reads the tab-separated file written by <c>zword sweep-export</c>: address, status, base64 pseudocode, metadata.
/// The text comes from the analyzed binary and is treated as data only.
/// </summary>
public static partial class ZwordSweepParser
{
    public const int MaxPseudocodeChars = 20_000;
    private const string FragmentHeader = "// unwind part:";

    /// <param name="path">The exported file.</param>
    /// <param name="maxFunctions">How many functions to return.</param>
    /// <param name="includePseudocode">Whether the functions hold their pseudocode.</param>
    /// <param name="image">The analyzed file, to complete the texts that zword cut.</param>
    public static ZwordSweep ParseFile(string path, int maxFunctions, bool includePseudocode, byte[]? image = null) =>
        Parse(File.ReadLines(path), maxFunctions, includePseudocode, image);

    public static ZwordSweep Parse(IEnumerable<string> lines, int maxFunctions, bool includePseudocode, byte[]? image = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var cutTexts = image is null ? null : new CutTexts(image);
        var functions = new List<NativeFunction>();
        var starts = new HashSet<ulong>();
        int total = 0, complete = 0, partial = 0, other = 0, fragments = 0, malformed = 0;

        foreach (var line in lines)
        {
            if (line.Length == 0)
                continue;
            var fields = line.Split('\t');
            if (fields.Length != 4 || !TryParseAddress(fields[0], out var address) || !TryDecode(fields[2], out var pseudocode))
            {
                malformed++;
                continue;
            }

            total++;
            starts.Add(address);
            var status = fields[1];
            if (status == "complete")
                complete++;
            else if (status == "partial")
                partial++;
            else
                other++;
            if (pseudocode.StartsWith(FragmentHeader, StringComparison.Ordinal))
                fragments++;

            if (functions.Count < maxFunctions)
            {
                functions.Add(new NativeFunction
                {
                    Name = DefaultName(address),
                    EntryAddress = FormatAddress(address),
                    Status = status,
                    ReferencedStrings = ExtractStrings(pseudocode, cutTexts),
                    Pseudocode = includePseudocode && pseudocode.Length > 0 ? Cap(pseudocode) : null,
                });
            }
        }

        return new ZwordSweep
        {
            Functions = functions,
            TotalFunctions = total,
            Starts = starts,
            Complete = complete,
            Partial = partial,
            NotDecompiled = other,
            Fragments = fragments,
            MalformedRows = malformed,
        };
    }

    public static string FormatAddress(ulong address) => string.Create(CultureInfo.InvariantCulture, $"0x{address:x}");

    /// <summary>The name zword itself prints for a function without a symbol.</summary>
    public static string DefaultName(ulong address) => string.Create(CultureInfo.InvariantCulture, $"sub_{address:x}");

    public static bool TryParseAddress(string? text, out ulong address)
    {
        address = 0;
        return text is not null
            && text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && ulong.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out address);
    }

    /// <summary>
    /// Texts that zword resolved in the pseudocode, which it prints as <c>"text" /* 0xaddress */</c>. They are returned
    /// as they are in the file: escapes are decoded here and nowhere else, and a text printed as several literals is one.
    /// </summary>
    public static IReadOnlyList<string> ExtractStrings(string pseudocode) => ExtractStrings(pseudocode, null);

    private static List<string> ExtractStrings(string pseudocode, CutTexts? cutTexts) =>
        ResolvedString().Matches(pseudocode)
            .Select(m => ReadText(m, cutTexts))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static string ReadText(Match match, CutTexts? cutTexts)
    {
        var text = string.Concat(match.Groups["text"].Captures.Select(c => CStringEscapes.Decode(c.Value)));
        if (!match.Groups["length"].Success)
            return text;
        return int.TryParse(match.Groups["length"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            && TryParseAddress(match.Groups["address"].Value, out var address)
            && cutTexts?.Complete(address, text, match.Value.StartsWith('L'), length) is { } whole
            ? whole : text + "... (cut by zword)";
    }

    /// <summary>
    /// Names called in the pseudocode. Only indented lines are read, because signatures and declarations start in the
    /// first column. Names with two leading underscores can be zword's own notation for an instruction.
    /// </summary>
    public static IReadOnlyList<string> ExtractCalls(string pseudocode)
    {
        ArgumentNullException.ThrowIfNull(pseudocode);
        var code = CommentOrLiteral().Replace(pseudocode, " ");
        return code.Split('\n')
            .Where(line => line.StartsWith(' ') || line.StartsWith('\t'))
            .SelectMany(line => CalledName().Matches(line))
            .Select(m => m.Groups["name"].Value)
            .Where(n => !Keywords.Contains(n))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>True when the pseudocode calls or jumps through a pointer, so that the target has no name.</summary>
    public static bool HasIndirectCalls(string pseudocode)
    {
        ArgumentNullException.ThrowIfNull(pseudocode);
        return pseudocode.Contains("(*)(", StringComparison.Ordinal) || pseudocode.Contains("__jump_indirect(", StringComparison.Ordinal);
    }

    private static readonly HashSet<string> Keywords = new(["if", "while", "for", "switch", "return", "sizeof"], StringComparer.Ordinal);

    private static string Cap(string pseudocode) => pseudocode.Length <= MaxPseudocodeChars
        ? pseudocode
        : pseudocode[..MaxPseudocodeChars] + "\n/* ... truncated by IAET (maxPseudocodeChars) ... */";

    private static bool TryDecode(string base64, out string text)
    {
        var buffer = new byte[(base64.Length / 4 * 3) + 3];
        var ok = Convert.TryFromBase64String(base64, buffer, out var written);
        text = ok ? Encoding.UTF8.GetString(buffer, 0, written) : string.Empty;
        return ok;
    }

    [GeneratedRegex("""
        "(?:[^"\\\n]|\\.)*"|'(?:[^'\\\n]|\\.)*'|//[^\n]*|/\*[\s\S]*?\*/
        """, RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant)]
    private static partial Regex CommentOrLiteral();

    [GeneratedRegex(@"(?<![\w$?@:.>~])(?<name>[A-Za-z_$?][\w$?@]*(::~?[\w$?@]+)*)\(", RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant)]
    private static partial Regex CalledName();

    [GeneratedRegex("""
        L?"(?<text>(?>(?:[^"\\\n]|\\.)*))"(?>(?:\ {0,3}(?:L|u8|u|U)?"(?<text>(?>(?:[^"\\\n]|\\.)*))"){0,64})\ /\*\ (?<address>0x[0-9a-f]+)(?:,\ truncated,\ (?<length>[0-9]+)\ bytes)?
        """, RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex ResolvedString();
}
