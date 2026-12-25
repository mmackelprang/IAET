using FluentAssertions;
using Prybar.Cli.Commands;
using Prybar.Core.Models;
using Prybar.Native;
using Microsoft.Extensions.DependencyInjection;
using System.CommandLine;

namespace Prybar.Cli.Tests;

public class NativeAndDoctorCommandTests
{
    private static ServiceProvider Services() => new ServiceCollection().BuildServiceProvider();

    [Fact]
    public void Native_command_exposes_analyze_search_and_function()
    {
        var cmd = NativeCommand.Create(Services());

        cmd.Name.Should().Be("native");
        cmd.Subcommands.Select(c => c.Name).Should().BeEquivalentTo("analyze", "search", "function");
        cmd.Subcommands.Single(c => c.Name == "analyze").Options.Select(o => o.Name)
            .Should().Contain(["--project", "--binary", "--ghidra-path", "--no-ghidra", "--decompile", "--max-functions", "--no-cache", "--language", "--ghidra-timeout", "--engine", "--zword-path", "--zword-timeout"]);
        cmd.Subcommands.Single(c => c.Name == "function").Options.Select(o => o.Name).Should().Contain(["--zword-path", "--zword-timeout"]);
    }

    [Fact]
    public void Doctor_command_has_json_option()
    {
        var cmd = DoctorCommand.Create(Services());

        cmd.Name.Should().Be("doctor");
        cmd.Options.Select(o => o.Name).Should().Contain("--json");
    }

    [Fact]
    public async Task Doctor_checks_always_include_dotnet_and_run_registered_providers()
    {
        var services = new ServiceCollection();
        services.AddSingleton<Prybar.Core.Abstractions.IToolProvider>(new FakeProvider());
        var results = await DoctorCommand.RunChecksAsync(services.BuildServiceProvider());

        results.Should().Contain(r => r.Name == "dotnet" && r.Available);
        results.Should().Contain(r => r.Name == "fake-engine" && !r.Available && r.Message == "install it");
    }

    [Fact]
    public void Search_matches_across_symbols_jni_urls_and_functions()
    {
        var binaries = new List<NativeBinaryInfo>
        {
            new()
            {
                Path = "native/libbridge.so",
                Sha256 = "x",
                Format = BinaryFormat.Elf,
                Exports = [new NativeSymbol { Name = "Java_com_app_Radio_setFrequency" }],
                Imports = [new NativeSymbol { Name = "SSL_write" }],
                JniBindings = [new JniBinding { Symbol = "Java_com_app_Radio_setFrequency", JavaClass = "com.app.Radio", JavaMethod = "setFrequency" }],
                Urls = [new ExtractedUrl { Url = "https://api.vendor.com/frequency" }],
                Functions = [new NativeFunction { Name = "encode_frequency", EntryAddress = "0x1000", ReferencedStrings = ["FREQ=%d"] }],
            },
        };

        var hits = NativeCommand.Search(binaries, "frequency", (_, text) => text).ToList();

        hits.Select(h => h.Kind).Should().BeEquivalentTo("export", "jni", "url", "function");
        NativeCommand.Search(binaries, "FREQ=", (_, text) => text).Should().ContainSingle(h => h.Kind == "string");
        NativeCommand.Search(binaries, "ssl", (_, text) => text).Should().ContainSingle(h => h.Kind == "import");
    }

