using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using FluentAssertions;
using Prybar.Native.DotNet;
using Prybar.Tests.Probes;

namespace Prybar.Native.Tests.DotNet;

/// <summary>All programs and paths here are invented.</summary>
public sealed class ProgramBuildTests
{
    private static ProgramBuild Read(TestAssembly.Build? build = null) => ProgramBuild.Read(TestAssembly.CreateProgram("ShopFill", "ShopFill", "Program", build));

    [Fact]
    public void A_program_says_how_it_was_built()
    {
        var build = Read(new TestAssembly.Build
        {
            Pdb = @"D:\work\shop\ShopFill\obj\Release\ShopFill.pdb", DebuggingModes = 2,
            Texts = [("AssemblyProductAttribute", "Shop Tools"), ("AssemblyCompanyAttribute", "Shop Ltd."), ("AssemblyCopyrightAttribute", "Copyright © Shop 2009"), ("AssemblyDescriptionAttribute", "Fills orders.\r\nEvery night."), ("AssemblyTitleAttribute", "Not asked for")],
        });

        build.Should().BeEquivalentTo(new ProgramBuild
        {
            PdbPath = @"D:\work\shop\ShopFill\obj\Release\ShopFill.pdb", Processor = "AnyCPU", IsOptimized = true,
            Product = "Shop Tools", Company = "Shop Ltd.", Copyright = "Copyright © Shop 2009", Description = "Fills orders. Every night.",
        });
    }

    [Fact]
    public void What_is_missing_or_empty_is_not_stated()
    {
        Read().Should().BeEquivalentTo(new ProgramBuild { Processor = "AnyCPU" });
        Read(new TestAssembly.Build { Texts = [("AssemblyProductAttribute", ""), ("AssemblyCompanyAttribute", " \n ")] }).Should().BeEquivalentTo(new ProgramBuild { Processor = "AnyCPU" });
        ProgramBuild.Read("no program"u8.ToArray()).Should().BeEquivalentTo(new ProgramBuild());
        ProgramBuild.Read([]).Should().BeEquivalentTo(new ProgramBuild());
    }

    [Theory]
    [InlineData(Machine.I386, CorFlags.ILOnly, "AnyCPU")]
    [InlineData(Machine.I386, CorFlags.ILOnly | CorFlags.StrongNameSigned, "AnyCPU")]
    [InlineData(Machine.I386, CorFlags.ILOnly | CorFlags.Requires32Bit | CorFlags.Prefers32Bit, "AnyCPU, 32-bit preferred")]
    [InlineData(Machine.I386, CorFlags.ILOnly | CorFlags.Requires32Bit, "x86")]
    [InlineData(Machine.I386, (CorFlags)0, "x86")]
    [InlineData(Machine.Amd64, CorFlags.ILOnly, "x64")]
    [InlineData(Machine.Arm64, CorFlags.ILOnly, "ARM64")]
    [InlineData(Machine.I386, CorFlags.ILOnly | CorFlags.Prefers32Bit, null)]
    [InlineData(Machine.PowerPC, CorFlags.ILOnly, null)]
    public void The_processor_comes_from_the_headers(Machine machine, CorFlags flags, string? processor) =>
        Read(new TestAssembly.Build { Machine = machine, Flags = flags }).Processor.Should().Be(processor);

    [Theory]
    [InlineData(2, true)] // Release
    [InlineData(0x107, false)] // Debug
    [InlineData(0, true)]
    public void The_attribute_says_whether_it_was_optimized(int modes, bool isOptimized) =>
        Read(new TestAssembly.Build { DebuggingModes = modes }).IsOptimized.Should().Be(isOptimized);

