using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Prybar.Core.Models;
using Prybar.Native.Extractors;

namespace Prybar.Native.DotNet;

/// <summary>
/// What the metadata of a .NET file states. The file is only read, never loaded as code. The tables of a hostile file can
/// name one long text many times, or lead in a circle, so every list and every name has a limit.
/// </summary>
internal sealed class AssemblyFacts
{
    internal const int MaxTypes = 5_000;
    internal const int MaxImports = 5_000;
    private const int MaxNameBytes = 512;
    private const int MaxNesting = 16;

    /// <summary>Far more than a real program refers to.</summary>
    internal const int MaxReferences = 10_000;

    /// <summary>Limits the work on tables that name far more rows than a real program has.</summary>
    private const int MaxRows = 1_000_000;

    private readonly List<CodeType> _types = [];
    private readonly List<NativeSymbol> _imports = [];
    private readonly List<ExtractedString> _strings = [];

    public IReadOnlyList<CodeType> Types => _types;
    public int TypeTotal { get; private set; }
    public IReadOnlyList<NativeSymbol> Imports => _imports;
    public int ImportTotal { get; private set; }

    /// <summary>The texts that the code loads. Constants and attribute values are stored elsewhere.</summary>
    public IReadOnlyList<ExtractedString> Strings => _strings;

    /// <summary>All texts among them that start with a slash, short ones too. Null when there are too many to keep.</summary>
    public IReadOnlySet<string>? Paths => _paths.Count < MaxPaths ? _paths : null;
    private readonly HashSet<string> _paths = new(StringComparer.Ordinal);
    private const int MaxPaths = 100_000;

    /// <summary>Null when the metadata was damaged before this could be read.</summary>
    public DotNetAssembly? Assembly { get; private set; }

    /// <summary>Why the metadata could not be read to its end; null when it was.</summary>
    public string? Damage { get; private set; }

    /// <summary>
    /// A name that a program looking for a referenced file could take for a path, or names that could not all be
    /// checked. ILSpy may not read such a file.
    /// </summary>
    public bool MayLeadElsewhere { get; private set; }

    /// <summary>The same check for a file that another one can refer to. False for a file without .NET metadata.</summary>
    public static bool CanLeadElsewhere(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            return IsDotNet(pe) && LeadsElsewhere(new Tables(pe));
        }
#pragma warning disable CA1031 // What cannot be read cannot be checked.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return true;
        }
    }

    /// <summary>The public key token (empty without a key) and the culture (empty except for a translation) of an assembly.</summary>
    internal sealed record AssemblyIdentity(string Token, string Culture);

    /// <summary>Null for a file that is no .NET assembly or cannot be read.</summary>
    public static AssemblyIdentity? IdentityOf(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!IsDotNet(pe))
                return null;
            var tables = new Tables(pe);
            if (!tables.Reader.IsAssembly)
                return null;
            var assembly = tables.Reader.GetAssemblyDefinition();
            return new AssemblyIdentity(tables.TokenOf(assembly.PublicKey, isKey: true), tables.Name(assembly.Culture));
        }
#pragma warning disable CA1031 // As above.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>The names of the assemblies that a file refers to. Empty when it cannot be read.</summary>
    public static IReadOnlyList<string> ReferencesOf(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!IsDotNet(pe))
                return [];
            var tables = new Tables(pe);
            return tables.Reader.AssemblyReferences.Take(MaxReferences).Select(r => tables.Name(tables.Reader.GetAssemblyReference(r).Name)).ToList();
        }
