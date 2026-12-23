using System.Runtime.InteropServices;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Export.Tests;
using Prybar.Native.DotNet;

namespace Prybar.Native.Tests.DotNet;

public sealed class DotNetAnalyzerTests : IDisposable
{
    private const string Rel = "native/app-binaries/Shop.dll";
    private readonly string _dir = Directory.CreateTempSubdirectory("prybar-dotnet").FullName;

    public DotNetAnalyzerTests() => Directory.CreateDirectory(Path.Combine(_dir, "native", "app-binaries"));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>Gives this test assembly something to find.</summary>
    [DllImport("codec.dll", EntryPoint = "codec_open")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int OpenCodec();

    public static string Address => "https://metadata.vendor.com/v1/list";

    private string PutAssembly(string name = "Shop.dll")
    {
        _ = (Func<int>)OpenCodec;
        var path = Path.Combine(_dir, "native", "app-binaries", name);
        File.Copy(typeof(DotNetAnalyzerTests).Assembly.Location, path, overwrite: true);
        return path;
    }

    private async Task<DotNetOptions> OptionsAsync(FakeIlspy? ilspy) => new()
    {
        ProjectDirectory = _dir,
        Ilspy = ilspy is null ? null : (await IlspyTool.StartAsync(ilspy)).Tool,
    };

    private const string Source = """
        namespace Shop;
        class Client { void Go() { _http.GetFromJsonAsync<Item>($"/api/items/{id}"); } }
        """;

    [Fact]
    public async Task Reads_types_calls_and_source_and_does_not_decompile_twice()
    {
        var ilspy = new FakeIlspy { OnDecompile = (_, output) => { File.WriteAllText(Path.Combine(output, "Client.cs"), Source); File.WriteAllText(Path.Combine(output, "Shop.csproj"), "<Project/>"); } };
        var options = await OptionsAsync(ilspy);

        var info = await DotNetAnalyzer.AnalyzeAsync(PutAssembly(), Rel, options);

        info.Kind.Should().Be(AppFileKind.DotNet);
        info.Types.Should().Contain(t => t.Name == typeof(DotNetAnalyzerTests).FullName && t.Kind == "class");
        info.Imports.Should().Contain(i => i.Name == "codec_open" && i.Library == "codec.dll" && i.DeclaredBy == typeof(DotNetAnalyzerTests).FullName + ".OpenCodec");
        info.Urls.Should().Contain(u => u.Url == Address);
        info.Urls[0].Should().Match<ExtractedUrl>(u => u.HttpMethod == "GET" && u.Url.StartsWith("/api/items/") && u.SourceFile == "Client.cs" && u.LineNumber == 2);
        info.Unknowns.Should().BeEmpty();
        info.Evidence.Select(e => e.Kind).Should().Contain([EvidenceKind.Observation, EvidenceKind.Derivation, EvidenceKind.Inference]);
        Directory.EnumerateFiles(Path.Combine(_dir, info.SourceFolder!)).Select(Path.GetFileName).Should().Equal(["Client.cs"], "a project from a hostile file must not be built");
        ilspy.Runs.Should().HaveCount(2).And.OnlyContain(r => r[0] == "--disable-updatecheck");
        Directory.EnumerateFileSystemEntries(Path.Combine(_dir, "native", "work")).Should().BeEmpty();

        (await DotNetAnalyzer.AnalyzeAsync(PutAssembly(), Rel, options)).Should().BeEquivalentTo(info);
        ilspy.Runs.Should().HaveCount(2);

        ilspy.Result = new IlspyRunResult(70, "", "Boom at " + _dir + "\nat more");
        var again = await DotNetAnalyzer.AnalyzeAsync(PutAssembly(), Rel, options with { UseCache = false });
        again.SourceFolder.Should().Be(info.SourceFolder, "a failed run keeps the earlier source");
        again.Urls.Should().BeEquivalentTo(info.Urls);
        again.Limitations.Should().Contain(l => l.Contains("exit code 70: Boom")).And.NotContain(l => l.Contains(_dir), "stored text names no folder of this computer");
    }

    [Fact]
    public async Task Without_ilspy_the_facts_stay_and_the_gap_says_what_to_install()
    {
        var info = await DotNetAnalyzer.AnalyzeAsync(PutAssembly(), Rel, await OptionsAsync(null));

        info.Types.Should().NotBeEmpty();
        info.SourceFolder.Should().BeNull();
        info.Unknowns.Should().ContainSingle().Which.SuggestedAction.Should().Contain("dotnet tool install --global ilspycmd");
        info.Evidence.Should().Contain(e => e.Kind == EvidenceKind.Unknown && e.Provider == DotNetAnalyzer.IlspyProvider);
        AppFileAnalyzer.AnalyzerOf(info).Should().NotContain("ilspycmd");
    }

    [Fact]
    public async Task Cancelling_leaves_no_half_made_source()
    {
        using var cts = new CancellationTokenSource();
        var ilspy = new FakeIlspy { OnDecompile = (_, output) => { File.WriteAllText(Path.Combine(output, "A.cs"), "x"); cts.Cancel(); } };
        var options = await OptionsAsync(ilspy);

        await FluentActions.Awaiting(() => DotNetAnalyzer.AnalyzeAsync(PutAssembly(), Rel, options, cts.Token)).Should().ThrowAsync<OperationCanceledException>();

        Directory.Exists(Path.Combine(_dir, "native", "source")).Should().BeFalse();
    }

    [Fact]
    public async Task Damaged_assemblies_give_a_result_with_a_question()
    {
        var path = PutAssembly();
        var whole = await File.ReadAllBytesAsync(path);
        // The same made-up bytes each time.
        var seed = 7u;
        uint Next() => seed = (seed * 1664525) + 1013904223;
        for (var i = 0; i < 60; i++)
        {
            var damaged = i < 20 ? whole[..(whole.Length * i / 20)] : (byte[])whole.Clone();
            for (var n = 0; i >= 20 && n < 400; n++)
                damaged[(damaged.Length / 2) + (int)((Next() >> 4) % (damaged.Length / 2))] = (byte)(Next() >> 16);
            var facts = AssemblyFacts.Read(damaged);
            if (i < 10)
                facts.Damage.Should().NotBeNull();
        }
        await File.WriteAllBytesAsync(path, whole[..(whole.Length / 2)]);

        var info = await DotNetAnalyzer.AnalyzeAsync(path, Rel, await OptionsAsync(null));

        info.Unknowns.Should().Contain(u => u.Source == DotNetAnalyzer.MetadataProvider);
        info.Limitations.Should().Contain(l => l.Contains("damaged or protected"));
    }

    [Fact]
    public async Task A_single_file_program_is_unpacked_and_its_own_code_read()
    {
        var library = typeof(DotNetAnalyzerTests).Assembly.Location;
        var ilspy = new FakeIlspy
        {
            OnUnpack = output =>
            {
                File.Copy(library, Path.Combine(output, "Shop.dll"));
                File.Copy(library, Path.Combine(output, "System.Extra.dll"));
                File.WriteAllText(Path.Combine(output, "native.dll"), "no code");
                File.WriteAllText(Path.Combine(output, "Shop.runtimeconfig.json"), "{}");
            },
            OnDecompile = (_, output) => File.WriteAllText(Path.Combine(output, "Client.cs"), Source),
        };
        var native = new NativeBinaryInfo { Path = "native/app-binaries/shop.exe", Sha256 = new string('a', 64), Format = BinaryFormat.Pe, Limitations = ["old"], Imports = [new NativeSymbol { Name = "k" }] };
        var options = await OptionsAsync(ilspy);

        var info = await DotNetAnalyzer.AddBundleAsync(Path.Combine(_dir, native.Path), native, options);

        info.Kind.Should().Be(AppFileKind.Native);
        info.Types.Should().NotBeEmpty();
        info.Imports[0].Name.Should().Be("k");
        info.Urls.Should().Contain(u => u.HttpMethod == "GET" && u.SourceFile == "Shop/Client.cs");
        info.Limitations.Should().StartWith("old").And.Contain(l => l.StartsWith("2 of the 3 libraries packed inside were not read"));
        ilspy.Runs.Should().HaveCount(3);
        (await DotNetAnalyzer.AddBundleAsync(Path.Combine(_dir, native.Path), native, options)).Should().BeEquivalentTo(info);
        ilspy.Runs.Should().HaveCount(3, "the second run uses the stored source");
    }

    [Theory]
    [InlineData("9.1.0.7988", true, false)]
    [InlineData("8.2.0", false, true)]
    [InlineData("10.0.0-preview1", true, true)]
    public async Task Version_decides_what_can_be_done(string version, bool canUnpack, bool hasNote)
    {
        var (tool, _) = await IlspyTool.StartAsync(new FakeIlspy { Result = new IlspyRunResult(0, $"ilspycmd: {version}\n", "") });

        tool!.CanUnpack.Should().Be(canUnpack);
        (tool.UntestedVersionNote is not null).Should().Be(hasNote);
    }

    [Fact]
    public async Task A_program_without_a_version_is_refused()
    {
        var runner = new FakeIlspy { Result = new IlspyRunResult(0, "hello ../../x", "") };
        (await IlspyTool.StartAsync(runner)).Should().Match<(IlspyTool? Tool, string? Error)>(r => r.Tool == null && r.Error!.Contains("did not state its version"));
        (await new IlspyToolProvider(() => runner, _ => null).CheckAsync()).Should().Match<ToolHealth>(h => !h.Available && h.Message!.Contains("does not run"));
        (await new IlspyToolProvider(() => null, _ => null).CheckAsync()).Message.Should().Contain("dotnet tool install");
        (await new IlspyToolProvider(() => new FakeIlspy(), _ => null).CheckAsync()).Should().Match<ToolHealth>(h => h.Available && h.Version == "9.1.0.1" && h.Message == null);
    }

    [Fact]
    public void Calls_are_found_with_their_method()
    {
        const string Code = """
            client.PostAsJsonAsync("api/login", x);
            new HttpRequestMessage(HttpMethod.Delete, "https://a.vendor.com/x");
            [Get("/users/{id}")]
            cache.Get("key");
            Log("https://b.vendor.com/y");
            """;

        CSharpHttpExtractor.Extract(Code, "a.cs").Where(u => u.HttpMethod is not null).Select(u => $"{u.HttpMethod} {u.Url} {u.LineNumber}")
            .Should().Equal("POST api/login 1", "DELETE https://a.vendor.com/x 2", "GET /users/{id} 3");
        CSharpHttpExtractor.Extract(Code, "a.cs").Should().Contain(u => u.Url == "https://b.vendor.com/y" && u.HttpMethod == null);
    }

    [Theory]
    [InlineData(".Get(\"/")]
    [InlineData(".GetAsync<")]
    [InlineData("HttpMethod.Get, \"\\\\")]
    [InlineData("\"http://")]
    [InlineData("[Get(\"")]
    [InlineData(".Get(\"/a\");")]
    public void Time_grows_with_the_length_of_a_line(string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        LinearTime.Check(part, text => _ = CSharpHttpExtractor.Extract(text, "a.cs").ToList());
    }
}

/// <summary>Stands for ilspycmd: answers the version, and fills the output folder with what a test says.</summary>
internal sealed class FakeIlspy : IIlspyRunner
{
    public string ExecutablePath => "ilspycmd";
    public List<IReadOnlyList<string>> Runs { get; } = [];
    public Action<string, string>? OnDecompile { get; init; }
    public Action<string>? OnUnpack { get; init; }
    public IlspyRunResult? Result { get; set; }

    public Task<IlspyRunResult> RunAsync(IReadOnlyList<string> arguments, string? outputDirectory, TimeSpan timeout, CancellationToken ct = default)
    {
        Runs.Add(arguments);
        if (Result is not null)
            return Task.FromResult(Result);
        if (arguments.Contains("--version"))
            return Task.FromResult(new IlspyRunResult(0, "ilspycmd: 9.1.0.1\nICSharpCode.Decompiler: 9.1.0.1\n", ""));
        if (arguments.Contains("-d"))
            OnUnpack?.Invoke(outputDirectory!);
        else
            OnDecompile?.Invoke(arguments[^1], outputDirectory!);
        return Task.FromResult(new IlspyRunResult(0, "", ""));
    }
}
