using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Prybar.Core.Models;

namespace Prybar.Native;

/// <summary>Kind and header facts of one file. <see cref="Reason"/> says why it cannot be analyzed.</summary>
public sealed record AppFileClassification(AppFileKind Kind, BinaryDetection? Detection = null, string? Role = null, string? Reason = null);

/// <summary>
/// Classifies a file by its content, reading only headers. Every offset in a header is untrusted, so each read is
/// limited in size and a read past the end of the file gives fewer bytes, never an error.
/// </summary>
public static class AppFileClassifier
{
    public const string DamagedArchiveReason = "has the name of an Electron archive but not the content: damaged, encrypted or something else";
    public const string AndroidReason = "Android package; read it with prybar apk decompile and prybar apk analyze, which need jadx";
    public const string NotCodeReason = "not a program or library";
    public const string EmptyReason = "empty file";
    public const string DamagedReason = "starts like a program but its header is incomplete or damaged";
    public const string Program16BitReason = "old 16-bit or OS/2 program, which is not supported";
    public const string NoPeHeaderReason = "starts like a DOS or Windows program but has no Windows (PE) header: an old DOS program, or damaged";

    /// <summary>Reasons of files that are or may be programs, although their kind is <see cref="AppFileKind.Other"/>.</summary>
    public static IReadOnlyList<string> UnsupportedProgramReasons { get; } = [Program16BitReason, NoPeHeaderReason, DamagedReason];

    public const string JavaReason = "Java class file";
    public const string JavaArchiveReason = "Java archive; its code is not analyzed here, a Java decompiler can read it";
    public const string ScriptReason = "script; its text is not analyzed here";

    /// <summary>The role of a Java archive that names a class to start.</summary>
    public const string JavaProgramRole = "Java program";
    public const string ScriptRole = "start script";

    private const int CliHeaderDirectory = 14;

    public static AppFileClassification Classify(Stream stream, string fileName)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(fileName);

        var head = ReadAt(stream, 0, 64);
        if (head.Length == 0)
            return Other(EmptyReason);

        var result = head switch
        {
            [(byte)'M', (byte)'Z', ..] => ClassifyPe(stream, head),
            [0x7F, (byte)'E', (byte)'L', (byte)'F', ..] => ClassifyElf(stream, head),
            _ => ClassifyMachO(stream, head),
        };
        if (result is not null)
            return result;