    [Fact]
    public void Analyze_prints_origin_counts()
    {
        static IEnumerable<NativeFunction> Functions(int count, CodeOrigin origin) =>
            Enumerable.Range(0, count).Select(i => new NativeFunction { Name = $"f{i}", EntryAddress = $"0x{i:x}", Origin = origin });

        List<NativeFunction> known = [.. Functions(9, CodeOrigin.Own), .. Functions(80, CodeOrigin.Library), .. Functions(31, CodeOrigin.Unknown)];
        List<NativeFunction> never = [.. Functions(120, CodeOrigin.Unknown)];
        List<NativeFunction> unknown = [.. Functions(4, CodeOrigin.Unknown).Select(f => f with { Signature = "undefined f(void)" })];

        NativeCommand.DescribeFunctionCount([known]).Should().Be("Functions:   120 (9 own, 80 library, 31 unknown)");
        NativeCommand.DescribeFunctionCount([never]).Should().Be("Functions:   120", "nothing tells where they are from, as in older knowledge and with zword");
        NativeCommand.DescribeFunctionCount([unknown]).Should().Be("Functions:   4 (0 own, 0 library, 4 unknown)", "Ghidra looked and could not tell");
        NativeCommand.DescribeFunctionCount([known, never, []]).Should().Be("Functions:   240 (9 own, 80 library, 31 unknown)" + Environment.NewLine
            + "               120 more are in files for which nothing says whose code it is, such as those that zword read");
        NativeCommand.DescribeFunctionCount([[.. Functions(2, CodeOrigin.Own), .. Functions(3, CodeOrigin.Unknown).Select(f => f with { IsThunk = f.Name != "f0" })]])
            .Should().Be("Functions:   5 (2 own, 0 library, 3 unknown)" + Environment.NewLine + "               2 of the unknown ones are stubs, which only jump to another function");
        NativeCommand.DescribeFunctionCount([]).Should().Be("Functions:   0");
    }

    [Theory]
    [InlineData("ghidra", DebugFileState.Used, null, "debug file: Shop\\u{1b}.pdb, used for names, types and source files")]
    [InlineData("zword", DebugFileState.NotUsed, null, "debug file: Shop\\u{1b}.pdb was found, but only Ghidra can use it (--engine ghidra)")]
    [InlineData("zword", DebugFileState.NotUsed, "The debug file Shop.pdb made Ghidra fail and was not used.", null)]
    [InlineData("zword", DebugFileState.NotUsed, "Ghidra run failed: exit code 1", "debug file: Shop\\u{1b}.pdb was found, but Ghidra failed, and only Ghidra can use it")]
    [InlineData("ghidra", DebugFileState.NotFound, null, null)]
    [InlineData("ghidra", DebugFileState.Refused, null, null)]
    [InlineData("ghidra", DebugFileState.NotRecorded, null, null)]
    public void Analyze_names_a_debug_file_unless_a_limitation_does(string engine, DebugFileState state, string? limitation, string? expected) =>
        NativeCommand.DescribeDebugFile(new NativeBinaryInfo
        {
            Path = "shop.exe",
            Sha256 = "x",
            Format = BinaryFormat.Pe,
            Providers = [engine],
            Functions = [new NativeFunction { Name = "f", EntryAddress = "0x1" }],
            DebugFile = new DebugFileInfo("Shop\u001b.pdb", state, null),
            Limitations = limitation is null ? [] : [limitation],
        }).Should().Be(expected);

    [Fact]
    public void Search_finds_the_full_name_of_a_function()
    {
        var binary = new NativeBinaryInfo
        {
            Path = "shop.exe",
            Sha256 = "x",
            Format = BinaryFormat.Pe,
            Functions = [new NativeFunction { Name = "apply", FullName = "Shop::Orders::apply", EntryAddress = "0x1000", ReferencedStrings = ["order %d"] }],
        };

        NativeCommand.Search([binary], "orders", (_, text) => text).Should().Equal(("shop.exe", "function", "Shop::Orders::apply @ 0x1000"));
        NativeCommand.Search([binary], "order %d", (_, text) => text).Should().Equal(("shop.exe", "string", "\"order %d\" in Shop::Orders::apply"));
    }

