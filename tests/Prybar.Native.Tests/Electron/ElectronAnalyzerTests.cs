using System.Buffers.Binary;
using System.Text;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Native.Electron;
using Prybar.Tests.Probes;

namespace Prybar.Native.Tests.Electron;

public sealed class ElectronAnalyzerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("prybar-asar").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>An archive with a file table that is given as text.</summary>
    private static byte[] Archive(string table, string data = "") => Archive(Encoding.UTF8.GetBytes(table), data);

    private static byte[] Archive(byte[] json, string data)
    {
        var padded = (json.Length + 3) / 4 * 4;
        var bytes = new byte[16 + padded + data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, 4);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), padded + 8);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), padded + 4);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), json.Length);
        json.CopyTo(bytes, 16);
        Encoding.ASCII.GetBytes(data).CopyTo(bytes, 16 + padded);
        return bytes;
    }

    private static AsarContent Read(string table, string data = "0123456789") => AsarReader.Read(new MemoryStream(Archive(table, data)));

    [Fact]
    public async Task A_search_that_ended_early_is_a_gap()
    {
        var info = await AnalyzeAsync(Pack(("main.js", string.Concat(Enumerable.Repeat("fetch('/a');", Prybar.JsAnalysis.FetchCallExtractor.MaxCalls + 1)))));

        info.Limitations.Should().Contain(l => l.StartsWith("main.js: the search for calls ended after"));
        info.Unknowns.Should().ContainSingle();
    }

    private static byte[] Pack(params (string Name, string Text)[] files)
    {
        using var stream = new MemoryStream();
        ElectronFolder.Write(files.Select(f => (f.Name, Encoding.UTF8.GetBytes(f.Text))).ToList(), stream);
        return stream.ToArray();
    }

    private async Task<NativeBinaryInfo> AnalyzeAsync(byte[] archive)
    {
        var path = Path.Combine(_dir, "app.asar");
        await File.WriteAllBytesAsync(path, archive);
        return await ElectronAnalyzer.AnalyzeAsync(path, "native/app-binaries/app.asar", AppFileKind.ElectronArchive);
    }

    [Fact]
    public async Task Finds_calls_and_addresses_with_file_and_line()
    {
        var info = await AnalyzeAsync(Pack(
            ("main.js", "x\nfetch(\"https://api.vendor.com/v1/items\",{method:\"POST\"})"),
            ("ui/index.html", "<script>new WebSocket('wss://push.vendor.com/live')</script>"),
            ("node_modules/lib/a.js", "fetch(\"https://package.vendor.com/x\")"),
            ("notes.txt", "https://text.vendor.com/x")));

        info.Kind.Should().Be(AppFileKind.ElectronArchive);
        info.Urls.Should().Contain(u => u.Url == "https://api.vendor.com/v1/items" && u.HttpMethod == "POST" && u.SourceFile == "main.js" && u.LineNumber == 2);
        info.Urls.Should().Contain(u => u.Url == "wss://push.vendor.com/live" && u.SourceFile == "ui/index.html");
        info.Urls.Should().NotContain(u => u.Url.Contains("package") || u.Url.Contains("text."));
        info.Limitations.Should().Contain(l => l.StartsWith("1 scripts of third-party packages"));
        info.Unknowns.Should().BeEmpty("packages are left out on purpose");
        info.Evidence.Select(e => e.Kind).Should().Equal(EvidenceKind.Observation, EvidenceKind.Observation, EvidenceKind.Inference);
        info.Evidence.Should().OnlyContain(e => e.ArtifactSha256 == info.Sha256 && e.Provider.Length > 0 && e.Limitations != null);
    }

    [Theory]
    [InlineData("""{"files":{"..":{"size":1,"offset":"0"},"a/b":{"size":1,"offset":"0"},"c\\d":{"size":1,"offset":"0"},"C:":{"size":1,"offset":"0"},"":{"size":1,"offset":"0"},"x\u0007":{"size":1,"offset":"0"}}}""", AsarReader.UnsafeName, 6)]
    [InlineData("""{"files":{"a.js":{"link":"../../etc/passwd"},"b":{"files":{},"link":"c"}}}""", AsarReader.Link, 2)]
    [InlineData("""{"files":{"a.js":{"unpacked":true,"size":1},"b.node":{"unpacked":true,"size":1}}}""", AsarReader.OutsideArchive, 1)]
    [InlineData("""{"files":{"a":{"size":11,"offset":"0"},"b":{"size":1,"offset":"10"},"c":{"size":-1,"offset":"0"},"d":{"size":1,"offset":"-1"},"e":{"size":1,"offset":"9223372036854775807"},"f":{"size":99999999999,"offset":"0"},"g":{"size":1,"offset":0},"h":{"size":"1","offset":"0"},"i":7,"j":{},"k":{"files":[]}}}""", AsarReader.Damaged, 11)]
    [InlineData("""{"files":{"a":{"size":5,"offset":"0"},"b":{"size":5,"offset":"3"},"c":{"size":2,"offset":"0"}}}""", AsarReader.Overlapping, 2)]
    [InlineData("""{"files":{"a.js":{"size":1,"offset":"0"},"a.js":{"size":1,"offset":"1"}}}""", AsarReader.Duplicate, 1)]
    public void Hostile_entries_are_skipped_and_counted(string table, string reason, int count)
    {
        var content = Read(table);

        content.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { [reason] = count });
        content.Entries.Should().OnlyContain(e => e.Path == "a" || e.Path == "a.js");
    }

    [Fact]
    public void Files_can_share_a_place_and_names_can_differ_in_case()
    {
        Read("""{"files":{"a.js":{"size":4,"offset":"2"},"A.js":{"size":4,"offset":"2"},"empty":{"size":0,"offset":"3"}}}""")
            .Should().Match<AsarContent>(c => c.Entries.Count == 3 && c.Skipped.Count == 0);
    }

    [Theory]
    [InlineData(130)]
    [InlineData(50_000)]
    public void Folders_that_are_too_deep_cost_only_themselves(int depth)
    {
        static string Nested(int depth) => string.Concat(Enumerable.Repeat("{\"files\":{\"d\":", depth)) + "{\"files\":{}}" + string.Concat(Enumerable.Repeat("}}", depth));

        Read(Nested(AsarReader.MaxDepth)).Skipped.Should().BeEmpty();
        var content = Read("{\"files\":{\"deep\":" + Nested(depth) + ",\"a.js\":{\"size\":1,\"offset\":\"0\"}}}");

        content.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { [AsarReader.TooDeep] = 1 });
        content.Entries.Should().ContainSingle().Which.Path.Should().Be("a.js");
    }

    [Fact]
    public void Names_that_are_no_text_cost_only_themselves()
    {
        var table = Encoding.UTF8.GetBytes("""{"files":{"\ud800.js":{"size":1,"offset":"0"},"?.js":{"size":1,"offset":"0"},"x":{"\ud800":1,"size":1,"offset":"\udfff"},"a.js":{"size":1,"offset":"0"}}}""");
        table[Array.IndexOf(table, (byte)'?')] = 0xFF;

        var content = AsarReader.Read(new MemoryStream(Archive(table, "0123456789")));

        content.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { [AsarReader.UnsafeName] = 2, [AsarReader.Damaged] = 1 });
        content.Entries.Should().ContainSingle().Which.Path.Should().Be("a.js");
    }

    [Fact]
    public void Files_inside_a_link_are_not_read()
    {
        var content = Read("""{"files":{"b":{"files":{"a.js":{"size":1,"offset":"0"}},"link":"c"},"a.js":{"size":1,"offset":"0"}}}""");

        content.Entries.Should().ContainSingle().Which.Path.Should().Be("a.js");
        content.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { [AsarReader.Link] = 1 });
    }

    [Fact]
    public void Entries_end_at_the_limit_and_all_others_are_counted()
    {
        var table = "{\"files\":{" + string.Join(',', Enumerable.Range(0, AsarReader.MaxEntries + 5).Select(i => $"\"{i}\":{{\"size\":0,\"offset\":\"0\"}}")) + ",\"d\":{\"files\":{\"a\":{},\"b\":{}}}}}";

        var content = Read(table);

        content.Entries.Should().HaveCount(AsarReader.MaxEntries);
        content.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { [AsarReader.TooMany] = 8 });
    }

    [Fact]
    public async Task Every_truncation_gives_a_result()
    {
        var whole = Pack(("main.js", "fetch('/api/x')"));
        for (var length = 0; length < whole.Length; length++)
        {
            var info = await AnalyzeAsync(whole[..length]);
            info.Unknowns.Should().ContainSingle("length {0}", length).Which.Source.Should().Be(ElectronAnalyzer.ArchiveProvider);
            info.Limitations.Should().NotBeEmpty();
        }
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(4, int.MaxValue)]
    [InlineData(4, 4)]
    [InlineData(12, -1)]
    [InlineData(12, 400)]
    public void Damaged_heads_are_refused(int at, int value)
    {
        var archive = Archive("""{"files":{}}""");
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(at), value);

        FluentActions.Invoking(() => AsarReader.Read(new MemoryStream(archive))).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Time_grows_with_the_number_of_entries() =>
        LinearTime.Check(n => "{\"files\":{" + string.Join(',', Enumerable.Range(0, n).Select(i => $"\"f{i}\":{{\"size\":1,\"offset\":\"{i % 9}\"}}")) + "}}", 100_000, table => Read(table));

    [Fact]
    public async Task An_unpacked_folder_gives_the_same_bytes_each_time_and_the_same_results()
    {
        foreach (var (name, text) in new[] { ("package.json", "{}"), ("main.js", "fetch('/api/x')"), ("sub/b.js", "go('https://b.vendor.com/x')"), ("node_modules/c.js", "1") })
        {
            var file = Path.Combine(_dir, "resources", "app", name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, text);
        }
        const string Package = "resources/app/package.json";
        var scripts = ElectronFolder.ScriptsOf(AppInventoryScanner.Scan(_dir, null), Package);
        scripts.Select(s => s.Path).Should().Equal("resources/app/main.js", "resources/app/package.json", "resources/app/sub/b.js");

        using var packed = new MemoryStream();
        ElectronFolder.Pack(_dir, Package, [.. scripts, scripts[0] with { Path = "resources/app/gone.js" }], packed, default).Should().Equal("resources/app/gone.js");
        var info = await AnalyzeAsync(packed.ToArray());

        info.Sha256.Should().Be(ElectronFolder.Hash(_dir, Package, scripts, default));
        info.Urls.Select(u => u.SourceFile).Should().BeEquivalentTo("main.js", "sub/b.js");
        info.Unknowns.Should().BeEmpty();
    }

    [Fact]
    public async Task Package_json_says_what_the_application_is_built_from()
    {
        const string Json = "\uFEFF" + """{"name":"shop","productName":"Shop","version":"1.2.0","description":"Sells","main":"dist/main.js","dependencies":{"axios":"^1.0","odd":{"a":1}},"devDependencies":{"jest":"1"}}""";

        var info = await AnalyzeAsync(Pack(("package.json", Json), ("main.js", "x"), ("node_modules/a/package.json", """{"name":"other"}""")));

        info.Package.Should().BeEquivalentTo(new PackageManifest { Name = "Shop", Version = "1.2.0", Description = "Sells", Main = "dist/main.js", DependencyTotal = 2, Dependencies = [new("axios", "^1.0"), new("odd", "")] });
        info.Evidence.Should().Contain(x => x.Kind == EvidenceKind.Observation && x.Location!.StartsWith("package.json"));

        foreach (var bad in new[] { "{", "[]", "1" })
        {
            var damaged = await AnalyzeAsync(Pack(("package.json", bad)));
            damaged.Package.Should().BeNull();
            damaged.Limitations.Should().Contain(l => l.Contains("package.json is damaged"));
        }
        (await AnalyzeAsync(Pack(("package.json", """{"name":"\ud800","version":3,"dependencies":{"\ud800":"1"}}""")))).Package.Should().BeEquivalentTo(new PackageManifest { DependencyTotal = 1, Dependencies = [new("(not readable)", "1")] });
        var many = await AnalyzeAsync(Pack(("package.json", "{\"dependencies\":{" + string.Join(',', Enumerable.Range(0, 400).Select(i => $"\"p{i}\":\"1\"")) + "}}")));
        many.Package!.DependencyTotal.Should().Be(400);
        many.Package.Dependencies.Should().HaveCount(300);
    }
}