#pragma warning disable CA1031 // Damaged tables give no references.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return [];
        }
    }

    /// <param name="Name">Its name in the metadata, which is the one that references use.</param>
    /// <param name="Token">Its public key token; empty without a key.</param>
    /// <param name="TargetFramework">Null when it does not say.</param>
    /// <param name="References">Empty when they are damaged.</param>
    internal sealed record AssemblyLinks(string Name, string Token, string? TargetFramework, IReadOnlyList<AssemblyLink> References);

    internal sealed record AssemblyLink(string Name, Version Version, string Token);

    /// <summary>What connects an assembly with others. Null for a file that is no .NET assembly or is damaged.</summary>
    /// <exception cref="IOException">The file cannot be opened, so nothing is known about it.</exception>
    /// <exception cref="UnauthorizedAccessException">As above.</exception>
    public static AssemblyLinks? LinksOf(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        AssemblyLinks? links = null;
        try
        {
            using var pe = new PEReader(stream);
            if (!IsDotNet(pe))
                return null;
            var tables = new Tables(pe);
            if (!tables.Reader.IsAssembly)
                return null;
            var assembly = tables.Reader.GetAssemblyDefinition();
            links = new AssemblyLinks(tables.Name(assembly.Name), tables.TokenOf(assembly.PublicKey, isKey: true), null, []);
            links = links with { TargetFramework = tables.TargetFramework(assembly) };
            return links with
            {
                References = tables.Reader.AssemblyReferences.Take(MaxReferences).Select(tables.Reader.GetAssemblyReference)
                    .Select(r => new AssemblyLink(tables.Name(r.Name), r.Version, tables.TokenOf(r.PublicKeyOrToken, r.Flags.HasFlag(AssemblyFlags.PublicKey)))).ToList(),
            };
        }
#pragma warning disable CA1031 // What was read before the damage still counts.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return links;
        }
    }

    /// <summary>The type with the method that starts the program. Null when there is none or it cannot be read.</summary>
    public static string? EntryTypeOf(byte[] image)
    {
        try
        {
            using var pe = new PEReader(new MemoryStream(image, writable: false));
            if (!pe.HasMetadata || pe.PEHeaders.CorHeader is not { } header || header.Flags.HasFlag(CorFlags.NativeEntryPoint))
                return null;
            var token = MetadataTokens.EntityHandle(header.EntryPointTokenOrRelativeVirtualAddress);
            if (token.IsNil || token.Kind != HandleKind.MethodDefinition)
                return null;
            var tables = new Tables(pe);
            var name = tables.TypeName(tables.Reader.GetMethodDefinition((MethodDefinitionHandle)token).GetDeclaringType());
            // A name that was cut names no type.
            return name.Contains("...", StringComparison.Ordinal) ? null : name;
        }
#pragma warning disable CA1031 // As above.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    private static bool IsDotNet(PEReader pe)
    {
        try
        {
            return pe.HasMetadata;
        }
        catch (BadImageFormatException)
        {
            return false; // Not a program file at all, which is true for ILSpy too.
        }
    }

    private static bool LeadsElsewhere(Tables tables)
    {
        var reader = tables.Reader;
        return reader.AssemblyReferences.Count > MaxReferences || reader.AssemblyFiles.Count > MaxReferences
            || reader.AssemblyReferences.Select(reader.GetAssemblyReference).Any(r => tables.IsNoPlainName(r.Name) || tables.IsNoPlainName(r.Culture))
            || reader.AssemblyFiles.Any(f => tables.IsNoPlainName(reader.GetAssemblyFile(f).Name))
            || (reader.IsAssembly && tables.IsNoPlainName(reader.GetAssemblyDefinition().Name));
    }

    public static AssemblyFacts Read(byte[] image)
    {
        var facts = new AssemblyFacts();
        try
        {
            using var pe = new PEReader(new MemoryStream(image, writable: false));
            if (!pe.HasMetadata)
                throw new BadImageFormatException("It has no .NET metadata.");
            facts.Read(new Tables(pe));
        }
#pragma warning disable CA1031 // The reader throws many kinds of errors for damaged tables, and what was read before still counts.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            facts.Damage = ex.GetType().Name;
        }
        return facts;
    }

    private void Read(Tables tables)
    {
        var reader = tables.Reader;
        // First, because it decides whether another tool may read the file.
        MayLeadElsewhere = true;
        MayLeadElsewhere = LeadsElsewhere(tables);
        Assembly = tables.Describe();

        foreach (var handle in reader.TypeDefinitions.Take(MaxRows))
        {
            var name = tables.TypeName(handle);
            if (name.Contains('<', StringComparison.Ordinal))
                continue;
            TypeTotal++;
            if (_types.Count < MaxTypes)
                _types.Add(new CodeType(name, tables.KindOf(handle)));
        }

        foreach (var handle in reader.MethodDefinitions.Take(MaxRows))
        {
            var method = reader.GetMethodDefinition(handle);
            if (!method.Attributes.HasFlag(MethodAttributes.PinvokeImpl))
                continue;
            var import = method.GetImport();
            // Without a library it is the native half of a mixed file, not a call into another one.
            if (import.Module.IsNil || tables.Name(reader.GetModuleReference(import.Module).Name) is not { Length: > 0 } library)
                continue;
            ImportTotal++;
            if (_imports.Count >= MaxImports)
                continue;
            var name = MethodName(tables.Name(method.Name));
            _imports.Add(new NativeSymbol
            {
                Name = import.Name.IsNil ? name : tables.Name(import.Name),
                Type = "function",
                Library = library,
                DeclaredBy = $"{tables.TypeName(method.GetDeclaringType())}.{name}",
            });
        }

        // Each entry starts behind the one before, so this reads the heap once.
        var text = MetadataTokens.UserStringHandle(0);
        while (!(text = reader.GetNextHandle(text)).IsNil)
        {
            var value = reader.GetUserString(text);
            if (value.Length > 7)
                _strings.Add(new ExtractedString(value, reader.GetHeapOffset(text), "user string"));
            if (value.Contains('/', StringComparison.Ordinal) && _paths.Count < MaxPaths)
                _paths.Add(value);
        }
    }

    /// <summary>The name in the source: the compiler puts the call for <c>[LibraryImport]</c> into <c>&lt;Open&gt;g____PInvoke|1_0</c>.</summary>
    private static string MethodName(string name) =>
        name.StartsWith('<') && name.IndexOf('>', StringComparison.Ordinal) is > 1 and var end ? name[1..end] : name;

    /// <summary>Reads names from the heap itself, because the reader has no way to read only the start of one.</summary>
    internal sealed class Tables
    {
        private readonly System.Collections.Immutable.ImmutableArray<byte> _metadata;
        private readonly int _names;
        private readonly int _namesEnd;

        public Tables(PEReader pe)
        {
            // Without projections every name is in the heap.
            Reader = pe.GetMetadataReader(MetadataReaderOptions.None);
            _metadata = pe.GetMetadata().GetContent();
            _names = Reader.GetHeapMetadataOffset(HeapIndex.String);
            _namesEnd = _names + Reader.GetHeapSize(HeapIndex.String);
        }

        public MetadataReader Reader { get; }

        private ReadOnlySpan<byte> Start(StringHandle handle)
        {
            var rest = _metadata.AsSpan()[(_names + Reader.GetHeapOffset(handle)).._namesEnd];
            return rest[..Math.Min(rest.Length, MaxNameBytes)];
        }

        /// <summary>True also for a name that is too long to be checked. A network path has these characters too.</summary>
        public bool IsNoPlainName(StringHandle handle)
        {
            if (handle.IsNil)
                return false;
            var name = Start(handle);
            return name.IndexOf((byte)0) is var end && (end < 0 || name[..end].ContainsAny("/\\:"u8));
        }

        public string Name(StringHandle handle)
        {
            if (handle.IsNil)
                return string.Empty;
            var shown = Start(handle);
            return shown.IndexOf((byte)0) is var end and >= 0 ? Encoding.UTF8.GetString(shown[..end]) : Encoding.UTF8.GetString(shown) + "...";
        }

        /// <summary>The version, target framework and references. A list that was cut says so.</summary>
        public DotNetAssembly Describe()
        {
            var assembly = Reader.IsAssembly ? Reader.GetAssemblyDefinition() : (AssemblyDefinition?)null;
            var target = assembly is { } described ? TargetFramework(described) : null;
            var references = Reader.AssemblyReferences.Take(MaxStoredReferences).Select(Reader.GetAssemblyReference)
                .Select(r => DotNetParts.Describe(Name(r.Name), r.Version, TokenOf(r.PublicKeyOrToken, r.Flags.HasFlag(AssemblyFlags.PublicKey)), target)).ToList();
            return new DotNetAssembly
            {
                Name = Name(assembly?.Name ?? Reader.GetModuleDefinition().Name),
                Version = assembly?.Version.ToString(),
                TargetFramework = target,
                RuntimeVersion = Reader.MetadataVersion is { Length: > 0 and < 64 } version ? version : null,
                References = references,
                ReferenceTotal = Reader.AssemblyReferences.Count,
            };
        }

        private const int MaxStoredReferences = 200;

        public string? TargetFramework(AssemblyDefinition assembly)
        {
            foreach (var (space, name, attribute, _) in LibraryAttributes(assembly))
            {
                if (name != "TargetFrameworkAttribute" || space != "System.Runtime.Versioning")
                    continue;
                try
                {
                    var value = Reader.GetBlobReader(attribute.Value);
                    return value.Length < 1024 && value.ReadUInt16() == 1 && value.ReadSerializedString() is { Length: > 0 } framework ? framework : null;
                }
                catch (BadImageFormatException)
                {
                    return null; // One damaged value says nothing about the rest.
                }
            }
            return null;
        }

        /// <summary>The attributes of an assembly whose types are in a library, each with the signature of its constructor.</summary>
        public IEnumerable<(string Space, string Name, CustomAttribute Attribute, BlobHandle Signature)> LibraryAttributes(AssemblyDefinition assembly)
        {
            foreach (var handle in assembly.GetCustomAttributes().Take(10_000))
            {
                var attribute = Reader.GetCustomAttribute(handle);
                if (attribute.Constructor.Kind != HandleKind.MemberReference)
                    continue;
                var constructor = Reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                if (constructor.Parent is not { Kind: HandleKind.TypeReference } parent)
                    continue;
                var type = Reader.GetTypeReference((TypeReferenceHandle)parent);
                yield return (Name(type.Namespace), Name(type.Name), attribute, constructor.Signature);
            }
        }

        /// <summary>The last eight bytes of the hash of a public key, which is how references name it.</summary>
        public string TokenOf(BlobHandle handle, bool isKey)
        {
            if (handle.IsNil)
                return string.Empty;
            var blob = Reader.GetBlobReader(handle);
            if (blob.Length is 0 or > 16 * 1024)
                return string.Empty;
            var key = blob.ReadBytes(blob.Length);
#pragma warning disable CA5350 // The format of assemblies prescribes SHA-1. Nothing is trusted because of it.
            return Convert.ToHexStringLower(isKey ? [.. SHA1.HashData(key)[^8..].Reverse()] : key);
#pragma warning restore CA5350
        }

        public string TypeName(TypeDefinitionHandle handle)
        {
            var type = Reader.GetTypeDefinition(handle);
            var name = Name(type.Name);
            for (var depth = 0; type.GetDeclaringType() is { IsNil: false } outer; depth++)
            {
                if (depth == MaxNesting)
                    return "..." + name;
                type = Reader.GetTypeDefinition(outer);
                name = $"{Name(type.Name)}.{name}";
            }
            return Name(type.Namespace) is { Length: > 0 } space ? $"{space}.{name}" : name;
        }

        public string KindOf(TypeDefinitionHandle handle)
        {
            var type = Reader.GetTypeDefinition(handle);
            if (type.Attributes.HasFlag(TypeAttributes.Interface))
                return "interface";
            if (type.BaseType.IsNil || type.BaseType.Kind != HandleKind.TypeReference)
                return "class";
            var parent = Reader.GetTypeReference((TypeReferenceHandle)type.BaseType);
            return (Name(parent.Namespace), Name(parent.Name)) switch
            {
                ("System", "Enum") => "enum",
                ("System", "ValueType") => "struct",
                ("System", "MulticastDelegate") => "delegate",
                _ => "class",
            };
        }
    }
}
