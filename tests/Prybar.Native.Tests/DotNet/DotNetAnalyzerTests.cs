using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Native.DotNet;
using Prybar.Tests.Probes;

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
        using System.Net.Http;
        class Client { HttpClient _http; void Go() { _http.GetFromJsonAsync<Item>($"/api/items/{id}"); } }
        """;

    [Fact]
    public async Task Reads_types_calls_and_source_and_does_not_decompile_twice()
    {
        var ilspy = new FakeIlspy { OnDecompile = (_, output) => { File.WriteAllText(Path.Combine(output, "Client.cs"), Source); } };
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
                File.Copy(typeof(System.Text.Json.JsonDocument).Assembly.Location, Path.Combine(output, "System.Text.Json.dll"));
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
        info.Limitations.Should().StartWith("old").And.Contain(l => l.StartsWith("1 files packed inside were not read, because they are parts of .NET")).And.Contain(l => l.Contains("not read (native code or damaged): native.dll"));
        info.UnreadLibraries.Should().Equal("native.dll");
        ilspy.Runs.Should().HaveCount(3);
        (await DotNetAnalyzer.AddBundleAsync(Path.Combine(_dir, native.Path), native, options)).Should().BeEquivalentTo(info, o => o.Excluding(i => i.Unknowns));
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
    public void Calls_are_found_with_their_method_and_say_what_is_filled_in()
    {
        const string Code = """
            using System.Net.Http;
            private readonly HttpClient _http;
            void Go(HttpClient client) {
            client.PostAsJsonAsync("api/login", x);
            new HttpRequestMessage(HttpMethod.Delete, "https://a.vendor.com/x");
            this._http.GetStringAsync("/users/" + id + "/orders");
            _http.PutAsync($"/a/{id}/{names["x"]}/{n:D3}?q={{1}}", null);
            _http.GetAsync("status");
            Log("https://b.vendor.com/y or later");
            Log($"https://c.vendor.com/{names["x"]}/z");
            """;

        var found = CSharpHttpExtractor.Extract(Code, "a.cs").ToList();

        found.Where(u => u.HttpMethod is not null).Select(u => $"{u.HttpMethod} {u.Url} {u.LineNumber}").Should().Equal(
            "POST api/login 4", "DELETE https://a.vendor.com/x 5", "GET /users/{…}/orders 6", "PUT /a/{id}/{…}/{…}?q={1} 7", "GET status 8");
        found.Where(u => u.HttpMethod is null).Select(u => u.Url).Should().Equal("https://a.vendor.com/x", "https://b.vendor.com/y", "https://c.vendor.com/{…}/z");
    }

    [Fact]
    public void Methods_of_other_classes_are_no_http_calls()
    {
        const string Code = """
            using System.IO;
            using System.Net.Http;
            HttpClient shared = x;
            Cache shared = y;
            XNamespace.Get("http://schemas.vendor.com/ns");
            File.Delete("/tmp/shop/lock");
            Directory.Delete("cache/images", recursive: true);
            cache.Get("image/png");
            cache.GetString("Strings/Title");
            shared.GetAsync("both/kinds");
            cache.GetAsync("/cache/key");
            other.shared.GetAsync("a/b");
            [Get("/no/refit")]
            [HttpGet("no/server")]
            """;

        CSharpHttpExtractor.Extract(Code, "a.cs").Select(u => (u.HttpMethod, u.Url, u.Confidence)).Should().Equal(
            (null, "http://schemas.vendor.com/ns", ConfidenceLevel.High));
        CSharpHttpExtractor.Extract("HttpClient c;\nc.GetAsync(\"a/b\");", "a.cs").Should().BeEmpty("this is another class with the name");
        CSharpHttpExtractor.Extract("using Refit;\n[Get(\"/items/{id}\")]", "a.cs").Should().ContainSingle().Which.HttpMethod.Should().Be("GET");
        CSharpHttpExtractor.Extract("using Microsoft.AspNetCore.Mvc;\n[HttpPost(\"items\")]", "a.cs").Should().ContainSingle().Which.HttpMethod.Should().Be("POST");
    }

    [Fact]
    public void A_long_address_or_line_is_not_cut_inside_a_credential()
    {
        const string Key = "AKIAIOSFODNN7EXAMPLE";
        var call = CSharpHttpExtractor.Extract($"Log(\"https://a.vendor.com/{new string('a', 1960)}?key={Key}{Key}\");", "a.cs").Single();
        call.Url.Should().EndWith("?{…end-not-read}");

        for (var before = 100; before < 160; before++)
            CSharpHttpExtractor.Extract($"{new string('x', before)} Log(\"{Key}\", \"https://a.vendor.com/b\");", "a.cs").Single().Context.Should().Match(c => c.Contains(Key) || !c.Contains("AKIA"));
    }

    [Fact]
    public async Task A_resource_with_the_name_of_a_source_file_is_no_source()
    {
        var ilspy = new FakeIlspy
        {
            OnDecompile = (_, output) =>
            {
                File.WriteAllText(Path.Combine(output, "Client.cs"), Source);
                File.WriteAllText(Path.Combine(output, "Fake.cs"), "\"https://invented.vendor.com/x\"");
                File.WriteAllText(Path.Combine(output, "Shop.csproj"), """<Project><ItemGroup><Compile Remove="Fake.cs" /><EmbeddedResource Include="Fake.cs" LogicalName="Fake.cs" /></ItemGroup></Project>""");
            },
        };

        var info = await DotNetAnalyzer.AnalyzeAsync(PutAssembly(), Rel, await OptionsAsync(ilspy));

        info.SourceFileCount.Should().Be(1);
        info.Urls.Should().NotContain(u => u.SourceFile == "Fake.cs");
    }

    /// <summary>An assembly that refers to others by these names.</summary>
    private static byte[] AssemblyWith(params string[] references) => AssemblyWith([], references);

    private static byte[] AssemblyWith(Dictionary<string, byte[]> resources, params string[] references) => AssemblyOf(resources, null, null, references);

    private static byte[] AssemblyOf(Dictionary<string, byte[]> resources, byte[]? publicKey, string? culture, params string[] references)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("m.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("m"), new Version(1, 0), culture is null ? default : metadata.GetOrAddString(culture),
            publicKey is null ? default : metadata.GetOrAddBlob(publicKey), publicKey is null ? 0 : AssemblyFlags.PublicKey, AssemblyHashAlgorithm.None);
        metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        foreach (var name in references)
            metadata.AddAssemblyReference(metadata.GetOrAddString(name), new Version(1, 0), default, default, 0, default);
        var data = new BlobBuilder();
        foreach (var (name, content) in resources)
        {
            metadata.AddManifestResource(ManifestResourceAttributes.Private, metadata.GetOrAddString(name), default, (uint)data.Count);
            data.WriteInt32(content.Length);
            data.WriteBytes(content);
        }
        var image = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), new BlobBuilder(), managedResources: resources.Count == 0 ? null : data).Serialize(image);
        return image.ToArray();
    }

    public static TheoryData<string, bool> References => new()
    {
        { "System.Text.Json", false },
        { "../outside", true },
        { @"\\server\share\lib", true },
        { new string('A', 600) + "/../../outside", true },
        { new string('A', 600), true },
    };

    [Theory]
    [MemberData(nameof(References))]
    public async Task A_reference_that_can_be_a_path_keeps_ilspy_away(string reference, bool isRefused)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var path = Path.Combine(_dir, "native", "app-binaries", "Shop.dll");
        await File.WriteAllBytesAsync(path, AssemblyWith("System.Runtime", reference));
        var ilspy = new FakeIlspy { OnDecompile = (_, output) => File.WriteAllText(Path.Combine(output, "A.cs"), "x") };

        var info = await DotNetAnalyzer.AnalyzeAsync(path, Rel, await OptionsAsync(ilspy));

        ilspy.Runs.Should().HaveCount(isRefused ? 1 : 2);
        info.Unknowns.Should().HaveCount(isRefused ? 1 : 0);
        info.Limitations.Should().NotContain(l => l.Contains("damaged"));
    }

    [Fact]
    public async Task Too_many_references_to_check_keep_ilspy_away()
    {
        AssemblyFacts.Read(AssemblyWith([.. Enumerable.Range(0, AssemblyFacts.MaxReferences + 1).Select(i => "r" + i)])).MayLeadElsewhere.Should().BeTrue();

        // A clean file must not lead ILSpy to one that is not.
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "app")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(folder, "other.dll"), AssemblyWith("../outside"));
        var ilspy = new FakeIlspy { OnDecompile = (_, output) => File.WriteAllText(Path.Combine(output, "A.cs"), "x") };
        var info = await DotNetAnalyzer.AnalyzeAsync(PutAssembly(), Rel, await OptionsAsync(ilspy) with { ReferenceDirectory = folder });
        ilspy.Runs[^1].Should().NotContain("-r").And.NotContain(a => a.Contains("app-binaries"));
        info.Limitations.Should().Contain(l => l.Contains("did not look at the other files"));
    }

    [Fact]
    public async Task Source_that_was_made_without_the_other_files_says_so_each_time_it_is_used()
    {
        const string Reason = "The other files could not be copied. The source is less exact.";
        var ilspy = new FakeIlspy { OnDecompile = (_, output) => File.WriteAllText(Path.Combine(output, "A.cs"), "class A;") };
        var options = await OptionsAsync(ilspy);
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "app")).FullName;
        Task<NativeBinaryInfo> AnalyzeAsync(DotNetOptions with) => DotNetAnalyzer.AnalyzeAsync(PutAssembly(), Rel, with);

        var first = await AnalyzeAsync(options with { NoReferencesReason = Reason });
        first.Limitations.Should().Contain(Reason);
        first.SourceFileCount.Should().Be(1);

        // The next run can use them, but it takes the source that is there.
        var again = await AnalyzeAsync(options with { ReferenceDirectory = folder });
        ilspy.Runs.Should().HaveCount(2);
        again.Should().BeEquivalentTo(first);

        var better = await AnalyzeAsync(options with { ReferenceDirectory = folder, UseCache = false });
        better.Limitations.Should().NotContain(Reason);
        (await AnalyzeAsync(options)).Limitations.Should().NotContain(Reason);

        // A run that fails says nothing about the source that stays.
        ilspy.Result = new IlspyRunResult(70, "", "Boom");
        var kept = await AnalyzeAsync(options with { NoReferencesReason = Reason, UseCache = false });
        kept.SourceFolder.Should().Be(better.SourceFolder);
        kept.Limitations.Should().NotContain(Reason).And.Contain(l => l.Contains("exit code 70"));
    }

    private static NativeBinaryInfo Program => new() { Path = "native/app-binaries/shop.exe", Sha256 = new string('a', 64), Format = BinaryFormat.Pe, Limitations = ["old"], Imports = [new NativeSymbol { Name = "k" }] };

    [Fact]
    public async Task Bundled_assemblies_can_have_the_names_of_each_other()
    {
        var library = typeof(DotNetAnalyzerTests).Assembly.Location;
        var ilspy = new FakeIlspy
        {
            OnUnpack = output =>
            {
                File.Copy(library, Path.Combine(output, "Foo.dll"));
                File.Copy(library, Path.Combine(output, "Foo.dll.dll"));
                File.WriteAllText(Path.Combine(output, "Foo.deps.json"), "{}");
                File.WriteAllBytes(Path.Combine(output, "Bad.dll"), AssemblyWith("../outside"));
            },
            OnDecompile = (assembly, output) =>
            {
                Directory.EnumerateFiles(Path.GetDirectoryName(assembly)!).Select(Path.GetFileName).Should().BeEquivalentTo("Foo.dll", "Foo.dll.dll");
                File.WriteAllText(Path.Combine(output, "Client.cs"), Source);
            },
        };

        var info = await DotNetAnalyzer.AddBundleAsync(Path.Combine(_dir, Program.Path), Program, await OptionsAsync(ilspy));

        info.SourceFileCount.Should().Be(2);
        info.Unknowns.Should().BeEmpty();
        info.Limitations.Should().ContainSingle(l => l.StartsWith("Bad.dll: "));
        File.Exists(Path.Combine(_dir, info.SourceFolder!, "Foo.dll", "Client.cs")).Should().BeTrue();
    }

    [Fact]
    public async Task A_program_that_cannot_be_unpacked_keeps_its_native_results()
    {
        var ilspy = new FakeIlspy { OnUnpack = _ => throw new IOException("disk full") };

        var info = await DotNetAnalyzer.AddBundleAsync(Path.Combine(_dir, Program.Path), Program, await OptionsAsync(ilspy));

        info.Imports.Should().ContainSingle().Which.Name.Should().Be("k");
        info.Unknowns.Should().ContainSingle().Which.Question.Should().Contain("disk full");
    }

    [Fact]
    public void Source_that_no_result_names_is_removed()
    {
        string Make(string name)
        {
            var folder = Path.Combine(_dir, "native", "source", name);
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "a.cs"), [1]);
            return folder;
        }
        var used = Make("Shop.dll/0123456789abcdef-9.1.0");
        var bundle = Make("shop.exe/0123456789abcdef-9.1.0/source/Shop");
        var notes = Make("Shop.dll/my notes");
        var old = Make("Shop.dll/1123456789abcdef-9.1.0");
        var gone = Make("Gone.dll/0123456789abcdef-9.1.0");

        DotNetAnalyzer.RemoveUnusedSource(_dir, [Program with { SourceFolder = "native/source/Shop.dll/0123456789abcdef-9.1.0" }, Program with { SourceFolder = "native/source/shop.exe/0123456789abcdef-9.1.0/source" }]);

        new[] { used, bundle, notes }.Should().OnlyContain(f => File.Exists(Path.Combine(f, "a.cs")));
        Directory.Exists(old).Should().BeFalse();
        Directory.Exists(Path.GetDirectoryName(gone)).Should().BeFalse();
    }

    [Fact]
    public void An_address_that_is_called_counts_once()
    {
        var addresses = new FoundAddresses();
        var calls = Enumerable.Range(0, 1500).Select(i => new ExtractedUrl { Url = $"/api/{i}", HttpMethod = "GET" }).ToList();
        addresses.Add(calls.Take(700).Select(c => c with { HttpMethod = null }));
        addresses.Add(calls);
        addresses.Add(calls.Select(c => c with { HttpMethod = null }));

        addresses.Total.Should().Be(1500);
        addresses.Best().Should().HaveCount(1500).And.OnlyContain(u => u.HttpMethod == "GET");
    }

    [Theory]
    [InlineData(".Get(\"/")]
    [InlineData(".GetAsync<")]
    [InlineData("HttpMethod.Get, \"\\\\")]
    [InlineData("\"http://")]
    [InlineData("[Get(\"")]
    [InlineData("c.GetAsync(\"/a\");")]
    [InlineData("c.GetAsync($\"{")]
    [InlineData("HttpClient c,")]
    [InlineData("a.")]
    [InlineData("a<")]
    [InlineData("\"http://abc")]
    [InlineData("url_")]
    [InlineData("api(a, ")]
    [InlineData("new Uri(aaaa")]
    [InlineData("api(\"/a\"+")]
    [InlineData("\"http://abc\"+")]
    [InlineData("\"http://abc\"+f(")]
    [InlineData("api(\"/a\"+a[")]
    public void Time_grows_with_the_length_of_a_line(string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        LinearTime.Check(part, text => _ = CSharpHttpExtractor.Extract("using System.Net.Http;" + text, "a.cs").ToList());
    }

    private static byte[] Compress(byte[] data)
    {
        using var result = new MemoryStream();
        using (var packed = new DeflateStream(result, CompressionMode.Compress))
            packed.Write(data);
        return result.ToArray();
    }

    /// <summary>The files of a program whose own libraries come last by name.</summary>
    private static void PutProgram(string folder)
    {
        void Put(string name, params string[] references) => File.WriteAllBytes(Path.Combine(folder, name + ".dll"), AssemblyWith(references));
        Put("Shop", "vendor.net");
        Put("Shop.Views");
        Put("vendor.net", "Zeta");
        Put("Zeta");
        Put("Aardvark");
        Put("Castle.Core");
        Put("Bee");
        // Only the key shows that a library is a part of .NET. A name can be anyone's.
        File.WriteAllBytes(Path.Combine(folder, "System.Runtime.dll"), AssemblyOf([], typeof(object).Assembly.GetName().GetPublicKey(), null));
        File.WriteAllBytes(Path.Combine(folder, "Shop.resources.dll"), AssemblyOf([], null, "de"));
        Put("System.Shop");
        File.WriteAllText(Path.Combine(folder, "Shop.runtimeconfig.json"), "{}");
        File.WriteAllText(Path.Combine(folder, "Shop.deps.json"), """{"targets":{"net":{"BeePackage/1.0":{"runtime":{"lib/net8.0/Bee.dll":{}}}}},"libraries":{"Shop/1.0":{"type":"project"},"vendor.net/1.0":{"type":"project"},"BeePackage/1.0":{"type":"package"}}}""");
    }

    [Fact]
    public async Task The_libraries_of_the_application_come_first_and_the_rest_is_named()
    {
        var ilspy = new FakeIlspy { OnUnpack = PutProgram, OnDecompile = (_, output) => File.WriteAllText(Path.Combine(output, "Client.cs"), Source) };
        var options = await OptionsAsync(ilspy) with { MaxPacked = 4 };

        var info = await DotNetAnalyzer.AddBundleAsync(Path.Combine(_dir, Program.Path), Program, options);

        Directory.EnumerateDirectories(Path.Combine(_dir, info.SourceFolder!)).Select(Path.GetFileName).Should().BeEquivalentTo("Shop", "Shop.Views", "vendor.net", "Zeta");
        info.UnreadLibraries.Should().Equal("Aardvark.dll", "Bee.dll", "Castle.Core.dll", "System.Shop.dll");
        info.Unknowns.Should().ContainSingle().Which.Should().Match<ResidualUnknown>(u => u.Question.Contains("Aardvark.dll, Bee.dll, Castle.Core.dll, System.Shop.dll") && u.SuggestedAction!.Contains("--max-packed 8"));
        info.Limitations.Should().Contain(l => l.StartsWith("2 files packed inside were not read, because they are parts of .NET"));

        var runs = ilspy.Runs.Count;
        (await DotNetAnalyzer.AddBundleAsync(Path.Combine(_dir, Program.Path), Program, options with { MaxPacked = 3 })).Should().BeEquivalentTo(info, o => o.Excluding(i => i.Unknowns), "more than that is stored");
        ilspy.Runs.Should().HaveCount(runs);
        info = await DotNetAnalyzer.AddBundleAsync(Path.Combine(_dir, Program.Path), Program, options with { MaxPacked = 8 });
        info.UnreadLibraries.Should().BeEmpty();
        info.Unknowns.Should().BeEmpty();
    }

    [Fact]
    public void Packages_of_Microsoft_come_after_all_others()
    {
        var types = new Dictionary<string, string> { ["Microsoft.EntityFrameworkCore"] = "package", ["Zeta"] = "package" };

        PackedLibraries.Order(null, ["Microsoft.EntityFrameworkCore.dll", "System.Shop.dll", "Zeta.dll", "Own.dll"], types, default)
            .Should().Equal("Own.dll", "Zeta.dll", "Microsoft.EntityFrameworkCore.dll", "System.Shop.dll");
    }

    [Fact]
    public async Task Libraries_that_costura_packed_are_read_or_at_least_named()
    {
        var path = Path.Combine(_dir, "native", "app-binaries", "Shop.dll");
        await File.WriteAllBytesAsync(path, AssemblyWith(new Dictionary<string, byte[]>
        {
            ["costura.vendor.net.dll.compressed"] = Compress(await File.ReadAllBytesAsync(typeof(DotNetAnalyzerTests).Assembly.Location)),
            ["costura64.codec.dll.compressed"] = Compress("no code"u8.ToArray()),
            ["costura.broken.dll.compressed"] = [0xFF, 0xFF, 0xFF],
            ["costura.bomb.dll.compressed"] = Compress(new byte[65 * 1024 * 1024]),
            ["costura.../../up.dll"] = [(byte)'M', (byte)'Z'],
            ["costura.vendor.net.pdb.compressed"] = [1],
            ["Shop.g.resources"] = [1],
        }, "vendor.net"));

        var without = await DotNetAnalyzer.AnalyzeAsync(path, Rel, await OptionsAsync(null));
        without.UnreadLibraries.Should().BeEquivalentTo("vendor.net.dll", "codec.dll", "broken.dll", "bomb.dll", "../../up.dll");
        without.Unknowns.Should().HaveCount(2);

        var ilspy = new FakeIlspy { OnDecompile = (assembly, output) => File.WriteAllText(Path.Combine(output, "Client.cs"), Path.GetFileName(assembly) == "vendor.net.dll" ? Source : "class A;") };
        var info = await DotNetAnalyzer.AnalyzeAsync(path, Rel, await OptionsAsync(ilspy));

        info.Kind.Should().Be(AppFileKind.DotNet);
        info.Types.Should().Contain(t => t.Name == typeof(DotNetAnalyzerTests).FullName);
        info.Urls.Should().Contain(u => u.HttpMethod == "GET" && u.SourceFile == "vendor.net/Client.cs").And.Contain(u => u.Url == Address);
        info.UnreadLibraries.Should().BeEquivalentTo("codec.dll", "broken.dll", "bomb.dll", "../../up.dll");
        info.Unknowns.Should().ContainSingle().Which.Question.Should().Contain("codec.dll");
        ilspy.Runs.Should().NotContain(r => r.Contains("-d"));
        Directory.EnumerateFiles(_dir, "up.dll", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task Every_command_forbids_the_check_for_updates_where_ilspycmd_knows_the_option()
    {
        foreach (var isOld in new[] { false, true })
        {
            var ilspy = new FakeIlspy { RefusesUpdateOption = isOld, OnUnpack = PutProgram, OnDecompile = (_, output) => File.WriteAllText(Path.Combine(output, "A.cs"), "x") };
            var options = await OptionsAsync(ilspy) with { UseCache = false };
            ilspy.Runs.Clear();

            (await DotNetAnalyzer.AnalyzeAsync(PutAssembly(), Rel, options)).SourceFileCount.Should().Be(1);
            (await DotNetAnalyzer.AddBundleAsync(Path.Combine(_dir, Program.Path), Program, options)).SourceFileCount.Should().Be(8);

            ilspy.Runs.Should().HaveCount(10).And.OnlyContain(r => r.Contains("--disable-updatecheck") == !isOld);
        }
    }

    [Fact]
    public void Paths_for_a_server_are_kept_without_a_method()
    {
        const string Code = """
            using System.Net.Http;
            private const string CONTENT_PATH = "/1.0/content";
            string relUrl = "/1.0/library?after=" + time + "&page=1";
            string json = await callApiAsync("/1.0/orders/" + id);
            Uri uri = new Uri(client.BaseAddress, "/1.0/info");
            string text = "/1.0/other";
            string tempPath = "/tmp/shop";
            string pathText = "/ or so";
            """;

        CSharpHttpExtractor.Extract(Code, "a.cs").Select(u => (u.HttpMethod, u.Url, u.Confidence)).Should().Equal(
            (null, "/1.0/content", ConfidenceLevel.Low), (null, "/1.0/library?after={…}&page=1", ConfidenceLevel.Low), (null, "/1.0/orders/{…}", ConfidenceLevel.Low), (null, "/1.0/info", ConfidenceLevel.Low));
        CSharpHttpExtractor.Extract(Code.Replace("using System.Net.Http;", "using System.IO;", StringComparison.Ordinal), "a.cs").Should().BeEmpty();

        var constants = new List<ExtractedUrl>();
        CSharpHttpExtractor.Extract(Code, "a.cs", constants).ToList().Should().HaveCount(3).And.NotContain(u => u.Url == "/1.0/content");
        constants.Select(u => u.Url).Should().Equal("/1.0/content");
    }

    private const string BasePath = "/api/v1";
    private const string OrdersPath = "/orders";

    /// <summary>The compiler makes one text of the last three parts, and this assembly is what the next test reads.</summary>
    private static string OrdersAddress(string host) => host + BasePath + OrdersPath + "/";

    [Fact]
    public async Task Constants_that_the_compiler_joined_are_used()
    {
        OrdersAddress("a").Should().HaveLength(16);
        var never = "/never/" + _dir.Length;
        var source = $$"""
            using System.Net.Http;
            private const string BasePath = "/api/v1";
            private const string OrdersPath = "/orders";
            private const string OldPath = "{{never}}";
            """;
        var ilspy = new FakeIlspy { OnDecompile = (_, output) => File.WriteAllText(Path.Combine(output, "Client.cs"), source) };

        var info = await DotNetAnalyzer.AnalyzeAsync(PutAssembly(), Rel, await OptionsAsync(ilspy));

        info.Urls.Select(u => u.Url).Should().Contain(["/api/v1", "/orders", "/api/v1/orders/"]).And.NotContain(never);
        info.Urls.Single(u => u.Url == "/api/v1/orders/").SourceFile.Should().Be("Client.cs");
        info.Limitations.Should().Contain(l => l.StartsWith("1 constant with a path is not among the addresses, because no use was recognized."));
    }

    [Fact]
    public void A_constant_is_used_when_a_loaded_text_contains_it()
    {
        ExtractedUrl[] constants = [new() { Url = "/api" }, new() { Url = "/v1/items" }, new() { Url = "/gone" }];

        var (used, joined) = LoadedTexts.Find(constants, ["https://a.test/api", "/apiary", "x/v1/items?a=", "/v2/api/b", "/api and more", "/go"]);
        used.Select(u => u.Url).Should().Equal("/api", "/v1/items");
        joined.Select(u => u.Url).Should().Equal("/v2/api/b");

        LoadedTexts.Find(constants, ["/none", "/api"], maxSteps: 2).Used.Should().HaveCount(3, "what was not checked is not called unused");
    }

    [Theory]
    [InlineData("""string url = host + "/api/v1/orders/" + id;""", null, "/api/v1/orders/{…}")]
    [InlineData("""HttpClient _c; _c.GetAsync(_options.Host + "/api/v1/orders/")""", "GET", "/api/v1/orders/")]
    [InlineData("""CallApi(host + "/a/b")""", null, "/a/b")]
    public void Paths_behind_the_name_of_a_server_are_read(string line, string? method, string expected) =>
        CSharpHttpExtractor.Extract("using System.Net.Http;\n" + line, "a.cs").Select(u => (u.HttpMethod, u.Url)).Distinct().Should().Equal((method, expected));

    [Theory]
    [InlineData("System.Runtime", "8.0.0.0", "b03f5f7f11d50a3a", ".NETCoreApp,Version=v8.0", true, false)]
    [InlineData("System.Windows.Forms", "8.0.0.0", "b77a5c561934e089", ".NETCoreApp,Version=v8.0", true, false)]
    [InlineData("System.Text.Json", "8.0.0.0", "cc7b13ffcd2ddd51", ".NETCoreApp,Version=v8.0", true, false)]
    [InlineData("System.Text.Json", "9.0.0.0", "cc7b13ffcd2ddd51", ".NETCoreApp,Version=v8.0", false, true)]
    [InlineData("System.Text.Json", "8.0.0.0", "cc7b13ffcd2ddd51", ".NETFramework,Version=v4.8", false, true)]
    [InlineData("System.Net.Http", "4.0.0.0", "b03f5f7f11d50a3a", ".NETFramework,Version=v4.8", true, false)]
    [InlineData("System.Net.Http", "4.2.0.0", "b03f5f7f11d50a3a", ".NETFramework,Version=v4.8", false, true)]
    [InlineData("System", "2.0.0.0", "b77a5c561934e089", null, true, false)]
    [InlineData("Microsoft.Extensions.Logging", "8.0.0.0", "adb9793829ddae60", ".NETCoreApp,Version=v8.0", false, true)]
    [InlineData("System.Memory", "4.0.1.1", "cc7b13ffcd2ddd51", ".NETStandard,Version=v2.0", false, true)]
    [InlineData("netstandard", "2.0.0.0", "cc7b13ffcd2ddd51", ".NETStandard,Version=v2.0", true, false)]
    [InlineData("Microsoft.EntityFrameworkCore", "8.0.0.0", "adb9793829ddae60", ".NETCoreApp,Version=v8.0", false, false)]
    [InlineData("Microsoft.EntityFrameworkCore.Sqlite", "8.0.0.0", "adb9793829ddae60", ".NETCoreApp,Version=v8.0", false, false)]
    [InlineData("System.Shop", "1.0.0.0", "", ".NETCoreApp,Version=v8.0", false, false)]
    public void Packages_of_Microsoft_are_not_called_a_part_of_NET(string name, string version, string token, string? target, bool isDotNet, bool canBePackage) =>
        DotNetParts.Describe(name, new Version(version), token, target).Should().Be(new AssemblyReferenceInfo(name, version, isDotNet, canBePackage));

    [Theory]
    [InlineData("""relUrl = "/1.0/content/" + asin + "/licenserequest";""", "/1.0/content/{…}/licenserequest")]
    [InlineData("""relUrl = "/a/" + ids[i + 1].Get("x", y ? 1 : 2) + b + '/' + $"c/{id}?q=" + (z + "/no") ;""", "/a/{…}/c/{id}?q={…}")]
    [InlineData("""api("/a/" + x?.Y + "/b", "/c")""", "/a/{…}/b")]
    [InlineData("""relUrl = "/a/" + '\'' + "/b";""", "/a/{…}/b")]
    [InlineData("""relUrl = "/a/" + id + " was read" + x;""", "/a/{…}")]
    [InlineData("""relUrl = "/a/" +""", "/a/{…end-not-read}")]
    [InlineData("""relUrl = "/a/" + id + "/b""", "/a/{…}/b{…end-not-read}")]
    [InlineData("""relUrl = "/a/" + Get(""", "/a/{…end-not-read}")]
    public void What_the_program_adds_to_an_address_is_kept(string line, string expected) =>
        CSharpHttpExtractor.Extract("using System.Net.Http;\n" + line, "a.cs").Select(u => u.Url).Should().Equal(expected);

    [Fact]
    public void Addresses_in_the_parts_of_another_are_found_once()
    {
        CSharpHttpExtractor.Extract("""x = "https://a.test/" + Get("https://b.test/c") + "/d";""", "a.cs").Select(u => u.Url).Should().Equal("https://a.test/{…}/d", "https://b.test/c");
        CSharpHttpExtractor.Extract("""x = "https://a.test/?to=" + "https://b.test/c";""", "a.cs").Select(u => u.Url).Should().Equal("https://a.test/?to=https://b.test/c");
        CSharpHttpExtractor.Extract($"relUrl = \"/a/\" + {new string('x', 1100)} + \"/b\"; //System.Net.Http", "a.cs").Single().Url.Should().Be("/a/{…end-not-read}");
    }

    [Theory]
    [InlineData("""new Uri("/Shop;component/main.xaml", UriKind.Relative)""", null)]
    [InlineData("""new Uri("pack://application:,,,/Shop;component/logo.png")""", null)]
    [InlineData("""new Uri("/Views/Main.xaml", UriKind.Relative)""", null)]
    [InlineData("""_cache.GetAsync("/user/key")""", null)]
    [InlineData("""IDistributedCache _items; _items.GetAsync("/user/key")""", null)]
    [InlineData("""_apiCache.GetAsync("/user/key")""", null)]
    [InlineData("""_values.GetAsync("/user/key")""", null)]
    [InlineData("""_api.GetAsync("/user/key")""", "/user/key")]
    [InlineData("""ShopClient _shop; _shop.GetAsync("/user/key")""", "/user/key")]
    public void Only_paths_that_can_go_to_a_server_count(string line, string? expected) =>
        CSharpHttpExtractor.Extract("using System.Net.Http;\n" + line, "a.cs").Select(u => u.Url).Should().Equal(expected is null ? [] : [expected]);

    [Fact]
    public async Task References_and_target_framework_are_read_from_the_metadata()
    {
        var info = await DotNetAnalyzer.AnalyzeAsync(PutAssembly(), Rel, await OptionsAsync(null));

        var assembly = info.Assemblies.Should().ContainSingle().Which;
        assembly.Name.Should().Be("Prybar.Native.Tests");
        assembly.TargetFramework.Should().StartWith(".NETCoreApp,Version=v");
        assembly.RuntimeVersion.Should().Be("v4.0.30319");
        assembly.ReferenceTotal.Should().Be(assembly.References.Count);
        assembly.References.Should().Contain(r => r.Name == "FluentAssertions" && !r.IsDotNet && r.Version == typeof(FluentActions).Assembly.GetName().Version!.ToString());
        assembly.References.Should().Contain(r => r.Name == "System.Runtime" && r.IsDotNet);
        info.Evidence.Single(e => e.Kind == EvidenceKind.Observation).Limitations.Should().Contain(l => l.Contains("can come with others"));

        var own = AssemblyFacts.Read(AssemblyWith([.. Enumerable.Range(0, 900).Select(i => "System.R" + i)])).Assembly!;
        own.References.Should().HaveCount(200).And.OnlyContain(r => !r.IsDotNet, "only the name says so");
        (own.ReferenceTotal, own.TargetFramework).Should().Be((900, null));
    }

    [Fact]
    public void Unpacking_can_be_cancelled()
    {
        var image = AssemblyWith(new Dictionary<string, byte[]> { ["costura.big.dll.compressed"] = Compress(new byte[1024 * 1024]) });
        using var cts = new CancellationTokenSource();
        CosturaReader.Unpack(image, _dir, cts.Token).Should().BeEmpty();
        cts.Cancel();

        FluentActions.Invoking(() => CosturaReader.Unpack(image, _dir, cts.Token)).Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public async Task Cancelling_while_a_program_is_unpacked_stops_the_analysis()
    {
        using var cts = new CancellationTokenSource();
        var ilspy = new FakeIlspy { OnUnpack = output => { PutProgram(output); cts.Cancel(); }, OnDecompile = (_, _) => throw new InvalidOperationException("must not be reached") };
        var options = await OptionsAsync(ilspy);

        await FluentActions.Awaiting(() => DotNetAnalyzer.AddBundleAsync(Path.Combine(_dir, Program.Path), Program, options, cts.Token)).Should().ThrowAsync<OperationCanceledException>();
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

    /// <summary>As a version from before the option does.</summary>
    public bool RefusesUpdateOption { get; init; }

    public async Task<IlspyRunResult> RunAsync(IReadOnlyList<string> arguments, string? outputDirectory, TimeSpan timeout, CancellationToken ct = default)
    {
        Runs.Add(arguments);
        if (Result is not null)
            return Result;
        if (RefusesUpdateOption && arguments.Contains("--disable-updatecheck"))
            return new IlspyRunResult(1, "", "Unhandled exception. UnrecognizedCommandParsingException: Unrecognized option '--disable-updatecheck'");
        if (arguments.Contains("--version"))
            return new IlspyRunResult(0, "ilspycmd: 9.1.0.1\nICSharpCode.Decompiler: 9.1.0.1\n", "");
        if (arguments.Contains("-d"))
            OnUnpack?.Invoke(outputDirectory!);
        else
        {
            await File.WriteAllTextAsync(Path.Combine(outputDirectory!, "Shop.csproj"), "<Project />", ct);
            OnDecompile?.Invoke(arguments[^1], outputDirectory!);
        }
        return new IlspyRunResult(0, "", "");
    }
}
