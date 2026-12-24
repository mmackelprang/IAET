using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Export;
using Prybar.Native;
using Prybar.Tests.Probes;

namespace Prybar.Specification.Tests;

/// <summary>Every credential here is made up.</summary>
public sealed class EvidenceCopiesTests : IDisposable
{
    private const string SourceFolder = "native/source/ShopFill.exe/0123456789abcdef-9.1.0";

    private const string Source = """
        using System;
        // api_key: hunter2-Correct
        class Program
        {
            const string Db = "Server=.;Database=Shop;User Id=sa;Password=hunter2-Correct";
            const string Key = "stored words 41";
            static void Main() => Console.WriteLine("Orders filled.");
        }
        """;

    private const string Settings = """
        <?xml version="1.0"?>
        <configuration>
          <connectionStrings>
            <add name="Shop" connectionString="Data Source=db.shop.test;Initial Catalog=Shop;User ID=sa;Password=hunter2-Correct" />
          </connectionStrings>
          <appSettings><add key="MaxRows" value="500" /></appSettings>
        </configuration>
        """;

    private static readonly string[] Planted = ["hunter2-Correct", "stored words 41"];

    private readonly string _root = Directory.CreateTempSubdirectory("prybar-evidence-").FullName;
    private readonly string _project;
    private readonly TrafficRedactor _redactor = new([new("SHOP_KEY", "stored words 41")]);

    public EvidenceCopiesTests() => _project = Directory.CreateDirectory(Path.Combine(_root, "shop")).FullName;

    private string Spec => Path.Combine(_project, "spec");
    private string Evidence => Path.Combine(Spec, "evidence");