    [Theory]
    [InlineData(new byte[] { 0x20, 2, 1, 2, 2 }, new byte[] { 1, 0, 1, 1, 0, 0 }, false)] // As the first compilers wrote it: (isJITTrackingEnabled, isJITOptimizerDisabled)
    [InlineData(new byte[] { 0x20, 2, 1, 2, 2 }, new byte[] { 1, 0, 1, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 0x20, 2, 1, 2, 2 }, new byte[] { 1, 0, 1 }, null)]
    [InlineData(new byte[] { 0x20, 1, 1, 0x11, 5 }, new byte[] { 1, 0, 2 }, null)]
    [InlineData(new byte[] { 0x20, 0, 1 }, new byte[] { 1, 0, 0, 0 }, null)]
    [InlineData(new byte[0], new byte[] { 1, 0, 0, 0, 0, 0, 0, 0 }, null)]
    public void An_unusual_attribute_is_only_read_when_it_is_certain(byte[] signature, byte[] value, bool? isOptimized) =>
        Read(new TestAssembly.Build { Attributes = [("System.Diagnostics", "DebuggableAttribute", signature, value)] }).IsOptimized.Should().Be(isOptimized);

    [Theory]
    [InlineData(@"C:\Users\jane.doe\source\Shop\ShopFill.pdb", @"C:\Users\(user)\source\Shop\ShopFill.pdb")]
    [InlineData(@"c:\users\Jane Doe\Shop\ShopFill.pdb", @"c:\users\(user)\Shop\ShopFill.pdb")]
    [InlineData(@"C:\Documents and Settings\jane\My Documents\ShopFill.pdb", @"C:\Documents and Settings\(user)\My Documents\ShopFill.pdb")]
    [InlineData(@"C:\DOCUME~1\jane\LOCALS~1\Temp\ShopFill.pdb", @"C:\DOCUME~1\(user)\LOCALS~1\Temp\ShopFill.pdb")]
    [InlineData(@"\\files.shop.test\Users$\jane\ShopFill.pdb", @"\\files.shop.test\Users$\(user)\ShopFill.pdb")]
    [InlineData(@"\\?\C:\Users\jane\ShopFill.pdb", @"\\?\C:\Users\(user)\ShopFill.pdb")]
    [InlineData("C:/Users/jane/Shop/ShopFill.pdb", "C:/Users/(user)/Shop/ShopFill.pdb")]
    [InlineData("/Users/jane/Shop/ShopFill.pdb", "/Users/(user)/Shop/ShopFill.pdb")]
    [InlineData("/home/jane/shop/ShopFill.pdb", "/home/(user)/shop/ShopFill.pdb")]
    [InlineData("/mnt/c/Users//jane/ShopFill.pdb", "/mnt/c/Users//(user)/ShopFill.pdb")]
    [InlineData(@"\\wsl$\Ubuntu\home\jane\ShopFill.pdb", @"\\wsl$\Ubuntu\home\(user)\ShopFill.pdb")]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\jane\ShopFill.pdb", @"\\wsl.localhost\Ubuntu\home\(user)\ShopFill.pdb")]
    // The same name again, as a folder or as the file
    [InlineData(@"C:\Users\jane doe\src\Jane Doe\app\ShopFill.pdb", @"C:\Users\(user)\src\(user)\app\ShopFill.pdb")]
    [InlineData(@"D:\jane\Users\jane\app\JANE.pdb", @"D:\(user)\Users\(user)\app\(user).pdb")]
    [InlineData(@"C:\Users\jane\janes-shop\jane.shop\janet\jane.shop.pdb", @"C:\Users\(user)\janes-shop\jane.shop\janet\jane.shop.pdb")]
    [InlineData(@"C:\Users\jane.doe\app\jane.doe.pdb", @"C:\Users\(user)\app\(user).pdb")]
    [InlineData(@"C:\Users\users\app\ShopFill.pdb", @"C:\Users\(user)\app\ShopFill.pdb")]
    // With a domain, or the file of the debugger
    [InlineData(@"C:\Users\jane.CORP\jane\ShopFill.pdb", @"C:\Users\(user)\(user)\ShopFill.pdb")]
    [InlineData(@"C:\Users\jane.CORP\app\jane.pdb", @"C:\Users\(user)\app\(user).pdb")]
    [InlineData(@"C:\Users\jane.CORP.001\Jane\jane.corp.001\ShopFill.pdb", @"C:\Users\(user)\(user)\(user)\ShopFill.pdb")]
    [InlineData(@"C:\Users\jane.CORP\janes\corp\ShopFill.pdb", @"C:\Users\(user)\janes\corp\ShopFill.pdb")]
    [InlineData(@"C:\Users\jane\app\jane.vshost.pdb", @"C:\Users\(user)\app\(user).vshost.pdb")]
    [InlineData(@"C:\Users\jane.CORP\app\Jane.VSHost.pdb", @"C:\Users\(user)\app\(user).VSHost.pdb")]
    [InlineData(@"C:\Users\jane.CORP\app\jane.CORP.vshost.pdb", @"C:\Users\(user)\app\(user).vshost.pdb")]
    [InlineData(@"C:\Users\jane\app\ShopFill.vshost.pdb", @"C:\Users\(user)\app\ShopFill.vshost.pdb")]
    [InlineData(@"C:\Users\.jane\app\ShopFill.pdb", @"C:\Users\(user)\app\ShopFill.pdb")]
    // Other forms of the folder with the users
    [InlineData(@"\\files.shop.test\home\jane\ShopFill.pdb", @"\\files.shop.test\home\(user)\ShopFill.pdb")]
    [InlineData(@"\\files.shop.test\home$\jane\ShopFill.pdb", @"\\files.shop.test\home$\(user)\ShopFill.pdb")]
    [InlineData(@"\\files.shop.test\data\home\jane\ShopFill.pdb", @"\\files.shop.test\data\home\(user)\ShopFill.pdb")]
    [InlineData(@"\\?\UNC\files.shop.test\home\jane\ShopFill.pdb", @"\\?\UNC\files.shop.test\home\(user)\ShopFill.pdb")]
    [InlineData(@"D:\home\jane\shop\ShopFill.pdb", @"D:\home\(user)\shop\ShopFill.pdb")]
    [InlineData(@"\home\jane\shop\ShopFill.pdb", @"\home\(user)\shop\ShopFill.pdb")]
    [InlineData(@"C:\cygwin64\home\jane\ShopFill.pdb", @"C:\cygwin64\home\(user)\ShopFill.pdb")]
    [InlineData(@"C:\msys64\home\jane\ShopFill.pdb", @"C:\msys64\home\(user)\ShopFill.pdb")]
    [InlineData(@"C:\Dokumente und Einstellungen\jane\ShopFill.pdb", @"C:\Dokumente und Einstellungen\(user)\ShopFill.pdb")]
    [InlineData(@"C:\DOKUME~1\jane\ShopFill.pdb", @"C:\DOKUME~1\(user)\ShopFill.pdb")]
    [InlineData(@"C:\Documents et paramètres\jane\ShopFill.pdb", @"C:\Documents et paramètres\(user)\ShopFill.pdb")]
    [InlineData(@"C:\WINNT\Profiles\jane\ShopFill.pdb", @"C:\WINNT\Profiles\(user)\ShopFill.pdb")]
    [InlineData(@"C:\Users\.\jane\ShopFill.pdb", @"C:\Users\.\(user)\ShopFill.pdb")]
    [InlineData(@"C:\Users\jane\..\john\ShopFill.pdb", @"C:\Users\(user)\..\(user)\ShopFill.pdb")]
    [InlineData("/home/./jane/ShopFill.pdb", "/home/./(user)/ShopFill.pdb")]
    [InlineData(@"C:\.\home\jane\ShopFill.pdb", @"C:\.\home\(user)\ShopFill.pdb")]
    [InlineData(@"D:\shop\Profiles\basic\ShopFill.pdb", @"D:\shop\Profiles\basic\ShopFill.pdb")]
    [InlineData(@"D:\work\home\shop\ShopFill.pdb", @"D:\work\home\shop\ShopFill.pdb")]
    [InlineData(@"D:\PowerUsers\shop\ShopFill.pdb", @"D:\PowerUsers\shop\ShopFill.pdb")]
    [InlineData(@"C:\Users\ShopFill.pdb", @"C:\Users\ShopFill.pdb")]
    [InlineData("/_/src/ShopFill/ShopFill.pdb", "/_/src/ShopFill/ShopFill.pdb")]
    [InlineData("ShopFill.pdb", "ShopFill.pdb")]
    public void The_name_of_a_user_in_the_path_is_replaced(string path, string shown) => Read(new TestAssembly.Build { Pdb = path }).PdbPath.Should().Be(shown);

