using FluentAssertions;
using Prybar.Native.DotNet;
using Prybar.Tests.Probes;

namespace Prybar.Native.Tests.DotNet;

public sealed class ProgramFilesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("prybar-program").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Put(string file, params string[] references) => Put(file, TestAssembly.Create(Path.GetFileNameWithoutExtension(file), references));

    private string Put(string file, byte[] content)
    {
        var path = Path.Combine(_dir, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    [Fact]
    public void Follows_references_but_takes_nothing_else()
    {
        var program = Put("A.exe", "mscorlib", "B");
        Put("B.dll", "C", "B", "A");
        Put("C.dll", "b");
        Put("D.exe", "E");
        Put("E.dll");
        Put("sub/F.dll");

        var files = ProgramFiles.Of(program);

        files.Program.Should().Be("A.exe");
        files.Assemblies.Should().Equal("A.exe", "B.dll", "C.dll");
        files.SettingsFile.Should().BeNull();
    }

    [Fact]
    public void Other_capitals_are_no_other_file_when_only_one_fits()
    {
        var names = new FileNames(["Shop.exe.Config", "shop.core.dll", "Shop.Data.dll", "shop.data.dll"]);

        names.Find("Shop.exe.config").Should().Be("Shop.exe.Config");
        names.Find("Shop.Core.dll").Should().Be("shop.core.dll");
        names.Find("Shop.Data.dll").Should().Be("Shop.Data.dll");
        names.Find("SHOP.DATA.dll").Should().BeNull();
        names.Find("Shop.Gone.dll").Should().BeNull();
    }

    [Fact]
    public void Files_are_found_with_other_capitals()
    {
        var program = Put("Shop.exe", "Shop.Core");
        Put("shop.core.dll", TestAssembly.Create("Shop.Core"));
        Put("Shop.exe.Config", [1]);

        var files = ProgramFiles.Of(program);

        files.Assemblies.Should().Equal("Shop.exe", "shop.core.dll");
        files.SettingsFile.Should().Be("Shop.exe.Config");
        files.MissingReferences.Should().BeEmpty();
    }

    [Fact]
    public void Reports_references_that_are_not_there()
    {
        var program = Put("A.exe", TestAssembly.Create("A", null, ("System.Data", TestAssembly.FrameworkToken), ("Shop.Gone", null), ("B", null), ("../outside", null)));
        Put("B.dll", "Shop.Gone", "Shop.Far");

        var files = ProgramFiles.Of(program);

        files.Assemblies.Should().Equal("A.exe", "B.dll");
        files.MissingReferences.Should().Equal("Shop.Gone", "../outside", "Shop.Far");
    }

    [Fact]
    public void Takes_the_file_that_dotnet_would_load()
    {
        var program = Put("A.exe", "B", "C", "D");
        Put("A.dll", "Foreign");
        Put("Foreign.dll");
        Put("B.exe", "Foreign");
        Put("B.dll", "A"); // The program itself is loaded already, so A.dll is not looked for.
        Put("C.dll", TestAssembly.Create("Another", "Foreign"));
        Put("C.exe");
        Put("D.dll", "not a program"u8.ToArray());

        var files = ProgramFiles.Of(program);

        files.Assemblies.Should().Equal("A.exe", "B.dll", "C.exe");
        files.MissingReferences.Should().Equal("D");
    }

    [Fact]
    public void A_file_with_another_key_is_not_the_one_that_is_meant()
    {
        byte[] token = [1, 2, 3, 4, 5, 6, 7, 8];
        var program = Put("A.exe", TestAssembly.Create("A", null, ("B", token)));
        Put("B.dll", TestAssembly.Create("B", [9, 9, 9]));

        ProgramFiles.Of(program).MissingReferences.Should().Equal("B");
    }

    [Fact]
    public void A_part_of_the_framework_is_not_taken_from_the_folder()
    {
        // The .NET Framework loads its own parts from the system, also when another program left some here.
        var program = Put("A.exe", TestAssembly.Create("A", null, ("System.Data", TestAssembly.FrameworkToken)));
        Put("System.Data.dll", TestAssembly.Create("System.Data", null, ("Foreign", null)));

        var files = ProgramFiles.Of(program);

        files.Assemblies.Should().Equal("A.exe");
        files.MissingReferences.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Each_version_of_a_reference_is_judged(bool packageFirst, bool isThere)
    {
        // 4.0.0.0 is a part of the .NET Framework, and 4.2.0.0 comes as a package.
        (string, byte[]?, Version) part = ("System.Net.Http", FrameworkHttpToken, new Version(4, 0, 0, 0));
        (string, byte[]?, Version) package = part with { Item3 = new Version(4, 2, 0, 0) };
        var program = Put("A.exe", TestAssembly.Create("A", null, [packageFirst ? package : part, ("B", null, new Version(1, 0))]));
        Put("B.dll", TestAssembly.Create("B", null, [packageFirst ? part : package]));
        if (isThere)
            File.Copy(typeof(HttpClient).Assembly.Location, Path.Combine(_dir, "System.Net.Http.dll"));

        var files = ProgramFiles.Of(program);

        files.Assemblies.Contains("System.Net.Http.dll").Should().Be(isThere);
        files.MissingReferences.Contains("System.Net.Http").Should().Be(!isThere);
    }

    /// <summary>The key token of System.Net.Http, which no test can sign with. The library of .NET itself has it.</summary>
    private static readonly byte[] FrameworkHttpToken = Convert.FromHexString("b03f5f7f11d50a3a");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_reference_with_another_key_does_not_hide_one_that_fits(bool wrongFirst)
    {
        (string, byte[]?) wrong = ("C", [1, 2, 3, 4, 5, 6, 7, 8]);
        (string, byte[]?) fits = ("C", null);
        var program = Put("A.exe", TestAssembly.Create("A", null, wrongFirst ? wrong : fits, ("B", null)));
        Put("B.dll", TestAssembly.Create("B", null, wrongFirst ? fits : wrong));
        Put("C.dll");

        var files = ProgramFiles.Of(program);

        files.Assemblies.Should().BeEquivalentTo("A.exe", "B.dll", "C.dll");
        files.MissingReferences.Should().BeEmpty();
    }

    [Fact]
    public void Finds_the_settings_file()
    {
        var program = Put("A.exe");
        Put("appsettings.json", "{}"u8.ToArray());
        ProgramFiles.Of(program).SettingsFile.Should().BeNull("nothing says that these settings are for this program");

        Put("A.runtimeconfig.json", "{}"u8.ToArray());
        ProgramFiles.Of(program).SettingsFile.Should().Be("appsettings.json");
        ProgramFiles.Of(program).SecondSettingsFile.Should().BeNull();

        Put("A.exe.config", "<x/>"u8.ToArray());
        ProgramFiles.Of(program).SettingsFile.Should().Be("A.exe.config");
        ProgramFiles.Of(program).SecondSettingsFile.Should().Be("appsettings.json");
    }

    [Fact]
    public void A_native_starter_stands_for_its_dotnet_program()
    {
        var starter = Put("A.exe", "native"u8.ToArray());
        Put("A.dll", "B");
        Put("B.dll");
        FluentActions.Invoking(() => ProgramFiles.Of(starter)).Should().Throw<InvalidDataException>("nothing says that they belong together");

        Put("A.runtimeconfig.json", "{}"u8.ToArray());
        Put("A.deps.json", "{}"u8.ToArray());
        Put("A.exe", [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, .. new byte[57]]);
        var expected = new ProgramFileSet("A.dll", ["A.dll", "B.dll"], null, []) { StartFiles = ["A.exe", "A.runtimeconfig.json", "A.deps.json"] };
        ProgramFiles.Of(starter).Should().BeEquivalentTo(expected);
        ProgramFiles.Of(Path.Combine(_dir, "A.dll")).Should().BeEquivalentTo(expected);
    }

    [WindowsFact]
    public void A_needed_file_that_is_in_use_is_an_error()
    {
        var program = Put("A.exe", "B");
        using var open = new FileStream(Put("B.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        FluentActions.Invoking(() => ProgramFiles.Of(program)).Should().Throw<IOException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ilspy_sees_the_files_of_the_program_and_no_other(bool ownIsUnsafe)
    {
        var program = Put("A.exe", ownIsUnsafe ? ["B", "../outside"] : ["B"]);
        Put("B.dll");
        Put("Bad.dll", "../outside");
        var project = Path.Combine(_dir, "project");
        var ilspy = new FakeIlspy { OnDecompile = (_, output) => File.WriteAllText(Path.Combine(output, "A.cs"), "class A;") };
        using var references = new ProgramReferences(_dir, ProgramFiles.Of(program), project);
        Directory.EnumerateFiles(references.FullPath).Select(Path.GetFileName).Should().BeEquivalentTo("A.exe", "B.dll");

        var info = await DotNetAnalyzer.AnalyzeAsync(Path.Combine(_dir, "B.dll"), "native/app-binaries/B.dll",
            new DotNetOptions { ProjectDirectory = project, Ilspy = (await IlspyTool.StartAsync(ilspy)).Tool, ReferenceDirectory = references.FullPath });

        ilspy.Runs[^1].Contains("-r").Should().Be(!ownIsUnsafe);
        info.Limitations.Any(l => l.Contains("did not look at the other files", StringComparison.Ordinal)).Should().Be(ownIsUnsafe);
        references.Dispose();
        Directory.Exists(references.FullPath).Should().BeFalse();
    }
}
