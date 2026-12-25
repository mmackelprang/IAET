using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Prybar.Tests.Probes;

/// <summary>Writes small .NET files without code, which are only read and never loaded.</summary>
internal static class TestAssembly
{
    /// <summary>The token with which references name the parts of the .NET Framework.</summary>
    public static readonly byte[] FrameworkToken = Convert.FromHexString("b77a5c561934e089");

    /// <param name="name">Its name in the metadata.</param>
    /// <param name="references">Names of the assemblies that it refers to.</param>
    public static byte[] Create(string name, params string[] references) => Create(name, null, [.. references.Select(r => (r, (byte[]?)null))]);

    /// <param name="name">Its name in the metadata.</param>
    /// <param name="publicKey">The public key; null for none.</param>
    /// <param name="references">The assemblies that it refers to, each with a public key token or null.</param>
    public static byte[] Create(string name, byte[]? publicKey, params (string Name, byte[]? Token)[] references) =>
        Create(name, publicKey, [.. references.Select(r => (r.Name, r.Token, new Version(2, 0, 0, 0)))]);

    /// <summary>What a program says about its build. Without it, the program is one for any processor and says nothing else.</summary>
    internal sealed record Build
    {
        public Machine Machine { get; init; } = Machine.I386;
        public CorFlags Flags { get; init; } = CorFlags.ILOnly;

        /// <summary>The path of the PDB file; null for a program that was built without one.</summary>
        public string? Pdb { get; init; }

        /// <summary>The entries of the debug directory as they are, in place of <see cref="Pdb"/>.</summary>
        public IReadOnlyList<(DebugDirectoryEntryType Type, byte[] Data)> DebugEntries { get; init; } = [];

        /// <summary>The value of its DebuggableAttribute; null for a program without one.</summary>
        public int? DebuggingModes { get; init; }

        /// <summary>Attributes of the namespace System.Reflection with one text each, such as AssemblyProductAttribute.</summary>
        public IReadOnlyList<(string Name, string Text)> Texts { get; init; } = [];

        /// <summary>Attributes with this value as it is, also a damaged one.</summary>
        public IReadOnlyList<(string Space, string Name, byte[] Signature, byte[] Value)> Attributes { get; init; } = [];
    }

    private static byte[] ValueOf(string text)
    {
        var value = new BlobBuilder();
        value.WriteUInt16(1);
        value.WriteSerializedString(text);
        value.WriteUInt16(0);
        return value.ToArray();
    }

    private static void AddBuild(MetadataBuilder metadata, AssemblyDefinitionHandle assembly, Build build)
    {
        var library = metadata.AddAssemblyReference(metadata.GetOrAddString("mscorlib"), new Version(4, 0, 0, 0), default, default, 0, default);
        IEnumerable<(string Space, string Name, byte[] Signature, byte[] Value)> attributes =
        [
            .. build.Texts.Select(t => ("System.Reflection", t.Name, (byte[])[0x20, 1, 1, 0x0e], ValueOf(t.Text))),
            .. build.DebuggingModes is { } modes ? [("System.Diagnostics", "DebuggableAttribute", [0x20, 1, 1, 0x11, 0x05], [1, 0, .. BitConverter.GetBytes(modes), 0, 0])] : ((string, string, byte[], byte[])[])[],
            .. build.Attributes,
        ];
        foreach (var (space, name, signature, value) in attributes)
        {
            var type = metadata.AddTypeReference(library, metadata.GetOrAddString(space), metadata.GetOrAddString(name));
            metadata.AddCustomAttribute(assembly, metadata.AddMemberReference(type, metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(signature)), metadata.GetOrAddBlob(value));
        }
    }

    /// <summary>A program that starts with the method Main of this type.</summary>
    public static byte[] CreateProgram(string name, string space, string type, Build? build = null)
    {
        build ??= new Build();
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString(name), metadata.GetOrAddGuid(new Guid(1, 2, 3, new byte[8])), default, default);
        var assembly = metadata.AddAssembly(metadata.GetOrAddString(name), new Version(1, 0), default, default, 0, AssemblyHashAlgorithm.None);
        metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        metadata.AddTypeDefinition(TypeAttributes.Class, metadata.GetOrAddString(space), metadata.GetOrAddString(type), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var signature = new BlobBuilder();
        new BlobEncoder(signature).MethodSignature().Parameters(0, r => r.Void(), _ => { });
        var main = metadata.AddMethodDefinition(MethodAttributes.Static, default, metadata.GetOrAddString("Main"), metadata.GetOrAddBlob(signature), 0, MetadataTokens.ParameterHandle(1));
        AddBuild(metadata, assembly, build);
        DebugDirectoryBuilder? debug = null;
        if (build.Pdb is not null)
            (debug = new DebugDirectoryBuilder()).AddCodeViewEntry(build.Pdb, new BlobContentId(new Guid(4, 5, 6, new byte[8]), 7), 0);
        foreach (var (kind, data) in build.DebugEntries)
            (debug ??= new DebugDirectoryBuilder()).AddEntry(kind, 0, 0, data, (blob, bytes) => blob.WriteBytes(bytes));
        var header = new PEHeaderBuilder(build.Machine, imageCharacteristics: Characteristics.ExecutableImage);
        var image = new BlobBuilder();
        new ManagedPEBuilder(header, new MetadataRootBuilder(metadata), new BlobBuilder(), debugDirectoryBuilder: debug, entryPoint: main, flags: build.Flags).Serialize(image);
        return image.ToArray();
    }

    /// <summary>The same with the version that each reference names.</summary>
    public static byte[] Create(string name, byte[]? publicKey, IReadOnlyList<(string Name, byte[]? Token, Version Version)> references)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString(name), metadata.GetOrAddGuid(new Guid(1, 2, 3, new byte[8])), default, default);
        metadata.AddAssembly(metadata.GetOrAddString(name), new Version(1, 0), default, publicKey is null ? default : metadata.GetOrAddBlob(publicKey), publicKey is null ? 0 : AssemblyFlags.PublicKey, AssemblyHashAlgorithm.None);
        metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        foreach (var (reference, token, version) in references)
            metadata.AddAssemblyReference(metadata.GetOrAddString(reference), version, default, token is null ? default : metadata.GetOrAddBlob(token), 0, default);
        var image = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateExecutableHeader(), new MetadataRootBuilder(metadata), new BlobBuilder()).Serialize(image);
        return image.ToArray();
    }
}
