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

    private Task<int> ExportAsync(string command, params string[] args) =>
        ExportCommand.Create(_services).Parse([command, "--project", "demo", .. args]).InvokeAsync();

    [Fact]
    public async Task Native_only_project_gets_a_prompt_and_a_report()
    {
        await CreateProjectAsync();
        (await ExportAsync("native-report")).Should().Be(1, "there is no knowledge yet");
        Put("main", Elf("a", type: 2));
        await RunNativeAsync("analyze", "--app", App);

        (await ExportAsync("smart-client-prompt")).Should().Be(0);
        (await ExportAsync("native-report")).Should().Be(0);

        var prompt = await File.ReadAllTextAsync(Path.Combine(Project, "output", "client-prompt.md"));
        prompt.Should().Contain("client for this native application").And.Contain("## Native Code Findings").And.Contain("P/Invoke");
        (await File.ReadAllTextAsync(Path.Combine(Project, "output", "native-report.md"))).Should().Contain("# Demo: what its files show");
    }

    [Fact]
    public async Task Prompt_of_a_web_and_ble_project_is_unchanged()
    {
        await CreateProjectAsync();
        var knowledge = Path.Combine(Project, "knowledge");
        await File.WriteAllTextAsync(Path.Combine(knowledge, "endpoints.json"), """{"endpoints":[{"sig":"GET /a"}]}""" + "\n");
        await File.WriteAllTextAsync(Path.Combine(knowledge, "dependencies.json"), "{}" + "\n");
        await File.WriteAllTextAsync(Path.Combine(knowledge, "protocols.json"), """{"p":1}""" + "\n");
        await File.WriteAllTextAsync(Path.Combine(knowledge, "bluetooth.json"), """{"services":["180A"]}""" + "\n");
        await File.WriteAllTextAsync(Path.Combine(knowledge, "protocol-summary.md"), "# sum" + "\n");
        await File.WriteAllTextAsync(Path.Combine(Project, "output", "api.yaml"), "openapi: 3.1.0" + "\n");

        (await ExportAsync("smart-client-prompt")).Should().Be(0);

        var prompt = await File.ReadAllTextAsync(Path.Combine(Project, "output", "client-prompt.md"));
        prompt.ReplaceLineEndings("\n").Should().Be(HybridPrompt.ReplaceLineEndings("\n") + "\n");
    }

    /// <summary>What the command wrote for this project before it knew about native code.</summary>
    private const string HybridPrompt = """
            # Client Generation Request — Demo

            Generate a complete, production-ready **C#** client for this hybrid (REST API + BLE).

            ## BLE Protocol

            ```json
            {"services":["180A"]}

            ```

            ## BLE Protocol Summary

            # sum


            ## API Endpoints

            ```json
            {"endpoints":[{"sig":"GET /a"}]}

            ```

            ## OpenAPI Specification

            ```yaml
            openapi: 3.1.0

            ```

            ## Auth Chains & Dependencies

            ```json
            {}

            ```

            ## Streaming Protocols

            ```json
            {"p":1}

            ```

            ## Client Requirements

            - Language: **C#**
            - Async/await for all operations
            - Strongly-typed methods for every discovered command/endpoint
            - Event-driven architecture with typed callbacks for all response/notification types
            - BLE connection lifecycle: scan, connect, discover services, enable notifications, handshake
            - Thread-safe BLE command queue (writes must be serialized)
            - Reconnection logic with exponential backoff
            - Configurable base URL and authentication (API key, OAuth, cookies)
            - Retry logic with exponential backoff
            - Typed request/response models for all endpoints
            - Proper error handling with typed exceptions
            - XML doc comments / docstrings on all public members
            - Follow idiomatic patterns for the target language

            Generate the complete client code now.
            """;
}
