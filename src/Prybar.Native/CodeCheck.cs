using System.Buffers.Binary;
using Prybar.Core.Models;

namespace Prybar.Native;

/// <summary>
/// Tells whether the headers mark nothing in a file as code, as in a DLL with only resources. Headers are
/// untrusted, so the answer is yes only when they are complete and plain; in any doubt the file counts as code.
/// </summary>
public static class CodeCheck
{
    public static bool HasNoCode(ReadOnlySpan<byte> image, BinaryFormat format) => format switch
    {
        BinaryFormat.Pe => PeHasNoCode(image),
        BinaryFormat.Elf => ElfHasNoCode(image),
        _ => false,
    };

    private static bool PeHasNoCode(ReadOnlySpan<byte> image)
    {
        const uint Code = 0x20, Execute = 0x2000_0000;
        if (image.Length < 64)
            return false;
        var pe = (long)BinaryPrimitives.ReadUInt32LittleEndian(image[0x3C..]);
        if (pe + 44 > image.Length)
            return false;
        var header = image[(int)pe..];
        var sections = BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
        var table = 24 + BinaryPrimitives.ReadUInt16LittleEndian(header[20..]);
        var entryPoint = BinaryPrimitives.ReadUInt32LittleEndian(header[40..]);
        if (sections == 0 || entryPoint != 0 || table + (sections * 40) > header.Length)
            return false;
        for (var i = 0; i < sections; i++)
        {
            if ((BinaryPrimitives.ReadUInt32LittleEndian(header[(table + (i * 40) + 36)..]) & (Code | Execute)) != 0)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Uses the program headers: a file without them, such as an object file, counts as code. So does a file with an
    /// entry point, because firmware can run code from a segment that is not marked as executable.
    /// </summary>
    private static bool ElfHasNoCode(ReadOnlySpan<byte> image)
    {
        if (image.Length < 64 || image[4] is not (1 or 2) || image[5] is not (1 or 2))
            return false;
        var is64 = image[4] == 2;
        var little = image[5] == 1;
        if ((is64 ? U64(image[24..], little) : U32(image[24..], little)) != 0)
            return false;
        var offset = is64 ? U64(image[32..], little) : U32(image[28..], little);
        var entrySize = U16(image[(is64 ? 54 : 42)..], little);
        var count = U16(image[(is64 ? 56 : 44)..], little);
        if (count == 0 || entrySize < (is64 ? 56 : 32) || offset > (ulong)image.Length || (ulong)(entrySize * count) > (ulong)image.Length - offset)
            return false;
        var hasLoad = false;
        for (var i = 0; i < count; i++)
        {
            var entry = image[((int)offset + (i * entrySize))..];
            if (U32(entry, little) != 1)
                continue;
            hasLoad = true;
            var executable = (U32(entry[(is64 ? 4 : 24)..], little) & 1) != 0;
            // Files with only debug information keep the segment but not its bytes.
            if (executable && (is64 ? U64(entry[32..], little) : U32(entry[16..], little)) != 0)
                return false;
        }
        return hasLoad;
    }

    private static ushort U16(ReadOnlySpan<byte> data, bool little) => little ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadUInt16BigEndian(data);

    private static uint U32(ReadOnlySpan<byte> data, bool little) => little ? BinaryPrimitives.ReadUInt32LittleEndian(data) : BinaryPrimitives.ReadUInt32BigEndian(data);

    private static ulong U64(ReadOnlySpan<byte> data, bool little) => little ? BinaryPrimitives.ReadUInt64LittleEndian(data) : BinaryPrimitives.ReadUInt64BigEndian(data);
}
