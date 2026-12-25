using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Native.Tests.Elf;

namespace Prybar.Native.Tests;

public sealed class AppInventoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "prybar-app-" + Guid.NewGuid().ToString("N"));

    public AppInventoryTests() => Directory.CreateDirectory(Root);

    private string Root => Path.Combine(_dir, "app");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>The headers of a PE file and nothing else.</summary>
    internal static byte[] Pe(bool dll = false, bool cli = false, ushort subsystem = 3, bool pe32 = false, int headerAt = 0x80, int directoryCount = 16, int length = 0)
    {
        var image = new byte[Math.Max(length, headerAt + 24 + 240 + (cli ? 40 + 80 : 0))];
        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(0x3C), headerAt);
        var pe = image.AsSpan(headerAt);
        "PE\0\0"u8.CopyTo(pe);
        BinaryPrimitives.WriteUInt16LittleEndian(pe[4..], pe32 ? (ushort)0x14C : (ushort)0x8664);
        BinaryPrimitives.WriteUInt16LittleEndian(pe[20..], pe32 ? (ushort)224 : (ushort)240);
        BinaryPrimitives.WriteUInt16LittleEndian(pe[22..], (ushort)(dll ? 0x2022 : 0x0022));
        var optional = pe[24..];
        BinaryPrimitives.WriteUInt16LittleEndian(optional, pe32 ? (ushort)0x10B : (ushort)0x20B);
        BinaryPrimitives.WriteUInt16LittleEndian(optional[68..], subsystem);
        var directories = pe32 ? 96 : 112;
        BinaryPrimitives.WriteInt32LittleEndian(optional[(directories - 4)..], directoryCount);
        if (cli)
        {
            BinaryPrimitives.WriteInt32LittleEndian(optional[(directories + 112)..], 0x2008);
            BinaryPrimitives.WriteInt32LittleEndian(optional[(directories + 116)..], 72);
            // One section at 0x2000 that holds the CLI header, which starts with its own length.
            BinaryPrimitives.WriteUInt16LittleEndian(pe[6..], 1);
            var section = optional[(pe32 ? 224 : 240)..];
            BinaryPrimitives.WriteInt32LittleEndian(section[12..], 0x2000);
            BinaryPrimitives.WriteInt32LittleEndian(section[16..], 80);
            BinaryPrimitives.WriteInt32LittleEndian(section[20..], headerAt + 24 + (pe32 ? 224 : 240) + 40);
            section[48] = 72;
        }
        return image;
    }

    private void Put(string path, byte[] content)
    {
        var full = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
    }

    private static AppFileClassification Classify(byte[] content, string name = "file.bin")
    {
        using var stream = new MemoryStream(content);
        return AppFileClassifier.Classify(stream, name);
    }

    [Theory]
    [InlineData(false, 3, "console program")]
    [InlineData(false, 2, "window program")]
    [InlineData(false, 1, "driver")]
    [InlineData(true, 2, "library")]
    public void Pe_role_comes_from_the_header(bool dll, ushort subsystem, string role)
    {
        var found = Classify(Pe(dll, subsystem: subsystem));

        found.Kind.Should().Be(AppFileKind.Native);
        found.Role.Should().Be(role);
        found.Detection!.Architecture.Should().Be("x86_64");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pe_with_a_cli_header_is_dotnet(bool pe32)
    {
        Classify(Pe(cli: true, pe32: pe32)).Should().Match<AppFileClassification>(c => c.Kind == AppFileKind.DotNet && c.Reason == null);
        var damaged = Pe(cli: true, pe32: pe32);
        damaged[pe32 ? ^88 : ^72] = 0;
        Classify(damaged).Reason.Should().Be(AppFileClassifier.DamagedReason, "there is no CLI header at the address");
        Classify(Pe(cli: true, pe32: pe32)[..^40]).Reason.Should().Be(AppFileClassifier.DamagedReason, "the CLI header is cut off");
        Classify(Pe(cli: true, pe32: pe32, directoryCount: 10)).Kind.Should().Be(AppFileKind.Native, "the directory is outside the declared count");
    }

    [Fact]
    public void This_test_assembly_is_dotnet()
    {
        using var stream = File.OpenRead(typeof(AppInventoryTests).Assembly.Location);
        AppFileClassifier.Classify(stream, "x").Kind.Should().Be(AppFileKind.DotNet);

        File.Copy(typeof(AppInventoryTests).Assembly.Location, Path.Combine(Root, "copy.bin"));
        AppInventoryScanner.Scan(Root, null).Single().StatedAs.Should().Contain("Prybar.Native.Tests");
    }

    [Fact]
    public void Pe_header_far_into_the_file_is_found()
    {
        Classify(Pe(cli: true, headerAt: 100_000)).Kind.Should().Be(AppFileKind.DotNet);
    }

    [Fact]
    public void Every_truncation_of_a_header_is_survived()
    {
        var elf = ElfTestImage.Build([new("f", Defined: true, IsFunction: true)], []);
        foreach (var image in new[] { Pe(cli: true), elf, [0xCF, 0xFA, 0xED, 0xFE, .. new byte[40]], [0xCA, 0xFE, 0xBA, 0xBE, 0, 0, 0, 2, .. new byte[40]] })
        {
            for (var length = 0; length < Math.Min(image.Length, 420); length++)
            {
                var act = () => Classify(image[..length]);
                act.Should().NotThrow();
            }
        }
        Classify(Pe()[..300]).Reason.Should().Be(AppFileClassifier.DamagedReason);
        Classify(Pe()[..70]).Should().Match<AppFileClassification>(c => c.Kind == AppFileKind.Other && c.Reason == AppFileClassifier.NoPeHeaderReason);
    }

    [Fact]
    public void Header_offsets_beyond_the_file_are_not_followed()
    {
        var pe = Pe();
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x3C), uint.MaxValue);
        Classify(pe).Kind.Should().Be(AppFileKind.Other);

        var elf = ElfTestImage.Build([], []);
        elf.AsSpan(32, 8).Fill(0xFF);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(54), 56);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(56), ushort.MaxValue);
        Classify(elf).Kind.Should().Be(AppFileKind.Native);
    }

    private static readonly byte[] Asar = [4, 0, 0, 0, 20, 0, 0, 0, 16, 0, 0, 0, 12, 0, 0, 0, .. Encoding.ASCII.GetBytes("{\"files\":{}}")];

    private static byte[] Jar(string manifest)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(archive.CreateEntry("META-INF/MANIFEST.MF").Open());
            writer.Write(manifest);
        }
        return stream.ToArray();
    }

    [Fact]
    public void Java_archives_and_scripts_are_named()
    {
        Classify(Jar("Manifest-Version: 1.0\r\nMain-Class: a.B\r\n"), "a.jar").Should().Match<AppFileClassification>(c => c.Kind == AppFileKind.Java && c.Role == AppFileClassifier.JavaProgramRole);
        Classify(Jar("Manifest-Version: 1.0\n"), "a.jar").Should().Match<AppFileClassification>(c => c.Kind == AppFileKind.Java && c.Role == "Java library");
        Classify(Jar(string.Empty), "a.zip").Kind.Should().Be(AppFileKind.Other);
        Classify([(byte)'P', (byte)'K', 3, 4, 1, 2, 3], "damaged.jar").Role.Should().Be("Java library");
        Classify("@echo off"u8.ToArray(), "run.BAT").Role.Should().Be(AppFileClassifier.ScriptRole);
        Classify("#!/bin/sh"u8.ToArray(), "run").Kind.Should().Be(AppFileKind.Script);
        Classify([0xFF, 0xFE, .. Encoding.Unicode.GetBytes("Write-Host")], "run.ps1").Kind.Should().Be(AppFileKind.Script);
        Classify([0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("MsgBox 1")], "run.vbs").Kind.Should().Be(AppFileKind.Script);
        Classify([0xFF, 0xFE, 1, 0], "data.bin").Kind.Should().Be(AppFileKind.Other);
        Classify([1, 0, 2], "data.sh").Kind.Should().Be(AppFileKind.Other);
    }

    [Fact]
    public void Entry_point_of_a_java_application_is_its_start_script()
    {
        Put("bin/tool.bat", "@echo off"u8.ToArray());
        Put("bin/tool", "#!/bin/sh"u8.ToArray());
        Put("lib/tool-all.jar", Jar("Main-Class: a.B\n"));
        Put("lib/native.dll", Pe(dll: true));
        Put("uninstall.sh", "#!/bin/sh"u8.ToArray());

        var files = AppInventoryScanner.Scan(Root, null);
        files.Where(f => f.IsMain).Select(f => f.Path).Should().BeEquivalentTo("bin/tool.bat", "bin/tool");

        foreach (var script in new[] { "bin/tool.bat", "bin/tool", "uninstall.sh" })
            File.Delete(Path.Combine(Root, script));
        AppInventoryScanner.Scan(Root, null).Single(f => f.IsMain).Path.Should().Be("lib/tool-all.jar");

        Put("tool.exe", Pe());
        AppInventoryScanner.Scan(Root, null).Single(f => f.IsMain).Path.Should().Be("tool.exe", "a program is a better guess");
    }

    [Theory]
    [InlineData("jre/bin/java.exe", "jre/bin/keytool.exe")]
    [InlineData("jre/bin/java", "jre/lib/jspawnhelper.exe")]
    [InlineData("bin/java.exe", "bin/javaw.exe")]
    public void Programs_of_a_bundled_java_runtime_are_not_the_main_program(string java, string other)
    {
        Put(java, Pe());
        Put(other, Pe());
        AppInventoryScanner.Scan(Root, null).Where(f => f.IsMain).Should().NotBeEmpty("a Java runtime alone has programs of its own");

        Put("bin/tool.bat", "@echo off"u8.ToArray());
        Put("lib/tool.jar", Jar("Main-Class: a.B\n"));
        AppInventoryScanner.Scan(Root, null).Single(f => f.IsMain).Path.Should().Be("bin/tool.bat");

        Put("bin/tool.exe", Pe());
        AppInventoryScanner.Scan(Root, null).Single(f => f.IsMain).Path.Should().Be("bin/tool.exe");
    }

    [Fact]
    public void Dotnet_program_is_the_one_with_a_runtime_configuration()
    {
        Put("Tool.exe", Pe());
        Put("Tool.dll", Pe(cli: true));
        Put("Tool.runtimeconfig.json", "{}"u8.ToArray());
        Put("Big.Library.dll", Pe(cli: true, length: 50_000));

        AppInventoryScanner.Scan(Root, null).Where(f => f.IsMain).Select(f => f.Path).Should().BeEquivalentTo("Tool.exe", "Tool.dll");

        Put("Other.exe", Pe(length: 90_000));
        AppInventoryScanner.Scan(Root, null).First(f => f.IsMain).Path.Should().StartWith("Tool.");
    }

    [WindowsFact]
    public void Names_that_windows_changes_are_listed_as_they_are()
    {
        string[] names = ["nul", "trailing.", "space ", "sub\\nul"];
        Directory.CreateDirectory(Path.Combine(Root, "sub"));
        foreach (var name in names)
            File.WriteAllBytes(@"\\?\" + Path.Combine(Root, name), Pe());

        var files = AppInventoryScanner.Scan(Root, null);

        foreach (var name in names)
            File.Delete(@"\\?\" + Path.Combine(Root, name));
        files.Select(f => f.Path).Should().BeEquivalentTo("nul", "trailing.", "space ", "sub/nul");
        files.Where(f => f.Path is "trailing." or "space ").Should().OnlyContain(f => f.NotAnalyzedReason!.Contains("ends with a dot or space"));
    }

    [Fact]
    public void Other_formats_are_told_apart()
    {
        Classify(Asar, "renamed.dat").Kind.Should().Be(AppFileKind.ElectronArchive);
        Classify("not an archive"u8.ToArray(), "app.asar").Kind.Should().Be(AppFileKind.Other, "the name does not matter");
        Classify([0xCA, 0xFE, 0xBA, 0xBE, 0, 0, 0, 61, .. new byte[40]]).Reason.Should().Be(AppFileClassifier.JavaReason);
        Classify([0xCA, 0xFE, 0xBA, 0xBE, 0, 0, 0, 2, .. new byte[40]]).Kind.Should().Be(AppFileKind.Native);
        Classify("MZ is also how a text can start"u8.ToArray(), "notes.exe").Kind.Should().Be(AppFileKind.Other);
        Classify("text"u8.ToArray(), "fake.dll").Reason.Should().Be(AppFileClassifier.NotCodeReason);
    }

    [Theory]
    [InlineData("NE", AppFileClassifier.Program16BitReason)]
    [InlineData("LE", AppFileClassifier.Program16BitReason)]
    [InlineData("LX", AppFileClassifier.Program16BitReason)]
    [InlineData("??", AppFileClassifier.NoPeHeaderReason)]
    public void Old_program_formats_are_not_called_damaged(string signature, string reason)
    {
        var image = Pe();
        Encoding.ASCII.GetBytes(signature).CopyTo(image, 0x80);

        Classify(image).Should().Match<AppFileClassification>(c => c.Kind == AppFileKind.Other && c.Reason == reason);
    }

    [Theory]
    [InlineData(500, 700, true)]
    [InlineData(500, 0, false)]
    [InlineData(500, long.MaxValue, false)]
    [InlineData((1 << 20) - 10, 700, true)]
    public void A_dotnet_single_file_program_is_recognized(int markerAt, long place, bool expected)
    {
        var image = Pe(length: 3 << 20);
        BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(markerAt - 8), place);
        AppFileClassifier.DotNetHostMarker.CopyTo(image, markerAt);
        Put("app.exe", image);

        AppInventoryScanner.Scan(Root, null).Single().IsDotNetBundle.Should().Be(expected);
    }

    [Fact]
    public void An_unpacked_electron_application_is_recognized()
    {
        Put("resources/app/package.json", "{}"u8.ToArray());
        AppInventoryScanner.Build(Root, 25, AppInventoryScanner.Scan(Root, null)).UnpackedElectronApp.Should().BeNull("other programs can have such a folder");

        Put("chrome_100_percent.pak", "x"u8.ToArray());
        AppInventoryScanner.Build(Root, 25, AppInventoryScanner.Scan(Root, null)).UnpackedElectronApp.Should().Be("resources/app");
    }

    [WindowsFact]
    public void A_file_with_a_device_name_does_not_end_the_scan()
    {
        Put("a.exe", Pe());
        string[] names = ["nul", "con", "aux.txt", "COM1.dll"];
        foreach (var name in names)
            File.WriteAllBytes(@"\\?\" + Path.Combine(Root, name), Pe());

        var files = AppInventoryScanner.Scan(Root, null);

        foreach (var name in names)
            File.Delete(@"\\?\" + Path.Combine(Root, name));
        files.Should().HaveCount(5);
        files.Where(f => f.Path != "a.exe").Should().OnlyContain(f => f.Kind == AppFileKind.Unreadable && f.NotAnalyzedReason!.Contains("device"));
    }

    [WindowsTheory]
    [InlineData("C:\\", "C:\\a\\b", true)]
    [InlineData("C:\\", "D:\\a", false)]
    [InlineData("C:\\app", "C:\\app", true)]
    [InlineData("C:\\app", "C:\\app2", false)]
    [InlineData("C:\\app", "C:\\app\\..hidden", true)]
    [InlineData("C:\\app", "C:\\", false)]
    public void Inside_is_right_for_drive_roots(string folder, string path, bool expected)
    {
        AppInventoryScanner.IsInside(folder, path).Should().Be(expected);
    }

    [Fact]
    public void Scan_puts_main_programs_first_and_gives_every_other_file_a_reason()
    {
        Put("bin/tool.exe", Pe());
        Put("unins000.exe", Pe());
        Put("small.dat", Pe(length: 1000));
        Put("App.exe", Pe(subsystem: 2, length: 5000));
        Put("vcruntime140.dll", Pe(dll: true));
        Put("core.dll", Pe(dll: true));
        Put("Managed.dll", Pe(dll: true, cli: true));
        Put("resources/app.asar", Asar);
        Put("readme.txt", "hello"u8.ToArray());
        Put("empty.dll", []);

        var files = AppInventoryScanner.Scan(Root, null);

        files.Where(f => f.IsMain).Select(f => f.Path).Should().Equal(["App.exe", "small.dat"], "the content decides, not the extension");
        files.Where(f => f.Kind == AppFileKind.Native).Select(f => f.Path)
            .Should().Equal("App.exe", "small.dat", "unins000.exe", "bin/tool.exe", "core.dll", "vcruntime140.dll");
        files.Where(f => !AppInventoryScanner.CanBeAnalyzed(f.Kind)).Should().OnlyContain(f => f.NotAnalyzedReason != null);
        files.Single(f => f.Path == "empty.dll").NotAnalyzedReason.Should().Be(AppFileClassifier.EmptyReason);
        files.Should().HaveCount(10);
        files.Should().OnlyContain(f => f.StatedAs == null, "none of these files has version information");
    }

    [Fact]
    public void An_only_program_is_main_even_with_a_helper_name()
    {
        Put("deep/er/setup.exe", Pe());
        Put("lib.dll", Pe(dll: true));

        AppInventoryScanner.Scan(Root, null).Single(f => f.IsMain).Path.Should().Be("deep/er/setup.exe");
    }

    [Fact]
    public void Select_stops_at_the_limit_and_keeps_same_named_files_apart()
    {
        Put("main.exe", Pe());
        Put("codec.dll", Pe(dll: true));
        Put("a/codec.dll", Pe(dll: true));
        Put("a_codec.dll", Pe(dll: true));
        Put("b/CODEC.dll", Pe(dll: true));

        var (all, everything) = AppInventoryScanner.Select(AppInventoryScanner.Scan(Root, null), 25);
        everything.Should().HaveCount(5);
        everything.Select(s => s.CopyName.ToUpperInvariant()).Should().OnlyHaveUniqueItems();
        all.Should().OnlyContain(f => f.NotAnalyzedReason == null);

        var (files, selected) = AppInventoryScanner.Select(AppInventoryScanner.Scan(Root, null), 2);
        selected.Select(s => s.File.Path).Should().Equal("main.exe", "a_codec.dll");
        files.Count(f => f.NotAnalyzedReason?.Contains("limit of 2", StringComparison.Ordinal) == true).Should().Be(3);
    }

    [Fact]
    public void The_limit_counts_each_kind_and_takes_framework_files_last()
    {
        Put("main.exe", Pe());
        Put("Microsoft.Data.dll", Pe(dll: true, cli: true));
        Put("Shop.dll", Pe(dll: true, cli: true));
        Put("de/Shop.resources.dll", Pe(dll: true, cli: true));
        Put("resources/app.asar", Asar);
        Put("demo.apk", Jar("x"));

        var (files, selected) = AppInventoryScanner.Select(AppInventoryScanner.Scan(Root, null), 1);

        selected.Select(s => s.File.Path).Should().BeEquivalentTo("main.exe", "Shop.dll", "resources/app.asar");
        files.Count(f => f.NotAnalyzedReason?.StartsWith(AppInventoryScanner.OverLimit, StringComparison.Ordinal) == true).Should().Be(2);
        files.Single(f => f.Path == "demo.apk").Should().Match<AppFile>(f => f.Kind == AppFileKind.Android && f.NotAnalyzedReason == AppFileClassifier.AndroidReason);
    }

    [Fact]
    public void Build_counts_all_files_when_there_are_too_many_to_list()
    {
        var files = Enumerable.Range(0, AppInventoryScanner.MaxListedFiles + 50)
            .Select(i => new AppFile { Path = $"f{i}", Kind = AppFileKind.Other, NotAnalyzedReason = AppFileClassifier.NotCodeReason })
            .ToList();

        var inventory = AppInventoryScanner.Build(Root, 25, files);

        inventory.Files.Should().HaveCount(AppInventoryScanner.MaxListedFiles);
        inventory.FilesNotListed.Should().Be(50);
        inventory.NotAnalyzed[AppFileClassifier.NotCodeReason].Should().Be(files.Count);
        inventory.TotalFiles.Should().Be(files.Count);
    }

    [Fact]
    public void Links_are_listed_but_not_followed()
    {
        var outside = Path.Combine(_dir, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "secret.exe"), Pe());
        Put("real/a.exe", Pe());
        LinkDirectory(Path.Combine(Root, "out"), outside);
        LinkDirectory(Path.Combine(Root, "loop"), Root);
        LinkDirectory(Path.Combine(Root, "sibling"), Path.Combine(Root, "real"));

        var files = AppInventoryScanner.Scan(Root, null);

        // A recursive delete cannot remove a junction to the folder being deleted.
        foreach (var link in new[] { "out", "loop", "sibling" })
            Directory.Delete(Path.Combine(Root, link));
        files.Select(f => f.Path).Should().BeEquivalentTo("real/a.exe", "out", "loop", "sibling");
        files.Single(f => f.Path == "out").NotAnalyzedReason.Should().Contain("outside");
        files.Single(f => f.Path == "loop").NotAnalyzedReason.Should().Contain("in this folder");
    }

    [WindowsFact]
    public void A_locked_file_is_listed_and_the_rest_still_read()
    {
        Put("a.exe", Pe());
        Put("locked.dll", Pe(dll: true));
        using var hold = new FileStream(Path.Combine(Root, "locked.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var files = AppInventoryScanner.Scan(Root, null);

        files.Single(f => f.Path == "locked.dll").Should().Match<AppFile>(f => f.Kind == AppFileKind.Unreadable && f.NotAnalyzedReason!.Contains("in use"));
        files.Single(f => f.Path == "a.exe").Kind.Should().Be(AppFileKind.Native);
    }

    [Fact]
    public void Own_project_data_is_skipped()
    {
        Put("a.exe", Pe());
        Put(".prybar-projects/demo/native/binaries/a.exe", Pe());
        Put(".iaet-projects/demo/native/binaries/a.exe", Pe());

        var files = AppInventoryScanner.Scan(Root, Path.Combine(Root, ".prybar-projects"));

        files.Select(f => f.Path).Should().BeEquivalentTo("a.exe", ".prybar-projects", ".iaet-projects");
    }

    [Fact]
    public async Task Knowledge_loads_in_inventory_order_and_reports_unreadable_files()
    {
        (await NativeKnowledge.LoadAsync(_dir)).Should().BeNull();

        await File.WriteAllTextAsync(Path.Combine(_dir, NativeKnowledge.BinariesFile),
            """{"binaries":[{"path":"n/a.dll","sha256":"1","format":"pe"},{"path":"n/z.exe","sha256":"2","format":"pe"},{"path":"other.so","sha256":"3","format":"elf"}]}""");
        await File.WriteAllTextAsync(Path.Combine(_dir, NativeKnowledge.InventoryFile),
            """{"folder":"C:/x","kindCounts":{"native":2},"files":[{"path":"z.exe","kind":"native","isMain":true,"analyzedAs":"n/z.exe"},{"path":"sub/a.dll","kind":"native","analyzedAs":"n/a.dll"}]}""");
        await File.WriteAllTextAsync(Path.Combine(_dir, NativeKnowledge.UnknownsFile), "{ broken");

        var knowledge = await NativeKnowledge.LoadAsync(_dir);

        knowledge!.Binaries.Select(knowledge.DisplayName).Should().Equal("z.exe", "sub/a.dll", "other.so");
        knowledge.Inventory!.KindCounts[AppFileKind.Native].Should().Be(2);
        knowledge.Problems.Should().ContainSingle().Which.Should().Contain("unknowns.json");
    }

    /// <summary>A junction on Windows, because symbolic links need extra rights there.</summary>
    private static void LinkDirectory(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { RedirectStandardOutput = true, CreateNoWindow = true })!;
        process.WaitForExit();
        process.ExitCode.Should().Be(0);
    }

    [Fact]
    public void Tools_that_come_along_are_not_main_programs()
    {
        Put("AudioConverter.exe", Pe());
        Put("ffmpeg64.exe", Pe(length: 90_000));
        Put("ffmpeg.exe", Pe(length: 90_000));
        Put("7zFM.exe", Pe());

        AppInventoryScanner.Scan(Root, null).Where(f => f.IsMain).Select(f => f.Path).Should().BeEquivalentTo("AudioConverter.exe", "7zFM.exe");

        File.Delete(Path.Combine(Root, "AudioConverter.exe"));
        File.Delete(Path.Combine(Root, "7zFM.exe"));
        AppInventoryScanner.Scan(Root, null).Count(f => f.IsMain).Should().Be(2, "here the tools are the application");
    }

    [Fact]
    public void A_damaged_archive_is_told_from_other_files()
    {
        Classify([1, 2, 3, 4], "app.asar").Reason.Should().Be(AppFileClassifier.DamagedArchiveReason);
        Classify([1, 2, 3, 4], "app.dat").Reason.Should().Be(AppFileClassifier.NotCodeReason);
    }
}
