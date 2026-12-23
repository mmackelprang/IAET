using System.Buffers.Binary;
using FluentAssertions;
using Prybar.Core.Models;

namespace Prybar.Native.Tests;

public sealed class CodeCheckTests
{
    /// <summary>A 64-bit PE library with one section.</summary>
    internal static byte[] Pe(uint sectionFlags, uint entryPoint = 0, ushort sections = 1)
    {
        var image = new byte[1024];
        "MZ"u8.CopyTo(image);
        image[0x3C] = 0x80;
        "PE\0\0"u8.CopyTo(image.AsSpan(0x80));
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x84), 0x8664);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x86), sections);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x94), 240);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x98), 0x20B);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0xA8), entryPoint);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x98 + 240 + 36), sectionFlags);
        return image;
    }

    /// <summary>A 64-bit ELF file with one loaded segment.</summary>
    private static byte[] Elf(uint segmentFlags, ulong fileSize, ushort segments = 1, ulong entryPoint = 0)
    {
        var image = new byte[256];
        byte[] start = [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1];
        start.CopyTo(image, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(24), entryPoint);
        image[32] = 64;
        image[54] = 56;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(56), segments);
        image[64] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(68), segmentFlags);
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(96), fileSize);
        return image;
    }

    [Fact]
    public void Only_complete_headers_without_executable_parts_mean_no_code()
    {
        CodeCheck.HasNoCode(Pe(0x4000_0040), BinaryFormat.Pe).Should().BeTrue("the only section is data");
        CodeCheck.HasNoCode(Pe(0x6000_0020), BinaryFormat.Pe).Should().BeFalse();
        CodeCheck.HasNoCode(Pe(0x4000_0040, entryPoint: 0x1000), BinaryFormat.Pe).Should().BeFalse("something is started");
        CodeCheck.HasNoCode(Pe(0x4000_0040, sections: 0), BinaryFormat.Pe).Should().BeFalse("there is nothing to judge by");
        CodeCheck.HasNoCode(Pe(0x4000_0040, sections: 500), BinaryFormat.Pe).Should().BeFalse("the table is cut off");

        CodeCheck.HasNoCode(Elf(4, 100), BinaryFormat.Elf).Should().BeTrue();
        CodeCheck.HasNoCode(Elf(5, 100), BinaryFormat.Elf).Should().BeFalse();
        CodeCheck.HasNoCode(Elf(4, 100, entryPoint: 0x100), BinaryFormat.Elf).Should().BeFalse("firmware can start in a segment that is not marked as code");
        CodeCheck.HasNoCode(Elf(5, 0), BinaryFormat.Elf).Should().BeTrue("only debug information is left");
        CodeCheck.HasNoCode(Elf(4, 100, segments: 0), BinaryFormat.Elf).Should().BeFalse();
        CodeCheck.HasNoCode(Elf(4, 100, segments: 900), BinaryFormat.Elf).Should().BeFalse();
    }

    [Theory]
    [InlineData(BinaryFormat.Pe)]
    [InlineData(BinaryFormat.Elf)]
    public void Damaged_headers_count_as_code_and_never_throw(BinaryFormat format)
    {
        var image = format == BinaryFormat.Pe ? Pe(0x4000_0040) : Elf(4, 100);
        for (var length = 0; length < 120; length++)
            CodeCheck.HasNoCode(image.AsSpan(0, length), format).Should().BeFalse();
        for (var at = 0; at < image.Length; at++)
        {
            var changed = image.ToArray();
            changed.AsSpan(at, Math.Min(8, image.Length - at)).Fill(0xFF);
            var act = () => CodeCheck.HasNoCode(changed, format);
            act.Should().NotThrow();
        }
    }
}
