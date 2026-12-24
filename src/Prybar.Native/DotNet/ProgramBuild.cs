using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace Prybar.Native.DotNet;

/// <summary>
/// What a .NET program file states about its own build, from its headers and attributes. The file is only read. All texts
/// are those of the program and can hold anything.
/// </summary>
public sealed partial record ProgramBuild
{
    /// <summary>Stands in <see cref="PdbPath"/> for the name of the user who built the program.</summary>
    public const string User = "(user)";

    private const int MaxText = 1000;
    private const int MaxDebugEntries = 100;

    /// <summary>
    /// Where the file with the debug data was on the computer that built the program; null when it does not say. The name of
    /// a user in it is replaced by <see cref="User"/>.
    /// </summary>
    public string? PdbPath { get; init; }

    /// <summary>For which processor it was built, such as AnyCPU; null when that is not certain.</summary>
    public string? Processor { get; init; }

    /// <summary>False for a build for debugging, and null when the program does not say.</summary>
    public bool? IsOptimized { get; init; }
    public string? Product { get; init; }
    public string? Company { get; init; }
    public string? Copyright { get; init; }
    public string? Description { get; init; }

    /// <summary>What is there but could not be read, each with the reason.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    /// <summary>Reads a program file. For a file that is no .NET program, or cannot be read, everything is empty.</summary>
    public static ProgramBuild Read(byte[] image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var build = new ProgramBuild();
        try
        {
            using var pe = new PEReader(new MemoryStream(image, writable: false));
            if (!pe.HasMetadata || pe.PEHeaders.CorHeader is not { } header)
                return build;
            build = build with { Processor = ProcessorOf(pe.PEHeaders.CoffHeader.Machine, header.Flags) };
            var problems = new List<string>();
            build = build with { PdbPath = PdbPathOf(pe, problems), Problems = problems };
            var tables = new AssemblyFacts.Tables(pe);
            return tables.Reader.IsAssembly ? build.WithAttributes(tables, problems) : build;
        }
#pragma warning disable CA1031 // The reader throws many kinds of errors for damaged files, and what was read before still counts.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return build;
        }
    }

    /// <summary>A program for any processor has the header of a 32-bit one, and only its flags tell the difference.</summary>
    private static string? ProcessorOf(Machine machine, CorFlags flags) => machine switch
    {
        Machine.Amd64 => "x64",
        Machine.Arm64 => "ARM64",
        Machine.I386 => (flags.HasFlag(CorFlags.ILOnly), flags.HasFlag(CorFlags.Requires32Bit), flags.HasFlag(CorFlags.Prefers32Bit)) switch
        {
            (true, false, false) => "AnyCPU",
            (true, true, true) => "AnyCPU, 32-bit preferred",
            (_, _, false) => "x86",
            _ => null,
        },
        _ => null,
    };

    private static string? PdbPathOf(PEReader pe, List<string> problems)
    {
        const string What = "the path of the PDB file";
        try
        {
            if (pe.ReadDebugDirectory().Take(MaxDebugEntries).FirstOrDefault(e => e.Type == DebugDirectoryEntryType.CodeView) is not { Type: DebugDirectoryEntryType.CodeView } entry)
                return null;
            var path = entry.DataSize > MaxText * 4 ? null : pe.ReadCodeViewDebugDirectoryData(entry).Path;
            if (path is null || path.Length > MaxText)
                problems.Add($"{What}, because it is too long");
            else
                return string.IsNullOrWhiteSpace(path) ? null : UserFolders.WithoutNames(OneLine(path), User);
        }
#pragma warning disable CA1031 // As above.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            problems.Add($"{What}, because the debug directory of the program is damaged");
        }
        return null;
    }

    private ProgramBuild WithAttributes(AssemblyFacts.Tables tables, List<string> problems)
    {
        var build = this;
        foreach (var (space, name, attribute, signature) in tables.LibraryAttributes(tables.Reader.GetAssemblyDefinition()))
        {
            build = (space, name) switch
            {
                ("System.Diagnostics", "DebuggableAttribute") => build with { IsOptimized = build.IsOptimized ?? IsOptimizedBy(tables, attribute, signature) },
                ("System.Reflection", "AssemblyProductAttribute") => build with { Product = build.Product ?? TextOf(tables, attribute, "product", problems) },
                ("System.Reflection", "AssemblyCompanyAttribute") => build with { Company = build.Company ?? TextOf(tables, attribute, "company", problems) },
                ("System.Reflection", "AssemblyCopyrightAttribute") => build with { Copyright = build.Copyright ?? TextOf(tables, attribute, "copyright", problems) },
                ("System.Reflection", "AssemblyDescriptionAttribute") => build with { Description = build.Description ?? TextOf(tables, attribute, "description", problems) },
                _ => build,
            };
        }
        return build;
    }

    private static string? TextOf(AssemblyFacts.Tables tables, CustomAttribute attribute, string what, List<string> problems)
    {
        try
        {
            var value = tables.Reader.GetBlobReader(attribute.Value);
            var isShort = value.Length <= MaxText * 4;
            var text = isShort && value.ReadUInt16() == 1 ? value.ReadSerializedString() : null;
            if (!isShort || text?.Length > MaxText)
                problems.Add($"the {what}, because it is too long");
            else if (!string.IsNullOrWhiteSpace(text))
                return OneLine(text);
        }
        catch (BadImageFormatException)
        {
            problems.Add($"the {what}, because it is damaged");
        }
        return null;
    }

    /// <summary>The attribute has two forms: one number with flags, or two values of which the second one switches the optimizer off.</summary>
    private static bool? IsOptimizedBy(AssemblyFacts.Tables tables, CustomAttribute attribute, BlobHandle signature)
    {
        const int DisableOptimizations = 0x100;
        try
        {
            var form = tables.Reader.GetBlobReader(signature);
            form.ReadSignatureHeader();
            var parameters = form.ReadCompressedInteger();
            var value = tables.Reader.GetBlobReader(attribute.Value);
            if (value.ReadUInt16() != 1)
                return null;
            switch (parameters)
            {
                case 1:
                    return (value.ReadInt32() & DisableOptimizations) == 0;
                case 2:
                    value.ReadBoolean();
                    return !value.ReadBoolean();
                default:
                    return null;
            }
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }

    private static string OneLine(string text) => LineBreaks().Replace(text.Trim(), " ");

    [GeneratedRegex(@"\s*[\r\n\v\f\u0085\u2028\u2029]\s*", RegexOptions.CultureInvariant)]
    private static partial Regex LineBreaks();
}