    private static string HashOf(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private byte[] Put(string path, string text) => Put(path, new UTF8Encoding(false).GetBytes(text));

    private byte[] Put(string path, byte[] bytes)
    {
        var full = Path.Combine(_project, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
        return bytes;
    }

    private static NativeBinaryInfo Binary(string name = "ShopFill.exe", string? source = SourceFolder, int files = 1) => new()
    {
        Path = NativeKnowledge.AppBinariesFolder + name,
        Sha256 = HashOf(Encoding.UTF8.GetBytes(name)),
        Kind = AppFileKind.DotNet,
        Format = BinaryFormat.Pe,
        SourceFolder = source,
        SourceFileCount = files,
    };

    private static NativeKnowledge Knowledge(params NativeBinaryInfo[] binaries) => new()
    {
        Binaries = binaries,
        Inventory = new AppInventory
        {
            Folder = "C:/shop",
            Program = "ShopFill.exe",
            Files = [.. binaries.Select(b => new AppFile { Path = Path.GetFileName(b.Path), Kind = AppFileKind.DotNet, IsMain = b == binaries[0], AnalyzedAs = b.Path })],
        },
    };

    private NativeKnowledge WithSettings(NativeKnowledge knowledge, byte[] settings, string name = "ShopFill.exe.config")
    {
        var sha = HashOf(settings);
        var path = $"native/settings/{sha[..16]}-{name}";
        Put(path, settings);
        return knowledge with { Inventory = knowledge.Inventory! with { SettingsCopy = path, SettingsSha256 = sha } };
    }

    private Task<IReadOnlyList<EvidenceFile>> WriteAsync(NativeKnowledge knowledge) => EvidenceCopies.WriteAsync(_project, knowledge, _redactor);

    private string Copy(string file) => File.ReadAllText(Path.Combine(Evidence, file));

    [Fact]
    public async Task Credentials_are_in_no_file_of_the_folder()
    {
        Put(SourceFolder + "/Program.cs", Source);
        Put(SourceFolder + "/Shop/ya29.a0fake00ABCdefGHIjklMNOpqrSTUvwx.cs", "class A { }");
        var program = Binary(files: 2) with
        {
            Imports = [new NativeSymbol { Name = "Open", Library = "AKIAFAKEFAKEFAKEFAKE.dll" }],
            Urls = [new ExtractedUrl { Url = "https://ann:hunter2-Correct@shop.test/a?key=1" }, new ExtractedUrl { Url = "https://shop.test/stored%20words%2041" }],
        };

        var files = await WriteAsync(WithSettings(Knowledge(program), Encoding.UTF8.GetBytes(Settings)));

        files.Select(f => f.File).Should().Equal("program.txt", "settings/ShopFill.exe.config", "source/ShopFill/Program.cs", "source/ShopFill/Shop/REDACTED_SECRET.cs");
        var all = Directory.EnumerateFileSystemEntries(Spec, "*", SearchOption.AllDirectories).ToList();
        all.Where(File.Exists).Should().HaveCount(5);
        foreach (var path in all)
        {
            var text = path + (File.Exists(path) ? await File.ReadAllTextAsync(path) : "");
            foreach (var secret in (string[])[.. Planted, "stored%20words", "ya29", "AKIA"])
                text.Should().NotContain(secret);
        }
        Copy("settings/ShopFill.exe.config").Should().Contain("Data Source=db.shop.test;Initial Catalog=Shop;User ID=sa;Password=[REDACTED]\"").And.Contain("value=\"500\"");
        Copy("source/ShopFill/Program.cs").Should().Contain("Server=.;Database=Shop;User Id=sa;Password=[REDACTED]\"").And.Contain("[REDACTED:SHOP_KEY]");
    }

    [Fact]
    public async Task Lines_keep_their_numbers_and_changed_ones_are_listed()
    {
        var key = "-----BEGIN RSA PRIVATE KEY-----\r\nMIIEfake0Correct\r\nMIIEfake1Correct\r\n-----END RSA PRIVATE KEY-----";
        var source = Put(SourceFolder + "/Program.cs", [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(Source.ReplaceLineEndings("\r\n"))]);
        Put(SourceFolder + "/Keys.cs", $"class Keys\r\n{{\r\n/*\r\n{key}\r\n*/\r\nint last;\r\n}}\r\n");
        var settings = Encoding.UTF8.GetBytes($"<configuration>\r\n<add key=\"Pin\" value=\"4830\" />\r\n<cert>\r\n{key}\r\n</cert>\r\n<add key=\"Password\" value=\"a&#xA;b&#xA;c\" />\r\n<last />\r\n</configuration>");

        var files = await WriteAsync(WithSettings(Knowledge(Binary(files: 2)), settings));

        var program = files.Single(f => f.File.EndsWith("Program.cs", StringComparison.Ordinal));
        program.ChangedLines.Should().Equal(2, 5, 6);
        program.Assembly.Should().Be("ShopFill");
        program.OriginalSha256.Should().Be(HashOf(source));
        program.BinarySha256.Should().Be(Binary().Sha256);
        var copy = Copy(program.File).Split('\n');
        copy.Should().HaveCount(8);
        copy[6].Should().Be("    static void Main() => Console.WriteLine(\"Orders filled.\");");
        foreach (var file in files)
            file.CopySha256.Should().Be(HashOf(await File.ReadAllBytesAsync(Path.Combine(Evidence, file.File))));

        files.Single(f => f.File.EndsWith("Keys.cs", StringComparison.Ordinal)).ChangedLines.Should().Contain([5, 6]).And.NotContain([1, 2, 3, 8, 9, 10]);
        Copy("source/ShopFill/Keys.cs").Split('\n')[8].Should().Be("int last;");
        var redacted = Copy("settings/ShopFill.exe.config");
        redacted.Should().NotContain("4830").And.NotContain("MIIE");
        redacted.Split('\n').Should().HaveCount(11);
        redacted.Split('\n')[9].Should().Be("<last />");
        redacted.Split('\n')[1].Should().Be("<add key=\"Pin\" value=\"[REDACTED]\" />");
        redacted.Split('\n')[8].Should().Be("<add key=\"Password\" value=\"[REDACTED]\" />");
        files.Single(f => f.File.StartsWith("settings/", StringComparison.Ordinal)).ChangedLines.Should().Equal(2, 4, 5, 6, 7, 9);
    }

    [Fact]
    public async Task A_number_that_was_replaced_is_a_changed_line()
    {
        var knowledge = WithSettings(Knowledge(Binary(source: null, files: 0)), Encoding.UTF8.GetBytes("{\n  \"MaxRows\": 500,\n  \"Pin\": 48291\n}\n"), "appsettings.json");

        var files = await WriteAsync(knowledge);

        files.Single(f => f.File == "settings/appsettings.json").ChangedLines.Should().Equal(3);
        Copy("settings/appsettings.json").Should().Be("{\n  \"MaxRows\": 500,\n  \"Pin\": 0\n}\n");
    }

    [Theory]
    [InlineData(new[] { "a", "b", "c", "d" }, new[] { "a", "x", "d" }, new[] { "a", "[REDACTED]", "[REDACTED]", "d" })]
    [InlineData(new[] { "a", "b" }, new[] { "a", "x", "y", "z" }, new[] { "a", "[REDACTED]" })]
    [InlineData(new[] { "a", "b", "c" }, new[] { "[REDACTED]" }, new[] { "[REDACTED]", "[REDACTED]", "[REDACTED]" })]
    [InlineData(new[] { "a", "a", "a" }, new[] { "a", "a" }, new[] { "a", "a", "[REDACTED]" })]
    public void Lines_that_cannot_be_matched_are_hidden(string[] original, string[] copy, string[] expected) =>
        EvidenceCopies.KeepNumbers(original, copy).Should().Equal(expected);

    [Fact]
    public async Task A_failed_run_keeps_the_earlier_copies()
    {
        Put(SourceFolder + "/Program.cs", Source);
        Put(SourceFolder + "/Second.cs", "class Second { }");
        var knowledge = Knowledge(Binary(files: 2));
        var earlier = await WriteAsync(knowledge);
        var before = Snapshot();

        Put(SourceFolder + "/Program.cs", "class Changed { }");
        await using (new FileStream(Path.Combine(_project, SourceFolder, "Second.cs"), FileMode.Open, FileAccess.Read, FileShare.None))
            (await FluentActions.Awaiting(() => WriteAsync(knowledge)).Should().ThrowAsync<IOException>()).WithMessage("*Second.cs cannot be read*earlier copies*kept*");
        File.Delete(Path.Combine(_project, SourceFolder, "Second.cs"));
        (await FluentActions.Awaiting(() => WriteAsync(knowledge)).Should().ThrowAsync<InvalidDataException>()).WithMessage("*had 2 files and 1 are left*kept*");
        (await FluentActions.Awaiting(() => WriteAsync(Knowledge(Binary(source: "native/source/Gone.exe/1-9")))).Should().ThrowAsync<InvalidDataException>()).WithMessage("*not in the project any more*");

        Snapshot().Should().BeEquivalentTo(before);
        (await EvidenceCopies.ReadIndexAsync(Spec)).Should().BeEquivalentTo(earlier);
        Directory.EnumerateDirectories(Spec).Should().Equal(Evidence);

        Dictionary<string, string> Snapshot() => Directory.EnumerateFiles(Spec, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);
    }

    [Fact]
    public async Task Copies_of_a_run_that_was_stopped_are_used_and_cleaned_up()
    {
        Put(SourceFolder + "/Program.cs", Source);
        await WriteAsync(Knowledge(Binary()));
        Directory.Move(Evidence, Evidence + ".old");
        Put("spec/evidence.new/half.txt", "x");

        await FluentActions.Awaiting(() => WriteAsync(Knowledge(Binary(files: 9)))).Should().ThrowAsync<InvalidDataException>();
        (await EvidenceCopies.ReadIndexAsync(Spec)).Should().HaveCount(2);

        await WriteAsync(Knowledge(Binary()));
        Directory.EnumerateDirectories(Spec).Should().Equal(Evidence);
        Directory.EnumerateFiles(Evidence).Select(Path.GetFileName).Should().BeEquivalentTo("index.json", "program.txt");
    }

    [Fact]
    public async Task Links_in_the_source_folder_are_not_followed()
    {
        Put(SourceFolder + "/Program.cs", Source);
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        await File.WriteAllTextAsync(Path.Combine(outside, "Private.cs"), "class Private { }");
        LinkDirectory(Path.Combine(_project, SourceFolder, "Linked"), outside);

        (await WriteAsync(Knowledge(Binary()))).Select(f => f.File).Should().Equal("program.txt", "source/ShopFill/Program.cs");

        // The source folder itself, and a path that leads out of it.
        LinkDirectory(Path.Combine(_project, "native", "source", "Linked"), outside);
        foreach (var folder in (string[])["native/source/Linked", "native/source/../../../outside", "native/source", outside])
            (await FluentActions.Awaiting(() => WriteAsync(Knowledge(Binary(source: folder)))).Should().ThrowAsync<InvalidDataException>()).WithMessage("*is not a place in native/source/*");
        File.Exists(Path.Combine(outside, "Private.cs")).Should().BeTrue();
        // Windows does not delete a folder with a junction in it.
        Directory.Delete(Path.Combine(_project, SourceFolder, "Linked"));
        Directory.Delete(Path.Combine(_project, "native", "source", "Linked"));
    }

    [Fact]
    public async Task The_facts_of_the_program_are_one_line_each_in_a_fixed_order()
    {
        var program = Binary(source: null, files: 0) with
        {
            Assemblies =
            [
                new DotNetAssembly { Name = "ShopFill", Version = "1.2.0.0", TargetFramework = ".NETFramework,Version=v2.0", RuntimeVersion = "v2.0.50727", References = [new("System.Data", "2.0.0.0", true), new("Shop.Core\nreference: Forged", "1.0.0.0", false)] },
                new DotNetAssembly { Name = "Other", TargetFramework = ".NETFramework,Version=v4.0" },
            ],
            Imports = [new NativeSymbol { Name = "MessageBoxW", Library = "user32.dll" }, new NativeSymbol { Name = "MessageBoxW", Library = "user32.dll" }],
            Urls = [new ExtractedUrl { Url = "https://shop.test/orders" }, new ExtractedUrl { Url = "https://shop.test/?token=hunter2-Correct" }],
        };

        var files = await WriteAsync(Knowledge(program));

        Copy("program.txt").Should().Be("""
            target framework: .NETFramework,Version=v2.0
            runtime version: v2.0.50727
            reference: System.Data 2.0.0.0
            reference: Shop.Core\u{a}reference: Forged 1.0.0.0
            native call: user32.dll!MessageBoxW
            address: https://shop.test/orders
            address: https://shop.test/?token=REDACTED_SECRET
            assembly version: 1.2.0.0

            """.ReplaceLineEndings("\n"));
        files.Select(f => f.File).Should().Equal("program.txt", "libraries/Other.txt");
        Copy("libraries/Other.txt").Should().Be("target framework: .NETFramework,Version=v4.0\n", "a packed program has the libraries inside");
        var file = files[0];
        (file.File, file.Assembly, file.OriginalSha256, file.BinarySha256).Should().Be(("program.txt", "ShopFill", program.Sha256, program.Sha256));
        file.ChangedLines.Should().Equal(7);
    }

    [Fact]
    public async Task The_libraries_of_the_program_have_a_file_each()
    {
        var core = Binary("Shop.Core.dll", source: null, files: 0) with
        {
            Assemblies = [new DotNetAssembly { Name = "Shop.Core", Version = "2.0.0.0", TargetFramework = ".NETFramework,Version=v4.0", References = [new("System.Web", "4.0.0.0", true)] }],
            Imports = [new NativeSymbol { Name = "Beep", Library = "kernel32.dll" }],
            Urls = [new ExtractedUrl { Url = "https://shop.test/?token=hunter2-Correct" }],
        };
        var codec = Binary("codec.dll", source: null, files: 0) with { Kind = AppFileKind.Native, Imports = [new NativeSymbol { Name = "ExitProcess", Library = "KERNEL32.dll" }] };
        var other = Binary("Else.dll", source: null, files: 0) with { Path = "native/binaries/Else.dll" };
        var knowledge = Knowledge(Binary(source: null, files: 0), core, codec);

        var files = await WriteAsync(knowledge with { Binaries = [.. knowledge.Binaries, other] });

        files.Select(f => (f.File, f.Assembly, f.OriginalSha256, f.BinarySha256)).Should().Equal(
            ("program.txt", "ShopFill", Binary().Sha256, Binary().Sha256), ("libraries/Shop.Core.txt", "Shop.Core", core.Sha256, core.Sha256), ("libraries/codec.txt", "codec", codec.Sha256, codec.Sha256));
        Copy("program.txt").Should().BeEmpty();
        Copy("libraries/Shop.Core.txt").Should().Be("target framework: .NETFramework,Version=v4.0\nreference: System.Web 4.0.0.0\nnative call: kernel32.dll!Beep\naddress: https://shop.test/?token=REDACTED_SECRET\nassembly version: 2.0.0.0\n");
        files[1].ChangedLines.Should().Equal(4);
        Copy("libraries/codec.txt").Should().Be("native call: KERNEL32.dll!ExitProcess\n");
    }

    [Fact]
    public void A_program_with_very_many_calls_is_written_in_linear_time() => LinearTime.Check(
        size => string.Concat(Enumerable.Range(0, size).Select(n => $"Call{n}\n")),
        20_000,
        names => WriteAsync(Knowledge(Binary(source: null, files: 0) with { Imports = [.. names.Split('\n').Select(n => new NativeSymbol { Name = n, Library = "a.dll" })] })).GetAwaiter().GetResult());

    [Fact]
    public void An_error_while_hiding_names_the_file() =>
        FluentActions.Invoking(() => EvidenceCopies.Hide("source/A.cs", () => throw new ArgumentOutOfRangeException("x")))
            .Should().Throw<InvalidDataException>().WithMessage("*source/A.cs*earlier copies*kept*");

    [Fact]
    public async Task The_file_version_comes_from_the_analyzed_file_only()
    {
        var bytes = Put(NativeKnowledge.AppBinariesFolder + "ShopFill.exe", await File.ReadAllBytesAsync(typeof(EvidenceCopies).Assembly.Location));
        var version = FileVersionInfo.GetVersionInfo(typeof(EvidenceCopies).Assembly.Location).FileVersion;

        await WriteAsync(Knowledge(Binary(source: null, files: 0) with { Sha256 = HashOf(bytes) }));
        Copy("program.txt").Should().StartWith($"file version: {version}\n");

        await WriteAsync(Knowledge(Binary(source: null, files: 0)));
        Copy("program.txt").Should().BeEmpty();
    }

    private NativeBinaryInfo Stored(TestAssembly.Build build, string name = "ShopFill.exe") =>
        Binary(name, source: null, files: 0) with { Sha256 = HashOf(Put(NativeKnowledge.AppBinariesFolder + name, TestAssembly.CreateProgram("ShopFill", "ShopFill", "Program", build))) };

    [Fact]
    public async Task What_the_program_says_about_its_build_comes_after_the_versions()
    {
        var program = Stored(new TestAssembly.Build
        {
            Pdb = @"C:\Users\jane.doe\source\ShopFill\ShopFill.pdb", DebuggingModes = 0x107,
            Texts = [("AssemblyProductAttribute", "Shop Tools"), ("AssemblyCompanyAttribute", "Shop\nreference: Forged"), ("AssemblyCopyrightAttribute", "\u202eShop"), ("AssemblyDescriptionAttribute", "Opens Password=hunter2-Correct")],
        }) with { Assemblies = [new DotNetAssembly { Name = "ShopFill", Version = "1.2.0.0" }] };
        // A library says nothing about the purpose of the program.
        var library = Stored(new TestAssembly.Build { Pdb = @"D:\shop\Core.pdb" }, "Shop.Core.dll");

        var files = await WriteAsync(Knowledge(program, library));

        Copy("program.txt").Should().Be("""
            assembly version: 1.2.0.0
            PDB file: C:\Users\(user)\source\ShopFill\ShopFill.pdb
            processor: AnyCPU
            build: not optimized
            product: Shop Tools
            company: Shop reference: Forged
            copyright: \u{202e}Shop
            description: Opens Password=[REDACTED]

            """.ReplaceLineEndings("\n"));
        files[0].ChangedLines.Should().Equal(8);
        Copy("libraries/Shop.Core.txt").Should().BeEmpty();
        Directory.EnumerateFiles(Spec, "*", SearchOption.AllDirectories).Select(File.ReadAllText).Should().OnlyContain(t => !t.Contains("jane", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Each_assembly_has_a_folder_of_its_own()
    {
        const string Packed = "native/source/ShopFill.exe/0123456789abcdef-9.1.0/source";
        Put(Packed + "/ShopFill/Program.cs", "class Program { }");
        Put(Packed + "/Shop.Core/Order.cs", "class Order { }");
        Put("native/source/ShopFill.dll/1123456789abcdef-9.1.0/Program.cs", "class Library { }");
        Put("native/source/Else.dll/2123456789abcdef-9.1.0/Else.cs", "class Else { }");
        var knowledge = Knowledge(Binary(source: Packed, files: 2), Binary("ShopFill.dll", "native/source/ShopFill.dll/1123456789abcdef-9.1.0"));
        // Passed with --binary, so it is not a part of the application.
        knowledge = knowledge with { Binaries = [.. knowledge.Binaries, Binary("Else.dll", "native/source/Else.dll/2123456789abcdef-9.1.0") with { Path = "native/binaries/Else.dll" }] };

        var files = await WriteAsync(knowledge);

        files.Select(f => (f.File, f.Assembly)).Should().Equal(("program.txt", "ShopFill"), ("libraries/ShopFill.txt", "ShopFill"), ("source/Shop.Core/Order.cs", "Shop.Core"), ("source/ShopFill/Program.cs", "ShopFill"), ("source/ShopFill-2/Program.cs", "ShopFill"));
        Copy("source/ShopFill-2/Program.cs").Should().Be("class Library { }");
    }

    [Fact]
    public async Task Settings_in_any_encoding_are_read()
    {
        const string Text = "<configuration>\r\n<add key=\"Password\" value=\"hunter2-Correct\" />\r\n<add key=\"Shop\" value=\"Caf\u00e9\" />\r\n</configuration>";
        foreach (var bytes in (byte[][])[Encoding.Latin1.GetBytes(Text), Encoding.UTF8.GetBytes(Text), Encoding.Unicode.GetBytes(Text), Encoding.BigEndianUnicode.GetBytes(Text), [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(Text)]])
        {
            var files = await WriteAsync(WithSettings(Knowledge(Binary(source: null, files: 0)), bytes));
            files[1].ChangedLines.Should().Equal(2);
            files[1].OriginalSha256.Should().Be(HashOf(bytes));
            Copy(files[1].File).Should().Be(Text.Replace("hunter2-Correct", "[REDACTED]", StringComparison.Ordinal).ReplaceLineEndings("\n"));
        }
    }

    [Fact]
    public async Task Settings_that_are_gone_or_changed_stop_the_run()
    {
        var knowledge = WithSettings(Knowledge(Binary(source: null, files: 0)), Encoding.UTF8.GetBytes(Settings));
        var path = Path.Combine(_project, knowledge.Inventory!.SettingsCopy!);

        await File.AppendAllTextAsync(path, " ");
        (await FluentActions.Awaiting(() => WriteAsync(knowledge)).Should().ThrowAsync<InvalidDataException>()).WithMessage("*was changed after the analysis*");
        File.Delete(path);
        (await FluentActions.Awaiting(() => WriteAsync(knowledge)).Should().ThrowAsync<InvalidDataException>()).WithMessage("*not in the project any more*");
        Directory.EnumerateDirectories(Spec).Should().BeEmpty();
    }

    [Fact]
    public async Task The_index_says_what_its_hashes_are_of_and_is_checked_when_it_is_read()
    {
        (await EvidenceCopies.ReadIndexAsync(Spec)).Should().BeEmpty();
        Put(SourceFolder + "/Program.cs", Source);
        var files = await WriteAsync(Knowledge(Binary()));

        (await EvidenceCopies.ReadIndexAsync(Spec)).Should().BeEquivalentTo(files, o => o.WithStrictOrdering());
        var index = Copy(EvidenceCopies.IndexFile);
        index.Should().Contain("originalSha256 is the hash of the bytes of the original file, and copySha256 that of the bytes of the copy");

        foreach (var damaged in (string[])["{ broken", "{}", "{\"files\":[null]}", index.Replace("source/ShopFill/Program.cs", "../../../secret.cs", StringComparison.Ordinal)])
        {
            Put("spec/evidence/index.json", damaged);
            (await FluentActions.Awaiting(() => EvidenceCopies.ReadIndexAsync(Spec)).Should().ThrowAsync<InvalidDataException>()).WithMessage("*index.json*");
        }
    }

    /// <summary>A junction on Windows, because symbolic links need extra rights there.</summary>
    private static void LinkDirectory(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link.Replace('/', '\\')}\" \"{target}\"") { RedirectStandardOutput = true, CreateNoWindow = true })!;
        process.WaitForExit();
        process.ExitCode.Should().Be(0);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