    [Theory]
    [InlineData("entry size")]
    [InlineData("data place")]
    [InlineData("data size")]
    [InlineData("signature")]
    [InlineData("directory place")]
    public void A_damaged_debug_directory_is_a_problem_and_no_crash(string damage)
    {
        var image = TestAssembly.CreateProgram("ShopFill", "ShopFill", "Program", new TestAssembly.Build { Pdb = @"D:\shop\ShopFill.pdb", DebuggingModes = 2 });
        using var pe = new PEReader(new MemoryStream(image));
        var directory = pe.PEHeaders.PEHeader!.DebugTableDirectory;
        pe.PEHeaders.TryGetDirectoryOffset(directory, out var entry).Should().BeTrue();
        // The directory with the place of the debug directory is the seventh of the optional header.
        var place = pe.PEHeaders.PEHeaderStartOffset + 96 + 6 * 8;
        var data = pe.ReadDebugDirectory().Single(e => e.Type == DebugDirectoryEntryType.CodeView);
        var (offset, value) = damage switch
        {
            "entry size" => (place + 4, 27),
            "data place" => (entry + 24, int.MaxValue),
            "data size" => (entry + 16, 3),
            "signature" => (data.DataPointer, 0x12345678),
            _ => (place, 0x7000_0000),
        };
        BitConverter.GetBytes(value).CopyTo(image, offset);

        var build = ProgramBuild.Read(image);

        build.PdbPath.Should().BeNull();
        (build.Processor, build.IsOptimized).Should().Be(("AnyCPU", true), "the rest is read all the same");
        build.Problems.Should().Equal("the path of the PDB file, because the debug directory of the program is damaged");
    }

