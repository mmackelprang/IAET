using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Prybar.Native.Zword;

namespace Prybar.Native.Tests.Zword;

/// <summary>Stands in for the zword process. Replies follow the JSON and TSV that zword 0.2.4 prints.</summary>
internal sealed class FakeZword : IZwordRunner
{
    public const string PeId = "ab48fa2ae06ddfc3f31d4c3a41af2ac417ce8e2de02a4bf90be6ee46d4928220";
    public const string EmptyPage = """{"status":"complete","offset":0,"limit":256,"next_offset":null,"records":[],"diagnostic":null}""";

    private readonly Dictionary<string, Queue<ZwordRunResult>> _replies = new(StringComparer.Ordinal);

    public string ExecutablePath => "fake-zword";
    public List<IReadOnlyList<string>> Calls { get; } = [];

    /// <summary>Written to the <c>--output</c> file by sweep-export; null writes nothing.</summary>
    public string? Tsv { get; set; }

    /// <summary>Called with the store path on import.</summary>
    public Action<string>? OnImport { get; set; }

    /// <summary>Queues a reply for a command. The last queued reply repeats.</summary>
    public FakeZword On(string command, string stdout, int exitCode = 0, string stderr = "", string? failure = null)
    {
        if (!_replies.TryGetValue(command, out var queue))
            _replies[command] = queue = new Queue<ZwordRunResult>();
        queue.Enqueue(new ZwordRunResult(exitCode, stdout, stderr, failure));
        return this;
    }

    public async Task<ZwordRunResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default)
    {
        Calls.Add(arguments);
        if (arguments[0] == "import")
            OnImport?.Invoke(arguments[arguments.ToList().IndexOf("--store") + 1]);
        if (arguments[0] == "import" && !_replies.ContainsKey("import"))
        {
            var id = HashFile(arguments[^1]);
            return new ZwordRunResult(0, $$"""{"binary_id":"{{id}}","size":1}""", "zword: note about folder permissions");
        }
        if (arguments[0] == "sweep-export" && Tsv is not null)
            await File.WriteAllTextAsync(arguments[arguments.ToList().IndexOf("--output") + 1], Tsv, ct);
        if (!_replies.TryGetValue(arguments[0], out var queue))
            return new ZwordRunResult(1, """{"message":"no reply configured","status":"error"}""", string.Empty);
        return queue.Count > 1 ? queue.Dequeue() : queue.Peek();
    }

    /// <summary>A working zword that recovers two functions of a PE file.</summary>
    public static FakeZword ForPe() => new FakeZword
    {
        Tsv = Row(0x180001000, "complete", "uint64_t rtlsdr_open(void) {\n    return puts(\"hello %d\\n\" /* 0x180009800 */);\n}\n")
            + Row(0x180001100, "partial", "// unwind part: code split from the function at 0x180001000\nvoid sub_180001100() {\n}\n"),
    }
        .On("--version", "zword 0.2.4 (commit 69f50a754054, x86_64-pc-windows-msvc)\n")
        .On("sweep-export", SweepReply(2))
        .On("functions", """{"status":"partial","functions":[{"address":6442455040,"name":"other_name","status":"complete"},{"address":6442455296,"confidence":"inferred","status":"partial"}],"next_offset":null}""")
        .On("pe-imports", """{"status":"complete","next_offset":null,"records":[{"library":{"text":"KERNEL32.dll"},"ordinal":null,"name":{"text":"Sleep"}},{"library":{"text":"WS2_32.dll"},"ordinal":115,"hint":null,"name":null}],"diagnostic":null}""")
        .On("pe-delay-imports", """{"status":"complete","next_offset":null,"records":[{"library":{"text":"ADVAPI32.dll"},"ordinal":null,"name":{"text":"DecryptFileW"}}],"diagnostic":null}""")
        .On("pe-exports", """{"status":"complete","next_offset":null,"records":[{"ordinal":1,"name":{"text":"rtlsdr_open"},"target_address":6442455040,"forwarder":null},{"ordinal":2,"name":{"text":"HeapAlloc"},"target_address":null,"forwarder":{"text":"NTDLL.RtlAllocateHeap"}},{"ordinal":7,"name":null,"target_address":6442491904,"forwarder":null}],"diagnostic":null}""");

    private static string HashFile(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    public static string Row(ulong address, string status, string pseudocode) =>
        string.Create(CultureInfo.InvariantCulture, $"0x{address:x}\t{status}\t{Convert.ToBase64String(Encoding.UTF8.GetBytes(pseudocode))}\t{{}}\n");

    public static string SweepReply(int exported, int pending = 0, string status = "partial") =>
        $$$"""{"exported":{{{exported}}},"status":"{{{status}}}","sweep":{"progress":{"discovery_status":"partial","unexplored_bytes":935,"pending":{{{pending}}} } } }""";
}
