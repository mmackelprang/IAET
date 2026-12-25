using System.Text.Json.Serialization;

namespace Prybar.Core.Models;

public enum BinaryFormat
{
    Unknown,
    Elf,
    Pe,
    MachO,
    MachOFat,
}

/// <summary>A symbol imported from or exported by a native binary.</summary>
public sealed record NativeSymbol
{
    public required string Name { get; init; }

    /// <summary>"function", "object", or "unknown".</summary>
    public string Type { get; init; } = "unknown";

    /// <summary>Address (ELF st_value) when defined; null for imports.</summary>
    public ulong? Address { get; init; }

    /// <summary>Library an import comes from, when the format records it per symbol (PE, Mach-O).</summary>
    public string? Library { get; init; }

    /// <summary>Target of a PE export that forwards to another library (<c>NTDLL.RtlAllocateHeap</c>).</summary>
    public string? ForwardsTo { get; init; }

    /// <summary>The .NET method that declares the import (<c>Vendor.Codec.Open</c>).</summary>
    public string? DeclaredBy { get; init; }
}

/// <summary>A type that a .NET file defines.</summary>
/// <param name="Name">Full name, nested types with their outer types.</param>
/// <param name="Kind">"class", "interface", "struct", "enum" or "delegate".</param>
public sealed record CodeType(string Name, string Kind);

/// <summary>What the metadata of a .NET assembly states about it.</summary>
public sealed record DotNetAssembly
{
    public required string Name { get; init; }
    public string? Version { get; init; }

    /// <summary>As the compiler wrote it: <c>.NETFramework,Version=v4.8</c>. Null when it does not say, as before .NET 4.</summary>
    public string? TargetFramework { get; init; }

    /// <summary>The runtime version in the head of the metadata: <c>v2.0.50727</c> or <c>v4.0.30319</c>.</summary>
    public string? RuntimeVersion { get; init; }

    /// <summary>The assemblies it was built against. The compiler leaves out those that the code does not use.</summary>
    public IReadOnlyList<AssemblyReferenceInfo> References { get; init; } = [];

    /// <summary>How many there are; more than <see cref="References"/> holds when that list was cut.</summary>
    public int ReferenceTotal { get; init; }
}

/// <param name="Name">Name of the assembly.</param>
/// <param name="Version">Version it was built against. The one that comes with the application can be another.</param>
/// <param name="IsDotNet">Whether it is a part of .NET itself, judged by its name, version and public key token, and the target framework.</param>
/// <param name="CanBePackage">Whether it is from Microsoft, but the metadata does not show whether it is a part of .NET or a package.</param>
public sealed record AssemblyReferenceInfo(string Name, string Version, bool IsDotNet, bool CanBePackage = false);

/// <summary>
/// A JNI export decoded from its mangled symbol name: <c>Java_com_example_Foo_bar</c> →
/// class <c>com.example.Foo</c>, method <c>bar</c>. This is the bridge between decompiled Java
/// (jadx) and native code (zword or Ghidra).
/// </summary>
public sealed record JniBinding
{
    public required string Symbol { get; init; }
    public required string JavaClass { get; init; }
    public required string JavaMethod { get; init; }

    /// <summary>Overload signature suffix when present (after <c>__</c>).</summary>
    public string? Signature { get; init; }
}

/// <summary>A third-party library detected inside a native binary by string/symbol fingerprint.</summary>
public sealed record LibraryFingerprint
{
    public required string Library { get; init; }
    public string? Version { get; init; }
    public required ConfidenceLevel Confidence { get; init; }
    public IReadOnlyList<string> MatchedIndicators { get; init; } = [];
}

/// <summary>Whose code a function is, as far as its source path, its name or a known library function shows.</summary>
public enum CodeOrigin
{
    Unknown,

    /// <summary>Its source file is not one of the compiler or of an SDK. It can still be a third-party library that was built with the program.</summary>
    Own,

    /// <summary>The compiler or an SDK brought it.</summary>
    Library,
}

/// <summary>A function recovered by a decompiler engine (zword or Ghidra).</summary>
public sealed record NativeFunction
{
    public required string Name { get; init; }
    public required string EntryAddress { get; init; }
    public long Size { get; init; }
    public bool IsThunk { get; init; }
    public bool IsExternal { get; init; }
    public IReadOnlyList<string> Callers { get; init; } = [];
    public IReadOnlyList<string> Callees { get; init; } = [];

    /// <summary>String literals referenced from the function body.</summary>
    public IReadOnlyList<string> ReferencedStrings { get; init; } = [];

    /// <summary>Decompiled pseudocode when decompilation was requested and succeeded.</summary>
    public string? Pseudocode { get; init; }

    /// <summary>How far the engine got ("complete", "partial", "failed", ...); null when the engine does not say.</summary>
    public string? Status { get; init; }

    /// <summary>The name with its namespace or class, when it differs from <see cref="Name"/>. Ghidra only.</summary>
    public string? FullName { get; init; }

    /// <summary>Return type, name and parameters, partly inferred. Ghidra only.</summary>
    public string? Signature { get; init; }

