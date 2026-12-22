using System.Security.Cryptography;
using FluentAssertions;
using Iaet.Cli.Commands;
using Iaet.Core.Models;
using Iaet.Native.Zword;

namespace Iaet.Cli.Tests;

public sealed class NativeFunctionLookupTests : IDisposable
{
    private static readonly byte[] Image = [1, 2, 3];
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "iaet-lookup-" + Guid.NewGuid().ToString("N"));

    public NativeFunctionLookupTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "radio.dll"), Image);
    }

    private static NativeBinaryInfo Binary(string engine, params NativeFunction[] functions) => new()
    {
        Path = "radio.dll",
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(Image)),
        Format = BinaryFormat.Pe,
        Providers = ["strings", engine],
        Functions = functions,
    };

    private static readonly NativeFunction Stored = new() { Name = "tune", EntryAddress = "0x1000", ReferencedStrings = ["freq"], Status = "partial", Pseudocode = "stored code" };

    private NativeFunctionLookup Lookup(IZwordRunner? zword) => new(_dir, zword, "zword not available.", TimeSpan.FromSeconds(5));

    [Theory]
    [InlineData("tune")]
    [InlineData("0x1000")]
    public async Task Zword_fills_in_calls_and_is_credited(string name)
    {
        var lookup = Lookup(new StubZword());

        var text = (await lookup.FindAsync([Binary("zword", Stored)], name, null, default)).Should().ContainSingle().Subject;

        text.Should().Contain("## tune @ 0x1000").And.Contain("Callers (1): main").And.Contain("Callees (1): USB.dll!send").And.Contain("\"freq\"")
            .And.Contain("fresh code").And.Contain("status is partial").And.Contain("by zword (stored) and zword (asked now)").And.NotContain("Ghidra");
        lookup.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_zword_the_stored_part_is_shown_and_the_gap_is_named()
    {
        var lookup = Lookup(null);

        var text = (await lookup.FindAsync([Binary("zword", Stored)], "tune", null, default)).Should().ContainSingle().Subject;

        text.Should().Contain("Callers: not known").And.Contain("Callees: not known").And.Contain("stored code");
        lookup.Notes.Should().ContainSingle().Which.Should().Contain("zword not available");
    }

    [Fact]
    public async Task Missing_or_changed_binary_is_named()
    {
        File.WriteAllBytes(Path.Combine(_dir, "radio.dll"), [9]);
        var changed = Lookup(new StubZword());
        (await changed.FindAsync([Binary("zword", Stored)], "tune", null, default)).Should().ContainSingle().Which.Should().Contain("stored code");
        changed.Notes.Should().ContainSingle().Which.Should().Contain("changed since it was analyzed");

        File.Delete(Path.Combine(_dir, "radio.dll"));
        var gone = Lookup(new StubZword());
        await gone.FindAsync([Binary("zword", Stored)], "tune", null, default);
        gone.Notes.Should().ContainSingle().Which.Should().Contain("no longer exists");
    }

    [Fact]
    public async Task Function_left_out_of_a_truncated_list_is_still_answered()
    {
        var dossiers = await Lookup(new StubZword()).FindAsync([Binary("zword", new NativeFunction { Name = "other", EntryAddress = "0x9000" })], "tune", null, default);

        dossiers.Should().ContainSingle().Which.Should().Contain("## tune @ 0x1000").And.Contain("by zword (asked now)");
    }

    [Fact]
    public async Task Complete_ghidra_entry_is_shown_without_asking_zword()
    {
        var zword = new StubZword();
        var function = new NativeFunction { Name = "tune", EntryAddress = "0x101000", Size = 40, Callers = ["entry"], Pseudocode = "ghidra code" };

        var text = (await Lookup(zword).FindAsync([Binary("ghidra", function)], "tune", null, default)).Should().ContainSingle().Subject;

        text.Should().Contain("40 bytes").And.Contain("Callers (1): entry").And.Contain("ghidra code").And.Contain("by Ghidra (stored);");
        zword.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Ghidra_entry_without_pseudocode_is_asked_by_name_not_address()
    {
        var zword = new StubZword();
        var function = new NativeFunction { Name = "tune", EntryAddress = "0x101000", Callers = ["entry"] };

        var text = (await Lookup(zword).FindAsync([Binary("ghidra", function)], "tune", null, default)).Should().ContainSingle().Subject;

        zword.Calls.Single(c => c[0] == "callers")[^1].Should().Be("tune");
        text.Should().Contain("Callers (1): entry").And.Contain("fresh code").And.Contain("by Ghidra (stored) and zword (asked now)");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class StubZword : IZwordRunner
    {
        public string ExecutablePath => "stub";
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<ZwordRunResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default)
        {
            Calls.Add(arguments);
            const string subject = "\"next_offset\":null,\"status\":\"partial\",\"subject\":{\"function\":{\"address\":\"0x1000\",\"name\":\"tune\"}}";
            var reply = arguments[0] switch
            {
                "--version" => "zword 0.2.4",
                "import" => $$"""{"binary_id":"{{HashFile(arguments[^1])}}"}""",
                "callers" => $$"""{"callers":[{"name":"main","address":"0x2000"}],{{subject}}}""",
                "callees" => $$"""{"callees":[{"name":"send","library":"USB.dll","import":true}],{{subject}}}""",
                _ => """{"status":"partial","complete_text":true,"pseudocode":"fresh code"}""",
            };
            return Task.FromResult(new ZwordRunResult(0, reply, string.Empty));
        }

        private static string HashFile(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    }
}
