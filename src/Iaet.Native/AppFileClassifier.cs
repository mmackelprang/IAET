using System.Buffers.Binary;
using Iaet.Core.Models;

namespace Iaet.Native;

/// <summary>Kind and header facts of one file. <see cref="Reason"/> says why it cannot be analyzed as native code.</summary>
public sealed record AppFileClassification(AppFileKind Kind, BinaryDetection? Detection = null, string? Role = null, string? Reason = null);

/// <summary>
/// Classifies a file by its content, reading only headers. Every offset in a header is untrusted, so each read is
/// limited in size and a read past the end of the file gives fewer bytes, never an error.
/// </summary>
public static class AppFileClassifier
{
    public const string DotNetReason = "needs a .NET decompiler";
    public const string ElectronReason = "Electron archive; its JavaScript is not analyzed here";
    public const string NotCodeReason = "not a program or library";
    public const string EmptyReason = "empty file";
    public const string DamagedReason = "starts like a program but its header is incomplete or damaged";
    public const string JavaReason = "Java class file";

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
        var isAsar = head is [4, 0, 0, 0, ..] && head.AsSpan(Math.Min(16, head.Length)).StartsWith("{\"files\""u8);
        return isAsar || fileName.Equals("app.asar", StringComparison.OrdinalIgnoreCase)
            ? new AppFileClassification(AppFileKind.ElectronArchive, Reason: ElectronReason)
            : Other(NotCodeReason);
    }

    private static AppFileClassification Other(string reason) => new(AppFileKind.Other, Reason: reason);

    private static AppFileClassification ClassifyPe(Stream stream, byte[] head)
    {
        if (head.Length < 64)
            return Other(DamagedReason);
        var pe = ReadAt(stream, BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0x3C)), 264);
        if (pe is not [(byte)'P', (byte)'E', 0, 0, ..] || pe.Length < 26)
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
        return HasCliHeader(optional)
            ? new AppFileClassification(AppFileKind.DotNet, detection, role, DotNetReason)
            : new AppFileClassification(AppFileKind.Native, detection, role);
    }

    private static bool HasCliHeader(ReadOnlySpan<byte> optional)
    {
        if (optional.Length < 2)
            return false;
        var directories = BinaryPrimitives.ReadUInt16LittleEndian(optional) switch
        {
            0x10B => 96,
            0x20B => 112,
            _ => int.MaxValue,
        };
        if (directories > optional.Length)
            return false;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(optional[(directories - 4)..]);
        var entry = directories + (CliHeaderDirectory * 8);
        return count > CliHeaderDirectory && entry + 8 <= optional.Length
            && BinaryPrimitives.ReadUInt32LittleEndian(optional[entry..]) != 0
            && BinaryPrimitives.ReadUInt32LittleEndian(optional[(entry + 4)..]) != 0;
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
