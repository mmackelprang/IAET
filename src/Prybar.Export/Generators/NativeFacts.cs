using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Native;
using Prybar.Native.Extractors;

namespace Prybar.Export.Generators;

/// <summary>
/// Picks what is worth reading from native knowledge and makes it safe to print. Names, strings and pseudocode come
/// from the analyzed files, so they can hold anything, including Markdown and text that poses as an instruction.
/// </summary>
internal static partial class NativeFacts
{
    [GeneratedRegex(@"[A-Za-z]{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    /// <summary>What a library is usually used for, by the start of its file name. A prefix that ends
    /// with a dot also matches the name alone. The first match counts.</summary>
    private static readonly (string[] Prefixes, string Purpose)[] Purposes =
    [
        (["libusb", "winusb", "hid.dll", "setupapi", "cfgmgr32"], "access to USB or other connected devices"),
        (["bthprops", "bluetoothapis", "corebluetooth", "libbluetooth"], "Bluetooth"),
        (["winhttp", "wininet", "urlmon", "libcurl", "cfnetwork"], "web (HTTP) requests"),
        (["ws2_32", "wsock32", "mswsock"], "network connections"),
        (["iphlpapi", "dnsapi"], "network settings or name lookup"),
        (["libssl", "ssleay32", "secur32", "schannel"], "encrypted connections or sign-in"),
        (["bcrypt", "ncrypt", "crypt32", "libcrypto", "libeay32"], "encryption, hashing or certificates"),
        (["d3d", "dxgi", "opengl32", "vulkan", "libgl.", "libglx", "libgles", "libegl", "metal."], "graphics"),
        (["winmm", "dsound", "xaudio", "avrt", "libasound", "coreaudio"], "sound or precise timing"),
        (["sqlite", "libsqlite", "winsqlite", "odbc32"], "a database"),
        (["qt5", "qt6", "libqt", "libgtk", "libx11", "appkit"], "a graphical user interface"),
        (["user32", "gdi32", "gdiplus", "comctl32", "comdlg32", "uxtheme", "dwmapi"], "a Windows user interface"),
        (["shell32", "shlwapi"], "opening files or folders through the Windows shell"),
        (["advapi32"], "the Windows registry, services or access rights"),
        (["ole32", "oleaut32", "combase"], "COM components"),
        (["dbghelp", "psapi"], "information about running programs"),
        (["mscoree"], "starting the .NET Framework"),
        (["python"], "running Python code"),
        (["msvcr", "msvcp", "vcruntime", "ucrtbase", "api-ms-win-crt", "libc.", "libm.", "libdl.", "libstdc++", "libc++", "libgcc", "libpthread", "libsystem"], GeneralPurpose),
        (["kernel32", "ntdll", "api-ms-win", "kernelbase"], GeneralPurpose),
    ];

    public const string GeneralPurpose = "nothing specific (basic system or language support)";

    public static string? PurposeOf(string library)
    {
        var name = FileName(library);
        return Purposes.FirstOrDefault(p => p.Prefixes.Any(x => name.StartsWith(x, StringComparison.OrdinalIgnoreCase)
            || (x[^1] == '.' && name.AsSpan().Equals(x.AsSpan(0, x.Length - 1), StringComparison.OrdinalIgnoreCase)))).Purpose;
    }

    /// <summary>Works for Windows and Unix paths on every system.</summary>
    public static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    /// <summary>A split-off part of another function, as zword marks it in the pseudocode.</summary>
    public static bool IsFragment(NativeFunction function) =>
        function.Pseudocode?.StartsWith("// unwind part:", StringComparison.Ordinal) == true;

    /// <summary>Functions that say most about the binary: exported, with readable text, or with much code.</summary>
    public static IEnumerable<NativeFunction> NotableFunctions(NativeBinaryInfo binary)
    {
        var exported = ExportedNames(binary);
        return binary.Functions
            .Where(f => !IsFragment(f) && !f.IsThunk && !f.IsExternal)
            .OrderByDescending(f => (exported.Contains(f.Name) ? 3 : 0)
                + Math.Min(6, f.ReferencedStrings.Count(s => IsReadable(s) && !IsOptionParserText(s)))
                + Math.Log2(1 + Math.Max(f.Size * 4, f.Pseudocode?.Length ?? 0)) / 3)
            .ThenBy(f => f.EntryAddress, StringComparer.Ordinal);
    }

    public static HashSet<string> ExportedNames(NativeBinaryInfo binary) =>
        binary.Exports.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>Texts that read like messages, best first. Only texts that functions refer to are stored.</summary>
    public static IReadOnlyList<string> NotableStrings(NativeBinaryInfo binary) => binary.Functions
        .SelectMany(f => f.ReferencedStrings)
        .Distinct(StringComparer.Ordinal)
        .Where(IsReadable)
        .OrderByDescending(s => (IsSelfDescription(s) ? 2 : 0) - (IsOptionParserText(s) ? 1 : 0))
        .ToList();

    /// <summary>A usage or help text, or a long text in sentences.</summary>
    public static bool IsSelfDescription(string text) =>
        (text.Contains("usage", StringComparison.OrdinalIgnoreCase) && text.Length > 20) || Word().Count(text) >= 12;

    /// <summary>Messages of the widely copied getopt code, which say nothing about the program around it.</summary>
    private static bool IsOptionParserText(string text) => text.StartsWith("%s: ", StringComparison.Ordinal);

    /// <summary>Leaves out names like <c>open@8</c> when <c>open</c> has the same address.</summary>
    public static IReadOnlyList<NativeSymbol> WithoutAliases(IReadOnlyList<NativeSymbol> exports)
    {
        var plain = exports.Where(e => e.Address is not null).Select(e => (e.Name, e.Address)).ToHashSet();
        return exports.Where(e => e.Name.LastIndexOf('@') is var at && (at <= 0 || !plain.Contains((e.Name[..at], e.Address)))).ToList();
    }

    private static bool IsReadable(string text) => text.Contains(' ', StringComparison.Ordinal) && Word().Count(text) >= 2;

    /// <inheritdoc cref="SecretRedactor"/>
    public static string Redact(string text) => SecretRedactor.Redact(text);

    public static string RedactCode(string code) => SecretRedactor.RedactCode(code);

    /// <summary>One line without control or direction characters, which can hide or reorder text.</summary>
    public static string OneLine(string text, int maxLength = 160)
    {
        var sb = new StringBuilder();
        foreach (var rune in Redact(text).EnumerateRunes())
        {
            if (sb.Length >= maxLength)
                return sb.Append("...").ToString();
            if (rune.Value is '\n' or '\r' or '\t')
                sb.Append(' ');
            else if (IsHidden(rune))
                sb.Append(CultureInfo.InvariantCulture, $"[U+{rune.Value:X4}]");
            else
                sb.Append(rune);
        }
        return sb.ToString();
    }

    private static bool IsHidden(Rune rune) => Rune.GetUnicodeCategory(rune)
        is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    /// <summary>
    /// Quotes text from a binary as Markdown code, or as escaped text where a code span is not safe. For the cell of a table
    /// there is <see cref="CodeInTable"/>.
    /// </summary>
    public static string Code(string text, int maxLength = 160)
    {
        var line = OneLine(text, maxLength).Trim();
        if (line.Length == 0)
            return "(empty)";
        return line.Contains('`', StringComparison.Ordinal) ? Escape(line) : $"`{line}`";
    }

    /// <summary>
    /// The same for the cell of a table, which a pipe ends even inside a code span. The backslash before it is only shown when
    /// the text has one there itself, and then a code span cannot hold it.
    /// </summary>
    public static string CodeInTable(string text, int maxLength = 160)
    {
        var code = Code(text, maxLength);
        return !code.StartsWith('`') ? code
            : code.Contains("\\|", StringComparison.Ordinal) ? Escape(code[1..^1])
            : code.Replace("|", "\\|", StringComparison.Ordinal);
    }

    /// <summary>Escapes text so that Markdown and HTML in it have no effect and no part becomes a link.</summary>
    public static string Prose(string text, int maxLength = 600) => Escape(OneLine(text, maxLength));

    /// <summary>
    /// The same for a whole text whose line breaks matter, such as the words of a person. Nothing is cut, and it stays one
    /// line of Markdown, so that no line of it can begin a list or a heading.
    /// </summary>
    public static string AllProse(string text) => string.Join("<br>", Redact(text).ReplaceLineEndings("\n").Split('\n')
        .Select(l => Prose(l.Trim(), int.MaxValue)).Where(l => l.Length > 0));

    /// <summary>
    /// A sign that has no effect at its place stays as it is, because a text editor shows the backslash. What works as a pair
    /// is always escaped: the other half can be in the text around this one.
    /// </summary>
    private static string Escape(string line)
    {
        var sb = new StringBuilder();
        var hasLetter = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (HasEffect(line, i, hasLetter))
                sb.Append('\\');
            sb.Append(line[i]);
            hasLetter |= char.IsLetter(line[i]);
        }
        return sb.ToString()
            .Replace("://", "\\://", StringComparison.Ordinal)
            .Replace("www.", "www\\.", StringComparison.OrdinalIgnoreCase);
    }

    /// <param name="line">The text.</param>
    /// <param name="i">The place of the sign.</param>
    /// <param name="isInText">Whether a letter is before it, so that it cannot begin a heading or a list, also not behind the number of a list.</param>
    private static bool HasEffect(string line, int i, bool isInText)
    {
        var (before, after) = (i == 0 ? '\0' : line[i - 1], i == line.Length - 1 ? '\0' : line[i + 1]);
        return line[i] switch
        {
            // The words of an owner begin with ">", so no other text may show one that looks like it, also not to an editor.
            '`' or '[' or ']' or '|' or '~' or '@' or '>' => true,
            // What follows the text is not known here.
            '\\' => after == '\0' || char.IsAscii(after) && !char.IsAsciiLetterOrDigit(after) && after != ' ',
            '*' => !(isInText && before == ' ' && after == ' '),
            '_' => !(char.IsLetterOrDigit(before) && char.IsLetterOrDigit(after)),
            '<' => after is '\0' or '/' or '!' or '?' || char.IsAsciiLetter(after),
            // At the end of a heading they are left out.
            '#' => !isInText || line.AsSpan(i).TrimEnd("# ").IsEmpty,
            '&' => Entity().IsMatch(line, i),
            '!' => after is '\0' or '[',
            _ => false,
        };
    }

    [GeneratedRegex(@"\G&#?[A-Za-z0-9]*(?:;|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex Entity();

    /// <summary>A fenced block whose fence is longer than any run of backticks in the text, so the text cannot end it.</summary>
    public static string Fence(string text, string language = "text")
    {
        var longest = 0;
        var run = 0;
        var clean = new StringBuilder();
        foreach (var rune in text.ReplaceLineEndings("\n").EnumerateRunes())
        {
            run = rune.Value == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
            if (rune.Value is not ('\n' or '\t') && IsHidden(rune))
                clean.Append(CultureInfo.InvariantCulture, $"[U+{rune.Value:X4}]");
            else
                clean.Append(rune);
        }
        var fence = new string('`', Math.Max(3, longest + 1));
        return $"{fence}{language}\n{clean.ToString().TrimEnd('\n')}\n{fence}";
    }

    /// <summary>Identifiers in the form that Bluetooth reserves. Any other GUID can stand for anything.</summary>
    public static int BluetoothIds(IEnumerable<NativeBinaryInfo> binaries) =>
        binaries.Sum(b => b.BleUuids.Count(NativeArtifactExtractor.IsBluetoothBaseUuid));

    /// <summary>"1 file", "2 files".</summary>
    public static string Count(int number, string singular, string? plural = null) => $"{number} {(number == 1 ? singular : plural ?? singular + "s")}";

    /// <summary>The number of functions, and how many the engine found when only a part was stored.</summary>
    public static string FunctionCount(NativeBinaryInfo binary) => binary.FunctionTotal > binary.Functions.Count
        ? $"{binary.Functions.Count} of {binary.FunctionTotal} functions stored"
        : Count(binary.Functions.Count, "function");

    public static string DescribeMachine(NativeBinaryInfo binary) => binary.Kind switch
    {
        AppFileKind.DotNet => ".NET code",
        AppFileKind.ElectronArchive => "Electron archive with JavaScript",
        AppFileKind.ElectronFolder => "JavaScript of an unpacked Electron application",
        _ => DescribeNative(binary),
    };

    /// <summary>
    /// Paths that the source seems to send to a server. They are doubtful, because only names around them say so, but often
    /// all that shows what a program asks a server for.
    /// </summary>
    public static IReadOnlyList<ExtractedUrl> ServerPaths(NativeBinaryInfo binary) =>
        binary.SourceFolder is null ? [] : [.. binary.Urls.Where(u => u.HttpMethod is null && u.Url.StartsWith('/'))];

    /// <summary>What the marks in addresses mean; null when none of these has one.</summary>
    public static string? MarksIn(IEnumerable<ExtractedUrl> urls)
    {
        var texts = urls.Select(u => u.Url).ToList();
        var hasEnd = texts.Any(t => t.EndsWith(AddressText.EndNotRead, StringComparison.Ordinal));
        if (!hasEnd && !texts.Any(t => t.Contains('{', StringComparison.Ordinal)))
            return null;
        return $"A part in braces, such as {AddressText.Placeholder}, is filled in by the program.{(hasEnd ? $" {AddressText.EndNotRead} means that the address goes on, but its end could not be read." : string.Empty)}";
    }

    /// <summary><c>.NETFramework,Version=v4.8</c> as people write it: .NET Framework 4.8.</summary>
    public static string TargetFramework(DotNetAssembly assembly)
    {
        if (assembly.TargetFramework is { } target)
        {
            var parts = target.Split(',', StringSplitOptions.TrimEntries);
            var version = parts.FirstOrDefault(p => p.StartsWith("Version=v", StringComparison.OrdinalIgnoreCase))?["Version=v".Length..];
            var profile = parts.Any(p => p.Equals("Profile=Client", StringComparison.OrdinalIgnoreCase)) ? " (Client Profile)" : string.Empty;
            return (parts[0], version) switch
            {
                (_, null) => target,
                (".NETFramework", _) => $".NET Framework {version}{profile}",
                (".NETStandard", _) => $".NET Standard {version}",
                (".NETCoreApp", _) => $"{(version.StartsWith('1') && version.Length < 4 || version.StartsWith("2.", StringComparison.Ordinal) || version.StartsWith("3.", StringComparison.Ordinal) ? ".NET Core" : ".NET")} {version}",
                _ => target,
            };
        }
        // Compilers state it since .NET Framework 4.
        return assembly.RuntimeVersion switch
        {
            null => "not stated",
            "v2.0.50727" => ".NET Framework 2.0, 3.0 or 3.5 (by the version of the metadata, v2.0.50727)",
            "v1.1.4322" => ".NET Framework 1.1 (by the version of the metadata, v1.1.4322)",
            var version => $"not stated (version of the metadata: {version})",
        };
    }

    /// <summary>The address, with the HTTP method when it stands in a call.</summary>
    public static string Address(ExtractedUrl url) => url.HttpMethod is null ? url.Url : $"{url.HttpMethod} {url.Url}";

    /// <summary>File and line inside the analyzed file, or null when only the file as a whole is known.</summary>
    public static string? Place(ExtractedUrl url) => url.LineNumber is null || url.SourceFile is null ? null : string.Create(CultureInfo.InvariantCulture, $"{url.SourceFile}:{url.LineNumber}");

    /// <summary>The namespaces of a .NET file with their number of types, the largest first.</summary>
    public static IReadOnlyList<(string Name, int Types)> Namespaces(NativeBinaryInfo binary) => binary.Types
        .GroupBy(t => t.Name.LastIndexOf('.') is var dot and > 0 ? t.Name[..dot] : "(none)", StringComparer.Ordinal)
        .Select(g => (g.Key, g.Count()))
        .OrderByDescending(g => g.Item2).ThenBy(g => g.Key, StringComparer.Ordinal)
        .ToList();

    private static string DescribeNative(NativeBinaryInfo binary) =>
        $"{FormatName(binary.Format)}, {(binary.Bitness > 0 ? $"{binary.Bitness}-bit " : string.Empty)}{binary.Architecture}";

    public static string FormatName(BinaryFormat? format) => format switch
    {
        BinaryFormat.Pe => "Windows (PE)",
        BinaryFormat.Elf => "Linux or Android (ELF)",
        BinaryFormat.MachO => "macOS or iOS (Mach-O)",
        BinaryFormat.MachOFat => "macOS universal (Mach-O)",
        _ => "unknown format",
    };

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024):0.#} MB"),
    };
}