    [Fact]
    public void Damaged_or_very_long_texts_are_not_given()
    {
        var build = Read(new TestAssembly.Build
        {
            Pdb = @"D:\" + new string('p', 5000) + ".pdb",
            Texts = [("AssemblyProductAttribute", new string('x', 5000)), ("AssemblyCompanyAttribute", "Shop Ltd.")],
            Attributes = [("System.Reflection", "AssemblyCopyrightAttribute", [0x20, 1, 1, 0x0e], [1, 0, 0x7f, (byte)'a'])],
        });

        build.Should().BeEquivalentTo(new ProgramBuild
        {
            Processor = "AnyCPU", Company = "Shop Ltd.",
            Problems = ["the path of the PDB file, because it is too long", "the product, because it is too long", "the copyright, because it is damaged"],
        });
    }

    [Fact]
    public void An_attribute_of_another_namespace_is_not_the_one()
    {
        Read(new TestAssembly.Build { Attributes = [("Shop", "AssemblyProductAttribute", [0x20, 1, 1, 0x0e], [1, 0, 1, (byte)'a', 0, 0])] }).Product.Should().BeNull();
    }

    [Fact]
    public void A_program_that_is_cut_anywhere_gives_no_error()
    {
        var image = TestAssembly.CreateProgram("ShopFill", "ShopFill", "Program", new TestAssembly.Build { Pdb = @"D:\shop\ShopFill.pdb", DebuggingModes = 2, Texts = [("AssemblyProductAttribute", "Shop Tools")] });
        for (var length = 0; length < image.Length; length += 7)
            FluentActions.Invoking(() => ProgramBuild.Read(image[..length])).Should().NotThrow($"it has {length} bytes");
    }
}
