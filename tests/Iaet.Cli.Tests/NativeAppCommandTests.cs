using System.Text;
using FluentAssertions;
using Iaet.Cli.Commands;
using Iaet.Core.Models;
using Iaet.Native;
using Iaet.Projects;
using Microsoft.Extensions.DependencyInjection;

namespace Iaet.Cli.Tests;

/// <summary>Runs <c>native</c> and <c>export</c> commands on synthetic files, without a decompiler.</summary>
public sealed class NativeAppCommandTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "iaet-appcmd-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;

    public NativeAppCommandTests()
    {
        Directory.CreateDirectory(App);
        _services = new ServiceCollection().AddIaetProjects(Path.Combine(_dir, "projects")).BuildServiceProvider();
    }

    private string App => Path.Combine(_dir, "app");
    private string Project => Path.Combine(_dir, "projects", "demo");

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private void Put(string path, byte[] content)
    {
        var full = Path.Combine(App, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
    }

    /// <summary>An ELF header without sections, followed by a text that sets files apart.</summary>
    private static byte[] Elf(string text, byte type = 3)
    {
        var image = new byte[64 + text.Length + 1];
        byte[] start = [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1];
        start.CopyTo(image, 0);
        image[16] = type;
        image[18] = 0x3E;
        Encoding.ASCII.GetBytes(text).CopyTo(image, 64);
        return image;
    }

    private Task<ProjectConfig> CreateProjectAsync() => new ProjectStore(Path.Combine(_dir, "projects")).CreateAsync(new ProjectConfig
    {
        Name = "demo",
        DisplayName = "Demo",
        TargetType = TargetType.Desktop,
        EntryPoints = [new EntryPoint { Url = "file://demo", Label = "Main" }],
    });

    private Task<int> RunNativeAsync(params string[] args) =>
        NativeCommand.Create(_services).Parse([.. args, "--project", "demo", "--engine", "none"]).InvokeAsync();

    [Fact]
    public async Task App_analysis_keeps_same_named_files_apart_and_lists_the_rest()
    {
        await CreateProjectAsync();
        Put("main", Elf("https://main.vendor.com/a", type: 2));
        Put("codec.so", Elf("https://one.vendor.com/a"));
        Put("plugins/codec.so", Elf("https://two.vendor.com/a"));
        Put("notes.txt", "text"u8.ToArray());
        File.SetAttributes(Path.Combine(App, "codec.so"), FileAttributes.ReadOnly);

        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);
        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0, "a second run replaces the copies");
        File.SetAttributes(Path.Combine(App, "codec.so"), FileAttributes.Normal);

        var knowledge = (await NativeKnowledge.LoadAsync(Path.Combine(Project, "knowledge")))!;
        knowledge.Binaries.Should().HaveCount(3);
        knowledge.Binaries.ToDictionary(knowledge.DisplayName, b => b.Urls.Single().Url).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["main"] = "https://main.vendor.com/a",
            ["codec.so"] = "https://one.vendor.com/a",
            ["plugins/codec.so"] = "https://two.vendor.com/a",
        });
        knowledge.Inventory!.Files.Single(f => f.Path == "notes.txt").NotAnalyzedReason.Should().Be(AppFileClassifier.NotCodeReason);
        knowledge.Inventory.Files.Should().OnlyContain(f => (f.AnalyzedAs == null) != (f.NotAnalyzedReason == null));
    }

    [Fact]
    public async Task App_with_nothing_native_still_records_the_inventory()
    {
        await CreateProjectAsync();
        Put("resources/app.asar", "x"u8.ToArray());

        (await RunNativeAsync("analyze", "--app", App)).Should().Be(0);

        File.Exists(Path.Combine(Project, "knowledge", NativeKnowledge.BinariesFile)).Should().BeFalse();
        var knowledge = (await NativeKnowledge.LoadAsync(Path.Combine(Project, "knowledge")))!;
        knowledge.Inventory!.KindCounts.Should().ContainKey(AppFileKind.ElectronArchive);
    }

    [Fact]
    public async Task App_limit_is_recorded()
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));
        Put("lib.so", Elf("b"));

        (await RunNativeAsync("analyze", "--app", App, "--max-files", "1")).Should().Be(0);

        var inventory = (await NativeKnowledge.LoadAsync(Path.Combine(Project, "knowledge")))!.Inventory!;
        inventory.MaxFiles.Should().Be(1);
        inventory.Files.Single(f => f.AnalyzedAs is not null).Path.Should().Be("main");
        inventory.Files.Single(f => f.Path == "lib.so").NotAnalyzedReason.Should().Contain("limit of 1");
    }

    [Fact]
    public async Task App_and_binary_together_or_a_missing_folder_is_an_error()
    {
        await CreateProjectAsync();
        Put("main", Elf("a", type: 2));

        (await RunNativeAsync("analyze", "--app", App, "--binary", Path.Combine(App, "main"))).Should().Be(1);
        (await RunNativeAsync("analyze", "--app", Path.Combine(_dir, "missing"))).Should().Be(1);
    }
}
