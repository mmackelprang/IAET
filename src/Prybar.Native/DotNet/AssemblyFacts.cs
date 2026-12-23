using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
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

    /// <summary>Why the metadata could not be read to its end; null when it was.</summary>
    public string? Damage { get; private set; }

    /// <summary>A referenced assembly has a name that a program looking for its file could take for a path.</summary>
    public bool HasPathAsReference { get; private set; }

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
        HasPathAsReference = true;
        HasPathAsReference = reader.AssemblyReferences.Take(MaxRows).Any(r => tables.Name(reader.GetAssemblyReference(r).Name).AsSpan().ContainsAny("/\\:"))
            || (reader.IsAssembly && tables.Name(reader.GetAssemblyDefinition().Name).AsSpan().ContainsAny("/\\:"));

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
            if (reader.GetUserString(text) is { Length: > 7 } value)
                _strings.Add(new ExtractedString(value, reader.GetHeapOffset(text), "user string"));
        }
    }

    /// <summary>The name in the source: the compiler puts the call for <c>[LibraryImport]</c> into <c>&lt;Open&gt;g____PInvoke|1_0</c>.</summary>
    private static string MethodName(string name) =>
        name.StartsWith('<') && name.IndexOf('>', StringComparison.Ordinal) is > 1 and var end ? name[1..end] : name;

    /// <summary>Reads names from the heap itself, because the reader has no way to read only the start of one.</summary>
    private sealed class Tables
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

        public string Name(StringHandle handle)
        {
            if (handle.IsNil)
                return string.Empty;
            var start = _names + Reader.GetHeapOffset(handle);
            var rest = _metadata.AsSpan()[start.._namesEnd];
            var shown = rest[..Math.Min(rest.Length, MaxNameBytes)];
            return shown.IndexOf((byte)0) is var end and >= 0 ? Encoding.UTF8.GetString(shown[..end]) : Encoding.UTF8.GetString(shown) + "...";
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