    /// <summary>The engine made the name up from the address (<c>FUN_00401000</c>, <c>sub_401000</c>).</summary>
    public bool IsGeneratedName { get; init; }

    public CodeOrigin Origin { get; init; }

    /// <summary>Name of the source file without its folder, which can hold the name of a person.</summary>
    public string? SourceFile { get; init; }
}

/// <summary>What became of the debug file (PDB) that a Windows program names.</summary>
public enum DebugFileState
{
    /// <summary>The program names none, or none with a plain file name.</summary>
    NotRecorded,
    NotFound,

    /// <summary>Ghidra did not load it, because it belongs to another build or is damaged.</summary>
    Refused,

    /// <summary>Function names, types and source files are from it.</summary>
    Used,

    /// <summary>It was found, but it could not be read, Ghidra failed with it, or the functions are not from Ghidra.</summary>
    NotUsed,
}

/// <param name="Name">The file name only: the recorded folder can hold the name of a person. Empty when none is recorded.</param>
/// <param name="State">What became of it.</param>
/// <param name="Sha256">The content of the file that was found; null when there is none or it could not be read.</param>
public sealed record DebugFileInfo(string Name, DebugFileState State, string? Sha256);

/// <summary>
/// Everything Prybar knows about one native binary (an APK <c>lib/*.so</c>, a desktop executable, a firmware blob), and
/// about the other application files that <see cref="Kind"/> names.
/// </summary>
public sealed record NativeBinaryInfo
{
    public required string Path { get; init; }
    public required string Sha256 { get; init; }

    /// <summary>What the file is. .NET files list P/Invoke declarations as <see cref="Imports"/>.</summary>
    public AppFileKind Kind { get; init; } = AppFileKind.Native;

    /// <summary>File a copy in <c>native/binaries/</c> was made from.</summary>
    public string? SourcePath { get; init; }

    /// <summary>Files from other paths use this copy too, so it stays when the file at <see cref="SourcePath"/> changes.</summary>
    public bool IsSharedCopy { get; init; }
    public long SizeBytes { get; init; }
    public required BinaryFormat Format { get; init; }
    public string Architecture { get; init; } = "unknown";
    public int Bitness { get; init; }
    public bool LittleEndian { get; init; } = true;

    /// <summary>Android ABI folder the library came from (arm64-v8a, armeabi-v7a, x86_64, ...), when applicable.</summary>
    public string? Abi { get; init; }

    public IReadOnlyList<string> NeededLibraries { get; init; } = [];
    public IReadOnlyList<NativeSymbol> Imports { get; init; } = [];
    public IReadOnlyList<NativeSymbol> Exports { get; init; } = [];
    public IReadOnlyList<JniBinding> JniBindings { get; init; } = [];
    public IReadOnlyList<ExtractedUrl> Urls { get; init; } = [];
    public IReadOnlyList<string> BleUuids { get; init; } = [];
    public IReadOnlyList<LibraryFingerprint> Libraries { get; init; } = [];
    public int StringCount { get; init; }

    /// <summary>
    /// Functions from the decompiler provider; empty when only static header analysis ran. Zword's are in address order;
    /// Ghidra's stand by origin: own, unknown, library, and last the stubs that only jump to another function.
    /// </summary>
    public IReadOnlyList<NativeFunction> Functions { get; init; } = [];

    /// <summary>How many functions the engine found; more than <see cref="Functions"/> holds when that list was truncated.</summary>
    public int? FunctionTotal { get; init; }

    /// <summary>The debug file that belongs to <see cref="Functions"/>; null for a file that is no Windows program.</summary>
    public DebugFileInfo? DebugFile { get; init; }

    /// <summary>Types of a .NET file, compiler-generated ones left out.</summary>
    public IReadOnlyList<CodeType> Types { get; init; } = [];

    /// <summary>How many types there are; more than <see cref="Types"/> holds when that list was cut.</summary>
    public int TypeTotal { get; init; }

    /// <summary>The .NET assembly, or those that were read in a program that is packed into one file, the main one first.</summary>
    public IReadOnlyList<DotNetAssembly> Assemblies { get; init; } = [];

    /// <summary>Folder in the project with the decompiled C# source; null when there is none.</summary>
    public string? SourceFolder { get; init; }
    public int SourceFileCount { get; init; }

    /// <summary>
    /// Libraries packed inside the file that were not read. Parts of .NET itself are only counted, in a limitation.
    /// </summary>
    public IReadOnlyList<string> UnreadLibraries { get; init; } = [];

    /// <summary>What an Electron application states about itself; null for other files.</summary>
    public PackageManifest? Package { get; init; }

    /// <summary>Which providers contributed ("elf-reader", "strings", "zword", "ghidra").</summary>
    public IReadOnlyList<string> Providers { get; init; } = [];

    public IReadOnlyList<Evidence> Evidence { get; init; } = [];
    public IReadOnlyList<ResidualUnknown> Unknowns { get; init; } = [];
    public IReadOnlyList<string> Limitations { get; init; } = [];

    /// <summary>Set by the run that analyzed the file, never read from knowledge.</summary>
    [JsonIgnore]
    public EngineReport? Engine { get; init; }
}