    [Fact]
    public async Task MergeUnknowns_appends_new_and_keeps_existing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "prybar-unknowns-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "unknowns.json");
        try
        {
            var first = await NativeCommand.MergeUnknownsAsync(path,
            [
                new ResidualUnknown { Id = "a", Question = "A?", Source = "test" },
                new ResidualUnknown { Id = "b", Question = "B?", Source = "test" },
            ], [], [], CancellationToken.None);
            var second = await NativeCommand.MergeUnknownsAsync(path,
            [
                new ResidualUnknown { Id = "b", Question = "B again?", Source = "test" },
                new ResidualUnknown { Id = "c", Question = "C?", Source = "test" },
            ], [], [], CancellationToken.None);

            first.Added.Should().Be(2);
            second.Added.Should().Be(1);
            var json = await File.ReadAllTextAsync(path);
            json.Should().Contain("\"open\": 3");
            json.Should().Contain("\"question\": \"B?\"").And.NotContain("B again?");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task MergeUnknowns_resolves_analyzer_unknowns_for_reanalyzed_binaries_only()
    {
        var dir = Path.Combine(Path.GetTempPath(), "prybar-unknowns-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "unknowns.json");
        try
        {
            await NativeCommand.MergeUnknownsAsync(path,
            [
                new ResidualUnknown { Id = "ghidra-missing-libcore.so", Question = "?", Source = "ghidra" },
                new ResidualUnknown { Id = "ghidra-missing-libother.so", Question = "?", Source = "ghidra" },
                new ResidualUnknown { Id = "human-question-libcore.so", Question = "?", Source = "lead-investigator" },
            ], ["libcore.so", "libother.so"], [], CancellationToken.None);

            // Second run without any engine (--engine none): the question is still open.
            await NativeCommand.MergeUnknownsAsync(path, [], ["libcore.so"], [], CancellationToken.None);
            (await File.ReadAllTextAsync(path)).Should().Contain("\"open\": 3");

            // Third run: zword recovered functions in libcore.so; libother.so not re-analyzed.
            await NativeCommand.MergeUnknownsAsync(path, [], ["libcore.so"], ["libcore.so"], CancellationToken.None);

            var json = await File.ReadAllTextAsync(path);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var byId = doc.RootElement.GetProperty("unknowns").EnumerateArray()
                .ToDictionary(u => u.GetProperty("id").GetString()!, u => u.GetProperty("status").GetString());

            byId["ghidra-missing-libcore.so"].Should().Be("resolved");
            byId["ghidra-missing-libother.so"].Should().Be("open");
            byId["human-question-libcore.so"].Should().Be("open", "only analyzer-raised unknowns auto-resolve");
            doc.RootElement.GetProperty("open").GetInt32().Should().Be(2);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task MergeUnknowns_keeps_a_question_for_each_file_with_the_same_name()
    {
        var dir = Path.Combine(Path.GetTempPath(), "prybar-unknowns-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "unknowns.json");
        const string one = "native/binaries/a/radio.dll", two = "native/binaries/b/radio.dll";
        ResidualUnknown Failed(string file) => new() { Id = "zword-failed-radio.dll", Question = "?", Source = "zword", Context = file };
        try
        {
            var first = await NativeCommand.MergeUnknownsAsync(path, [Failed(one), Failed(two)], [one, two], [], CancellationToken.None);
            var again = await NativeCommand.MergeUnknownsAsync(path, [Failed(two), Failed(one)], [one, two], [], CancellationToken.None);
            await NativeCommand.MergeUnknownsAsync(path, [Failed(two)], [one, two], [one], CancellationToken.None);

            first.Added.Should().Be(2);
            again.Added.Should().Be(0);
            using var doc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
            doc.RootElement.GetProperty("unknowns").EnumerateArray()
                .Where(u => u.GetProperty("status").GetString() == "open")
                .Select(u => u.GetProperty("context").GetString()).Should().Equal(two);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task MergeUnknowns_reopens_what_it_resolved_itself_but_not_what_a_person_closed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "prybar-unknowns-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "unknowns.json");
        const string radio = "native/binaries/radio.dll";
        ResidualUnknown Missing(string file, string action) => new()
        {
            Id = "zword-missing-" + file, Question = "?", Source = "zword", Context = "native/binaries/" + file, SuggestedAction = action,
        };
        try
        {
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(path, """
                {"unknowns":[
                  {"id":"zword-missing-old.dll","question":"?","source":"zword","context":"native/binaries/old.dll","status":"resolved"},
                  {"id":"zword-missing-skip.dll","question":"?","source":"zword","context":"native/binaries/skip.dll","status":"wontFix"}]}
                """);
            await NativeCommand.MergeUnknownsAsync(path, [Missing("radio.dll", "first")], [radio], [], CancellationToken.None);
            await NativeCommand.MergeUnknownsAsync(path, [], [radio], [radio], CancellationToken.None);
            (await File.ReadAllTextAsync(path)).Should().Contain("\"open\": 0").And.Contain("\"resolvedBy\": \"analyzer\"");

            var again = await NativeCommand.MergeUnknownsAsync(path,
                [Missing("radio.dll", "second"), Missing("old.dll", "x"), Missing("skip.dll", "x")], [radio], [], CancellationToken.None);

            again.Should().Be(new NativeCommand.UnknownsMerge(Added: 0, Reopened: 1, KeptClosed: 2));
            var json = await File.ReadAllTextAsync(path);
            json.Should().Contain("\"open\": 1").And.Contain("\"suggestedAction\": \"second\"").And.NotContain("\"analyzer\"");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("native/binaries/x-rtlsdr.dll")]
    [InlineData("apk/lib/rtlsdr.dll")]
    [InlineData(null)]
    public async Task MergeUnknowns_does_not_resolve_another_file_with_a_similar_name(string? context)
    {
        var dir = Path.Combine(Path.GetTempPath(), "prybar-unknowns-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "unknowns.json");
        const string analyzed = "native/binaries/rtlsdr.dll";
        try
        {
            await NativeCommand.MergeUnknownsAsync(path,
                [new ResidualUnknown { Id = "zword-missing-x-rtlsdr.dll", Question = "?", Source = "zword", Context = context }], [], [], CancellationToken.None);
            await NativeCommand.MergeUnknownsAsync(path, [], [analyzed], [analyzed], CancellationToken.None);

            (await File.ReadAllTextAsync(path)).Should().Contain("\"open\": 1");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("analyze --project p --zword-timeout 99999999", "--zword-timeout must be from 1 to 10080")]
    [InlineData("analyze --project p --zword-timeout 0", "--zword-timeout must be from 1 to 10080")]
    [InlineData("analyze --project p --ghidra-timeout -5", "--ghidra-timeout must be from 1 to 10080")]
    [InlineData("function --project p --name f --zword-timeout 0", "--zword-timeout must be from 1 to 10080")]
    [InlineData("search --project p --query q --limit 0", "--limit must be 1 or more")]
    [InlineData("analyze --project p --engine 0", "--engine must be auto, zword, ghidra or none")]
    [InlineData("analyze --project p --engine ZWORD --zword-timeout 60", null)]
    [InlineData("analyze --project p", null)]
    public void Option_values_are_checked(string arguments, string? expected)
    {
        using var services = Services();

        var errors = NativeCommand.Create(services).Parse(arguments).Errors.Select(e => e.Message).ToList();

        if (expected is null)
            errors.Should().BeEmpty();
        else
            errors.Should().ContainSingle().Which.Should().Contain(expected);
    }

    [Fact]
    public void Search_finds_libraries_and_names_what_was_not_searched()
    {
        var truncated = new NativeBinaryInfo
        {
            Path = "a.dll", Sha256 = "x", Format = BinaryFormat.Pe, NeededLibraries = ["libusb-1.0.dll"], FunctionTotal = 6352,
            Functions = [new NativeFunction { Name = "f", EntryAddress = "0x1" }], Limitations = ["Import table incomplete: page 2"],
        };
        var noEngine = truncated with { Path = "b.dll", Functions = [], FunctionTotal = null, Limitations = ["Pe import and export tables were not read (this needs zword), so empty lists do not mean there are none."] };
        var full = truncated with { FunctionTotal = 1, Limitations = [] };

        NativeCommand.Search([truncated], "LIBUSB", (_, text) => text).Should().Equal(("a.dll", "library", "libusb-1.0.dll"));
        NativeCommand.SearchGaps(truncated).Should().HaveCount(2).And.Contain(g => g.Contains("only 1 of 6352")).And.Contain(g => g.Contains("page 2"));
        NativeCommand.SearchGaps(noEngine).Should().HaveCount(2).And.Contain(g => g.Contains("no functions are stored")).And.Contain(g => g.Contains("not read"));
        NativeCommand.SearchGaps(full).Should().BeEmpty();
    }

    [Fact]
    public void Engine_line_names_the_engine_for_32_bit_programs()
    {
        var folder = Directory.CreateTempSubdirectory("prybar-engine-line-").FullName;
        try
        {
            string zword = Path.Combine(folder, "zword.exe"), ghidra = Path.Combine(folder, "analyzeHeadless");
            File.WriteAllText(zword, string.Empty);
            File.WriteAllText(ghidra, string.Empty);
            var both = new NativeAnalysisOptions { ZwordPath = zword, GhidraPath = ghidra };

            Line(both).Should().StartWith($"Engine: zword ({zword}); for 32-bit Windows programs Ghidra ({ghidra})").And.Contain("Ghidra options apply only to 32-bit Windows programs");
            Line(both with { Engine = NativeEngine.Zword }).Should().StartWith($"Engine: zword ({zword})").And.NotContain("32-bit");
            Line(both with { UseGhidra = false }).Should().NotContain("32-bit");
            var missing = Path.Combine(folder, "missing");
            Line(both with { GhidraPath = missing }).Should().StartWith($"Engine: zword ({zword})").And.Contain($"Ghidra was not found at '{missing}'").And.NotContain("apply only");
            Line(both with { ZwordPath = null, Engine = NativeEngine.Ghidra }).Should().Be($"Engine: Ghidra ({ghidra})");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        static string Line(NativeAnalysisOptions options) => NativeCommand.DescribeSelection(options, NativeEngineSelection.Select(options));
    }

    [Fact]
    public void Only_an_engine_asked_for_by_name_can_fail_the_command()
    {
        var info = new NativeBinaryInfo { Path = "a.dll", Sha256 = "x", Format = BinaryFormat.Pe, Providers = ["zword"] };

        NativeCommand.EngineFailed(NativeEngine.Zword, info).Should().BeTrue();
        NativeCommand.EngineFailed(NativeEngine.Ghidra, info).Should().BeTrue();
        NativeCommand.EngineFailed(NativeEngine.Auto, info).Should().BeFalse();
        NativeCommand.EngineFailed(NativeEngine.None, info).Should().BeFalse();
        NativeCommand.EngineFailed(NativeEngine.Zword, info with { Functions = [new NativeFunction { Name = "f", EntryAddress = "0x1" }] }).Should().BeFalse();
    }

    [Fact]
    public void MergeBinaries_replaces_reanalyzed_paths_and_keeps_the_rest()
    {
        NativeBinaryInfo Make(string path, int strings) => new() { Path = path, Sha256 = "x", Format = BinaryFormat.Elf, StringCount = strings };

        var merged = NativeCommand.MergeBinaries(
            [Make("apk/lib/arm64-v8a/libcore.so", 10), Make("apk/lib/arm64-v8a/libui.so", 5)],
            [Make("apk/lib/arm64-v8a/libcore.so", 99), Make("native/binaries/firmware.bin", 1)]);

        merged.Select(b => b.Path).Should().Equal("apk/lib/arm64-v8a/libcore.so", "apk/lib/arm64-v8a/libui.so", "native/binaries/firmware.bin");
        merged.Single(b => b.Path.EndsWith("libcore.so", StringComparison.Ordinal)).StringCount.Should().Be(99);
    }

    [Fact]
    public void UniqueDestinationName_disambiguates_same_file_names()
    {
        var a = new FileInfo(Path.Combine(Path.GetTempPath(), "arm64", "libcore.so"));
        var b = new FileInfo(Path.Combine(Path.GetTempPath(), "x86", "libcore.so"));

        NativeCommand.UniqueDestinationName(a, []).Should().Be("libcore.so");
        NativeCommand.UniqueDestinationName(b, ["libcore.so"]).Should().Be("x86_libcore.so");
        NativeCommand.UniqueDestinationName(b, ["libcore.so", "x86_libcore.so"]).Should().Be("libcore_2.so");
    }

    [Fact]
    public void JniDiagram_renders_classes_libraries_and_edges()
    {
        var mmd = NativeCommand.BuildJniDiagram("demo",
        [
            ("libbridge.so", new JniBinding { Symbol = "s1", JavaClass = "com.app.Radio", JavaMethod = "setFrequency" }),
            ("libbridge.so", new JniBinding { Symbol = "s2", JavaClass = "com.app.Radio", JavaMethod = "getStatus" }),
        ]);

        mmd.Should().Contain("graph LR");
        mmd.Should().Contain("J0[\"com.app.Radio\"]");
        mmd.Should().Contain("N0[(\"libbridge.so\")]");
        mmd.Should().Contain("J0 -->|setFrequency| N0").And.Contain("J0 -->|getStatus| N0");
    }

    private sealed class FakeProvider : Prybar.Core.Abstractions.IToolProvider
    {
        public string Name => "fake-engine";
        public IReadOnlyList<string> Capabilities { get; } = ["nothing"];
        public Task<ToolHealth> CheckAsync(CancellationToken ct = default) =>
            Task.FromResult(new ToolHealth { Name = Name, Capabilities = Capabilities, Available = false, Message = "install it" });
    }
}