        // An asar archive starts with a 4-byte pickle size and holds its JSON file table at offset 16.
        if (head is [4, 0, 0, 0, ..] && head.AsSpan(Math.Min(16, head.Length)).StartsWith("{\"files\""u8))
            return new AppFileClassification(AppFileKind.ElectronArchive);
        if (HasExtension(fileName, ".asar"))
            return Other(DamagedArchiveReason);
        // A zip file can be anything, so here the extension decides too.
        if (head is [(byte)'P', (byte)'K', 3, 4, ..] && HasExtension(fileName, ".jar", ".war", ".ear"))
            return new AppFileClassification(AppFileKind.Java, Role: HasMainClass(stream) ? JavaProgramRole : "Java library", Reason: JavaArchiveReason);
        if (head is [(byte)'P', (byte)'K', 3, 4, ..] && HasExtension(fileName, ".apk"))
            return new AppFileClassification(AppFileKind.Android, Role: "Android package", Reason: AndroidReason);
        if (head is [(byte)'#', (byte)'!', ..] || (HasExtension(fileName, ".bat", ".cmd", ".ps1", ".sh", ".command", ".vbs") && (IsUtf16(head) || !head.Contains((byte)0))))
            return new AppFileClassification(AppFileKind.Script, Role: ScriptRole, Reason: ScriptReason);
        return Other(NotCodeReason);
    }

    private static bool IsUtf16(byte[] head) => head is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..];

    private static bool HasExtension(string fileName, params string[] extensions) =>
        extensions.Any(e => fileName.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    private static bool HasMainClass(Stream stream)
    {
        try
        {
            stream.Position = 0;
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.GetEntry("META-INF/MANIFEST.MF") is not { } manifest)
                return false;
            using var content = manifest.Open();
            // Real manifests are small; a larger one is read only in part.
            var buffer = new byte[64 * 1024];
            var length = content.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return Encoding.UTF8.GetString(buffer, 0, length).Split('\n').Any(l => l.StartsWith("Main-Class:", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static AppFileClassification Other(string reason) => new(AppFileKind.Other, Reason: reason);

    private static AppFileClassification ClassifyPe(Stream stream, byte[] head)
    {
        if (head.Length < 64)
            return Other(NoPeHeaderReason);
        var peOffset = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0x3C));
        var pe = ReadAt(stream, peOffset, 264);
        if (pe is [(byte)'N', (byte)'E', ..] or [(byte)'L', (byte)'E' or (byte)'X', ..])
            return Other(Program16BitReason);
        if (pe is not [(byte)'P', (byte)'E', 0, 0, ..])
            return Other(NoPeHeaderReason);
        if (pe.Length < 26)
            return Other(DamagedReason);

        // The detector expects one block, so the PE header is placed directly behind the DOS header.
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(0x3C), head.Length);
        var detection = BinaryFormatDetector.Detect((byte[])[.. head, .. pe]);

        var optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(20));
        var characteristics = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(22));
        if (pe.Length - 24 < Math.Min((int)optionalSize, 240))
            return Other(DamagedReason);
        var optional = pe.AsSpan(24, Math.Min(optionalSize, pe.Length - 24));
        var subsystem = optional.Length >= 70 ? BinaryPrimitives.ReadUInt16LittleEndian(optional[68..]) : 0;
        var role = (characteristics & 0x2000) != 0 ? "library" : subsystem switch
        {
            1 => "driver",
            2 => "window program",
            3 => "console program",
            _ => "program",
        };
        if (CliHeaderAddress(optional) is not { } address)
            return new AppFileClassification(AppFileKind.Native, detection, role);
        var sections = peOffset + 24L + optionalSize;
        return HasCliHeader(stream, address, sections, BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(6)))
            ? new AppFileClassification(AppFileKind.DotNet, detection, role)
            : Other(DamagedReason);
    }

    /// <summary>Whether the address leads to a CLI header, which starts with its own length of at least 72 bytes.</summary>
    private static bool HasCliHeader(Stream stream, uint address, long sectionTable, int sectionCount)
    {
        var table = ReadAt(stream, sectionTable, Math.Min(sectionCount, 96) * 40);
        for (var at = 0; at + 40 <= table.Length; at += 40)
        {
            var start = U32(table, at + 12, little: true);
            var length = U32(table, at + 16, little: true);
            if (address >= start && address - start < length)
                return ReadAt(stream, (long)U32(table, at + 20, little: true) + (address - start), 72) is { Length: 72 } header && U32(header, 0, little: true) >= 72;
        }
        return false;
    }

    /// <summary>The address of the CLI header that the optional header names; null for a file without .NET code.</summary>
    private static uint? CliHeaderAddress(ReadOnlySpan<byte> optional)
    {
        if (optional.Length < 2)
            return null;
        var directories = BinaryPrimitives.ReadUInt16LittleEndian(optional) switch
        {
            0x10B => 96,
            0x20B => 112,
            _ => int.MaxValue,
        };
        if (directories > optional.Length)
            return null;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(optional[(directories - 4)..]);
        var entry = directories + (CliHeaderDirectory * 8);
        return count > CliHeaderDirectory && entry + 8 <= optional.Length
            && BinaryPrimitives.ReadUInt32LittleEndian(optional[entry..]) != 0
            && BinaryPrimitives.ReadUInt32LittleEndian(optional[(entry + 4)..]) != 0
            ? BinaryPrimitives.ReadUInt32LittleEndian(optional[entry..]) : null;
    }

    private static AppFileClassification ClassifyElf(Stream stream, byte[] head)
    {
        var detection = BinaryFormatDetector.Detect(head);
        if (head.Length < (detection.Bitness == 64 ? 64 : 52))
            return Other(DamagedReason);
        var role = U16(head, 16, detection.LittleEndian) switch
        {
            1 => "object file",
            2 => "program",
            // A position-independent program and a library share this type; only a program names an interpreter.
            3 => HasInterpreter(stream, head, detection) ? "program" : "library",
            4 => "core dump",
            _ => null,
        };
        return new AppFileClassification(AppFileKind.Native, detection, role);
    }

    private static bool HasInterpreter(Stream stream, byte[] head, BinaryDetection detection)
    {
        var is64 = detection.Bitness == 64;
        var little = detection.LittleEndian;
        var offset = is64 ? (long)U64(head, 32, little) : U32(head, 28, little);
        var entrySize = U16(head, is64 ? 54 : 42, little);
        var count = Math.Min((int)U16(head, is64 ? 56 : 44, little), 128);
        if (entrySize is < 32 or > 256)
            return false;
        var table = ReadAt(stream, offset, entrySize * count);
        for (var at = 0; at + 4 <= table.Length; at += entrySize)
        {
            if (U32(table, at, little) == 3)
                return true;
        }
        return false;
    }

    private static AppFileClassification? ClassifyMachO(Stream stream, byte[] head)
    {
        var detection = BinaryFormatDetector.Detect(head);
        if (detection.Format == BinaryFormat.MachOFat)
        {
            // Java class files share this magic number. Their next field is a version of 45 or more, not a slice count.
            if (head.Length < 28)
                return Other(DamagedReason);
            if (U32(head, 4, little: false) is 0 or >= 45)
                return Other(JavaReason);
            var slice = ReadAt(stream, U32(head, 16, little: false), 32);
            return new AppFileClassification(AppFileKind.Native, detection, MachORole(slice));
        }
        if (detection.Format != BinaryFormat.MachO)
            return null;
        return head.Length < 28 ? Other(DamagedReason) : new AppFileClassification(AppFileKind.Native, detection, MachORole(head));
    }

    private static string? MachORole(byte[] header)
    {
        var detection = BinaryFormatDetector.Detect(header);
        if (detection.Format != BinaryFormat.MachO || header.Length < 16)
            return null;
        return U32(header, 12, detection.LittleEndian) switch
        {
            2 => "program",
            6 or 8 => "library",
            _ => null,
        };
    }

    /// <summary>
    /// Marks the native host of a .NET program (<c>bundle_marker.cpp</c> in dotnet/runtime). The 8 bytes in front hold
    /// the place of the packed .NET files, or zero when they lie next to the host.
    /// </summary>
    internal static readonly byte[] DotNetHostMarker =
    [
        0x8B, 0x12, 0x02, 0xB9, 0x6A, 0x61, 0x20, 0x38, 0x72, 0x7B, 0x93, 0x02, 0x14, 0xD7, 0xA0, 0x32,
        0x13, 0xF5, 0xB9, 0xE6, 0xEF, 0xAE, 0x33, 0x18, 0xEE, 0x3B, 0x2D, 0xCE, 0x24, 0xB3, 0x6A, 0xAE,
    ];

    /// <summary>Whether a native program carries .NET files inside. Reads the file once, in blocks.</summary>
    public static bool IsDotNetBundle(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        const int Overlap = 8 + 32 - 1;
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            stream.Position = 0;
            var kept = 0;
            int read;
            while ((read = stream.Read(buffer, kept, buffer.Length - kept)) > 0)
            {
                var block = buffer.AsSpan(0, kept + read);
                var at = block.IndexOf(DotNetHostMarker);
                if (at >= 8)
                    return BinaryPrimitives.ReadInt64LittleEndian(block[(at - 8)..]) is var place && place > 0 && place < stream.Length;
                kept = Math.Min(Overlap, block.Length);
                block[^kept..].CopyTo(buffer);
            }
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static byte[] ReadAt(Stream stream, long offset, int count)
    {
        if (offset < 0 || offset >= stream.Length)
            return [];
        stream.Position = offset;
        var buffer = new byte[(int)Math.Min(count, stream.Length - offset)];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return read == buffer.Length ? buffer : buffer[..read];
    }

    private static ushort U16(byte[] data, int at, bool little) =>
        little ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at)) : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at));

    private static uint U32(byte[] data, int at, bool little) =>
        little ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at)) : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));

    private static ulong U64(byte[] data, int at, bool little) =>
        little ? BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(at)) : BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(at));
}
