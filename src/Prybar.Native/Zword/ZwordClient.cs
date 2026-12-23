using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Prybar.Core.Models;

namespace Prybar.Native.Zword;

/// <summary>Import and export tables read by zword. <see cref="Problems"/> says what is missing from them.</summary>
public sealed record ZwordTables
{
    public IReadOnlyList<NativeSymbol> Imports { get; init; } = [];
    public IReadOnlyList<NativeSymbol> Exports { get; init; } = [];
    public IReadOnlyList<string> Libraries { get; init; } = [];
    public IReadOnlyList<string> Problems { get; init; } = [];

    /// <summary>False when not even one table could be read, so empty lists mean "unknown", not "none".</summary>
    public bool AnyRead { get; init; }
}

/// <summary>Summary JSON of a finished sweep. The functions are in the exported file.</summary>
public sealed record ZwordSweepSummary
{
    /// <summary>Image that was analyzed: the binary itself, or the slice zword chose from a universal Mach-O file.</summary>
    public required string ImageId { get; init; }
    public string? SliceArchitecture { get; init; }
    public int Exported { get; init; }
    public int Pending { get; init; }
    public string DiscoveryStatus { get; init; } = "unknown";
    public long UnexploredBytes { get; init; }
}

/// <summary>What zword says about one function when asked directly.</summary>
public sealed record ZwordFunctionAnswer
{
    public required string Name { get; init; }
    public required string Address { get; init; }

    /// <summary>Null when that part could not be read; empty when zword read it and found none.</summary>
    public IReadOnlyList<string>? Callers { get; init; }
    public IReadOnlyList<string>? Callees { get; init; }
    public string? Pseudocode { get; init; }
    public string? PseudocodeStatus { get; init; }
    public IReadOnlyList<string> Problems { get; init; } = [];
}

/// <summary>
/// Reads zword's command line output into Prybar models. Zword is young and its output can change, so every reply is
/// checked and anything unexpected becomes an error message instead of an empty result.
/// </summary>
public sealed partial class ZwordClient(IZwordRunner runner, string storeDirectory, TimeSpan timeout)
{
    /// <summary>The only zword release this adapter has been tested with.</summary>
    public const string TestedVersion = "0.2.4";

    /// <summary>Error text when zword ran and answered that it has no such function.</summary>
    public const string FunctionNotFound = "zword knows no function with that name or address";

    // Zword rejects larger pages; the limit differs per command.
    private const int TablePageSize = 256;
    private const int FunctionPageSize = 128;
    private const int CallPageSize = 256;
    private const int MaxFragments = 64;
    private const int MaxPreparingRetries = 5;

    // pe-imports is always "partial" when the file also has a delay-load table, which is read separately here.
    private const string DelayLoadDiagnostic = "delay-load imports are outside this page's coverage";

    public static string? UntestedVersionNote(string version) => version == TestedVersion
        ? null
        : $"zword {version} has not been tested with Prybar (tested version: {TestedVersion}); check its results with care.";

    public async Task<(string? Version, string? Error)> GetVersionAsync(CancellationToken ct = default)
    {
        var result = await runner.RunAsync(["--version"], timeout, ct).ConfigureAwait(false);
        if (result.Failure is not null)
            return (null, result.Failure);
        if (result.ExitCode != 0)
            return (null, $"'zword --version' exited with code {result.ExitCode}: {FirstLine(result.Stderr)}");
        // The version also names the store folder, so only a plain version number is accepted.
        var match = VersionPattern().Match(result.Stdout);
        return match.Success ? (match.Groups["v"].Value, null) : (null, $"'zword --version' printed no version: {FirstLine(result.Stdout)}");
    }

    /// <summary>Copies the file into the store and returns its id, which is the file's SHA-256.</summary>
    public async Task<(string? BinaryId, string? Error)> ImportAsync(string binaryPath, CancellationToken ct = default)
    {
        Directory.CreateDirectory(storeDirectory);
        var (reply, error) = await QueryAsync(["import", "--store", storeDirectory, "--", binaryPath], ct).ConfigureAwait(false);
        if (error is not null)
            return (null, error);
        return Str(reply, "binary_id") is { Length: 64 } id ? (id, null) : (null, "zword import returned no binary id");
    }

    /// <summary>
    /// Decompiles every function into a new file at <paramref name="outputPath"/>. <c>FoundNothing</c> is true when
    /// zword read the file and saw no place where a function could start, which it reports with exit code 1.
    /// </summary>
    public async Task<(ZwordSweepSummary? Summary, string Json, string? Error, bool FoundNothing)> SweepAsync(string binaryId, string outputPath, CancellationToken ct = default)
    {
        var (reply, error) = await QueryAsync(["sweep-export", "--output", outputPath, "--store", storeDirectory, "--", binaryId], ct).ConfigureAwait(false);
        if (error is not null)
            return (null, string.Empty, error, TryLong(reply, "candidate_count", out var candidates) && candidates == 0);
        var summary = ParseSweepSummary(reply, binaryId);
        return summary is not null && File.Exists(outputPath)
            ? (summary, reply.GetRawText(), null, false)
            : (null, string.Empty, $"zword sweep-export wrote no functions (status {Str(reply, "status") ?? "missing"})", false);
    }

    /// <summary>Returns null unless zword reports that it exported rows; an interrupted sweep has <c>exported: null</c>.</summary>
    public static ZwordSweepSummary? ParseSweepSummary(JsonElement reply, string binaryId)
    {
        if (!TryLong(reply, "exported", out var exported))
            return null;
        var progress = Prop(Prop(reply, "sweep"), "progress");
        var selection = Prop(reply, "image_selection");
        TryLong(progress, "pending", out var pending);
        TryLong(progress, "unexplored_bytes", out var unexplored);
        return new ZwordSweepSummary
        {
            ImageId = Str(selection, "binary_id") ?? binaryId,
            SliceArchitecture = Str(selection, "architecture"),
            Exported = (int)exported,
            Pending = (int)pending,
            DiscoveryStatus = Str(progress, "discovery_status") ?? "unknown",
            UnexploredBytes = unexplored,
        };
    }

    /// <summary>Names zword knows for the first <paramref name="maxFunctions"/> functions of a finished sweep, by address.</summary>
    public async Task<(IReadOnlyDictionary<string, string> Names, string? Error)> ReadFunctionNamesAsync(string imageId, int maxFunctions, CancellationToken ct = default)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var (rows, error) = await ReadPagesAsync(["functions", imageId], "functions", FunctionPageSize, maxFunctions, requireComplete: false, ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            if (Address(row, "address") is { } address && SymbolName(row) is { Length: > 0 } name)
                names[address] = name;
        }
        return (names, error);
    }

    public async Task<ZwordTables> ReadTablesAsync(string imageId, BinaryFormat format, CancellationToken ct = default)
    {
        var isPe = format == BinaryFormat.Pe;
        var problems = new List<string>();
        var read = 0;

        async Task<List<JsonElement>> Read(string label, string[] command, string property)
        {
            var (rows, error) = await ReadPagesAsync(command, property, TablePageSize, int.MaxValue, requireComplete: true, ct).ConfigureAwait(false);
            if (error is null || rows.Count > 0)
                read++;
            if (error is not null)
                problems.Add($"{label} incomplete: {error}");
            return rows;
        }

        List<NativeSymbol> imports, exports;
        if (isPe)
        {
            imports = (await Read("Import table", ["pe-imports", imageId], "records").ConfigureAwait(false)).ConvertAll(PeImport);
            imports.AddRange((await Read("Delay-load import table", ["pe-delay-imports", imageId], "records").ConfigureAwait(false)).ConvertAll(PeImport));
            exports = (await Read("Export table", ["pe-exports", imageId], "records").ConfigureAwait(false)).ConvertAll(PeExport);
        }
        else
        {
            imports = (await Read("Import symbols", ["symbols", imageId, "--view", "imports"], "symbols").ConfigureAwait(false)).ConvertAll(Symbol);
            exports = (await Read("Export symbols", ["symbols", imageId, "--view", "exports"], "symbols").ConfigureAwait(false)).ConvertAll(Symbol);
        }

        return new ZwordTables
        {
            Imports = imports,
            Exports = exports,
            Libraries = imports.Select(i => i.Library).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Problems = problems,
            AnyRead = read > 0,
        };
    }

    /// <summary>
    /// Asks about one function by name or 0x address (anywhere inside the function). Returns
    /// <see cref="FunctionNotFound"/> when zword does not know it, which zword reports with exit code 0.
    /// </summary>
    public async Task<(ZwordFunctionAnswer? Answer, string? Error)> DescribeFunctionAsync(string binaryId, string nameOrAddress, CancellationToken ct = default)
    {
        var problems = new List<string>();
        var (callerRows, subject, callerGaps, callerError) = await ReadCallsAsync("callers", binaryId, nameOrAddress, ct).ConfigureAwait(false);
        var function = Prop(subject, "function");
        if (Str(function, "address") is not { } start || !ZwordSweepParser.TryParseAddress(start, out var address))
            return (null, callerError ?? FunctionNotFound);
        if (callerError is not null)
            problems.Add($"Callers incomplete: {callerError}");
        problems.AddRange(callerGaps);

        var fragmentOf = Str(Prop(subject, "fragment_of"), "address") is { } parent ? $" (part of {Label(Prop(subject, "fragment_of")) ?? parent})" : string.Empty;

        // MSVC splits one function into several unwind parts. Follow them, or their calls would be missing here.
        var callees = new List<(ulong? Address, string Label)>();
        var extents = new List<(ulong Start, ulong End)>();
        var pending = new Queue<string>([start]);
        var visited = new HashSet<string>(StringComparer.Ordinal) { start };
        var following = new HashSet<string>(StringComparer.Ordinal);
        var calleesRead = false;
        while (pending.TryDequeue(out var part))
        {
            var (rows, partSubject, gaps, error) = await ReadCallsAsync("callees", binaryId, part, ct).ConfigureAwait(false);
            // The code after a part is only a guess: it counts when zword says it is a part of the same function.
            if (following.Contains(part) && (Str(Prop(partSubject, "function"), "address") != part || Str(Prop(partSubject, "fragment_of"), "address") != start))
                continue;
            problems.AddRange(gaps);
            if (error is not null)
                problems.Add($"Callees incomplete: {error}");
            if (error is not null && rows.Count == 0)
                continue;
            calleesRead = true;
            if (part != start && Str(Prop(partSubject, "fragment_of"), "address") != start)
            {
                callees.Add((null, Label(Prop(partSubject, "function")) ?? part));
                continue;
            }
            if (Extent(Prop(partSubject, "function")) is { } extent)
            {
                extents.Add(extent);
                // A part can also be entered by falling through from the one before it, which no reference shows.
                var next = ZwordSweepParser.FormatAddress(extent.End);
                if (visited.Count <= MaxFragments && visited.Add(next))
                {
                    following.Add(next);
                    pending.Enqueue(next);
                }
            }
            foreach (var row in rows)
            {
                if (Str(row, "address") is { } target && IsFragment(row))
                {
                    // A jump proves what was only a guess, so such a part is asked about again.
                    if (visited.Contains(target) && !following.Remove(target))
                        continue;
                    if (visited.Count <= MaxFragments)
                    {
                        visited.Add(target);
                        pending.Enqueue(target);
                        continue;
                    }
                    problems.Add($"Callees incomplete: more than {MaxFragments} function parts");
                }
                if (Label(row) is { } label)
                    callees.Add((ZwordSweepParser.TryParseAddress(Str(row, "address"), out var to) ? to : null, label));
            }
        }

        var (code, codeError) = await QueryReadyAsync(["decompile", "--store", storeDirectory, "--", binaryId, start], ct).ConfigureAwait(false);
        var pseudocode = Str(code, "pseudocode");
        if (codeError is not null || pseudocode is null)
            problems.Add($"Pseudocode not available: {codeError ?? "zword returned none"}");
        else if (Prop(code, "complete_text").ValueKind != JsonValueKind.True)
            problems.Add("Pseudocode is cut: the function is longer than one zword reply.");

        // zword can print every line (status complete) while its underlying analysis stayed partial.
        var status = Str(code, "status");
        if (pseudocode is not null && status == "complete" && Str(code, "analysis_status") is { } analysis and not "complete")
            problems.Add($"zword's analysis behind the pseudocode is {analysis}; inferred arguments, types and indirect calls can be wrong.");

        return (new ZwordFunctionAnswer
        {
            Name = (SymbolName(function) ?? ZwordSweepParser.DefaultName(address)) + fragmentOf,
            Address = ZwordSweepParser.FormatAddress(address),
            Callers = callerError is not null && callerRows.Count == 0 ? null : Distinct(callerRows.Select(r => Label(r))),
            Callees = calleesRead ? Distinct(callees.Where(c => !IsInternalJump(c.Address)).Select(c => c.Label)) : null,
            Pseudocode = pseudocode,
            PseudocodeStatus = pseudocode is null ? null : status,
            Problems = problems.Distinct(StringComparer.Ordinal).ToList(),
        }, null);

        // A jump from one part back into the middle of another is not a call. A call to the start itself is recursion.
        bool IsInternalJump(ulong? target) => target is { } t && t != address && extents.Any(e => t >= e.Start && t < e.End);
    }

    private static List<string> Distinct(IEnumerable<string?> labels) => labels.OfType<string>().Distinct(StringComparer.Ordinal).ToList();

    private static (ulong Start, ulong End)? Extent(JsonElement function) =>
        ZwordSweepParser.TryParseAddress(Str(function, "address"), out var start) && ZwordSweepParser.TryParseAddress(Str(function, "end"), out var end)
            ? (start, end) : null;

    private static bool IsFragment(JsonElement row) =>
        Prop(row, "evidence") is { ValueKind: JsonValueKind.Array } evidence
        && evidence.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.String && e.GetString() == "unwind_fragment");

    /// <summary><c>library!name</c> for imports, the parent's name for a function part, else the name or sub_address.</summary>
    private static string? Label(JsonElement row)
    {
        var target = Prop(row, "fragment_of").ValueKind == JsonValueKind.Object ? Prop(row, "fragment_of") : row;
        var name = SymbolName(target) ?? (ZwordSweepParser.TryParseAddress(Str(target, "address"), out var address) ? ZwordSweepParser.DefaultName(address) : null);
        return name is not null && Str(target, "library") is { } library ? $"{library}!{name}" : name;
    }

    private async Task<(List<JsonElement> Rows, JsonElement Subject, IReadOnlyList<string> Gaps, string? Error)> ReadCallsAsync(string command, string binaryId, string target, CancellationToken ct)
    {
        var rows = new List<JsonElement>();
        JsonElement subject = default;
        var gaps = new List<string>();
        for (long offset = 0; ;)
        {
            var (reply, error) = await QueryReadyAsync(
                [command, "--detail", "full", "--limit", Text(CallPageSize), "--offset", Text(offset), "--store", storeDirectory, "--", binaryId, target], ct).ConfigureAwait(false);
            if (error is not null)
                return (rows, subject, gaps, error);
            subject = Prop(reply, "subject");
            gaps.AddRange(IndexGaps(reply).Except(gaps, StringComparer.Ordinal));
            if (Prop(reply, command) is not { ValueKind: JsonValueKind.Array } page)
                return (rows, subject, gaps, $"zword {command} reply has no '{command}' list");
            rows.AddRange(page.EnumerateArray());
            if (!TryLong(reply, "next_offset", out var next))
                return (rows, subject, gaps, null);
            if (next <= offset)
                return (rows, subject, gaps, $"zword {command} repeated page {offset}");
            offset = next;
        }
    }

    /// <summary>
    /// Why a partial callers or callees answer can miss calls. A partly decoded function index is normal for nearly
    /// every binary and gets a short note; a scan limit or unreadable functions means much more can be missing.
    /// </summary>
    private static List<string> IndexGaps(JsonElement reply)
    {
        var gaps = new List<string>();
        var index = Prop(reply, "reference_index");
        var completeness = Prop(index, "completeness");
        if (Prop(index, "decode_limit_reached").ValueKind == JsonValueKind.True)
            gaps.Add("Callers and callees are INCOMPLETE: zword hit its decoding limit and did not scan all functions.");
        if (Prop(index, "row_limit_reached").ValueKind == JsonValueKind.True)
            gaps.Add("Callers and callees are INCOMPLETE: zword hit its reference limit and dropped the rest.");
        if (TryLong(index, "unreadable_functions", out var unreadable) && unreadable > 0)
            gaps.Add($"Callers and callees are INCOMPLETE: zword could not read {Text(unreadable)} functions.");
        if (gaps.Count == 0 && Str(completeness, "state") is { } state and not ("complete" or "incomplete"))
            gaps.Add($"Callers and callees are INCOMPLETE: zword's reference index is {state} ({Prop(completeness, "bounded_by")}).");

        if (Prop(completeness, "reasons") is { ValueKind: JsonValueKind.Array } reasons)
        {
            foreach (var reason in reasons.EnumerateArray().Select(r => Str(r, "reason") ?? r.ToString()))
            {
                if (reason == "function_index_partial")
                    gaps.Add("Some code was not decoded, so a caller or callee can be missing.");
                else if (reason != "unreadable_functions")
                    gaps.Add($"Callers and callees are INCOMPLETE: {reason}.");
            }
        }
        if (gaps.Count == 0 && Str(reply, "status") == "partial")
            gaps.Add("zword marked the callers or callees as partial without a reason.");
        return gaps;
    }

    /// <summary>Reads pages until <c>next_offset</c> is null. Rows read before an error are kept and returned with it.</summary>
    private async Task<(List<JsonElement> Rows, string? Error)> ReadPagesAsync(string[] command, string property, int pageSize, int maxRows, bool requireComplete, CancellationToken ct)
    {
        var rows = new List<JsonElement>();
        string? incomplete = null;
        for (long offset = 0; ;)
        {
            var (reply, error) = await QueryAsync([.. command, "--limit", Text(pageSize), "--offset", Text(offset), "--store", storeDirectory], ct).ConfigureAwait(false);
            if (error is not null)
                return (rows, error);
            if (Prop(reply, property) is not { ValueKind: JsonValueKind.Array } page)
                return (rows, $"zword {command[0]} reply has no '{property}' list");
            rows.AddRange(page.EnumerateArray());

            var status = Str(reply, "status");
            var detail = Str(reply, "diagnostic") ?? Str(reply, "message") ?? "no detail";
            if (requireComplete && status != "complete" && detail != DelayLoadDiagnostic)
                incomplete ??= $"zword {command[0]} status is {status ?? "missing"}: {detail}";
            if (!TryLong(reply, "next_offset", out var next) || rows.Count >= maxRows)
                return (rows, incomplete);
            if (next <= offset)
                return (rows, $"zword {command[0]} repeated page {offset}");
            offset = next;
        }
    }

    /// <summary>Runs a one-function question, repeating it while zword is still building its index.</summary>
    private async Task<(JsonElement Reply, string? Error)> QueryReadyAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var budget = Text((long)Math.Clamp(timeout.TotalMilliseconds / 2, 1000, 60_000));
        IReadOnlyList<string> command = [arguments[0], "--budget-ms", budget, .. arguments.Skip(1)];
        for (var attempt = 0; attempt < MaxPreparingRetries; attempt++)
        {
            var (reply, error) = await QueryAsync(command, ct).ConfigureAwait(false);
            if (error is not null)
                return (default, error);
            switch (Str(reply, "status"))
            {
                case "complete" or "partial":
                    return (reply, null);
                case "not_found":
                    return (default, FunctionNotFound);
                case "preparing":
                    continue;
                case var status:
                    return (default, $"zword {arguments[0]} answered {status ?? "without a status"}: {Str(reply, "message") ?? "no detail"}");
            }
        }
        return (default, $"zword {arguments[0]} was still preparing its index; run the command again");
    }

    private async Task<(JsonElement Reply, string? Error)> QueryAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var result = await runner.RunAsync(arguments, timeout, ct).ConfigureAwait(false);
        if (result.Failure is not null)
            return (default, result.Failure);

        JsonElement reply = default;
        try
        {
            using var doc = JsonDocument.Parse(result.Stdout);
            reply = doc.RootElement.Clone();
        }
        catch (JsonException) when (result.ExitCode != 0)
        {
            // No JSON to explain the failure; report the exit code and stderr below.
        }
        catch (JsonException ex)
        {
            return (default, $"zword {arguments[0]} printed unreadable JSON: {ex.Message}");
        }

        return result.ExitCode == 0
            ? (reply, null)
            : (reply, $"zword {arguments[0]} exited with code {result.ExitCode}: {Str(reply, "message") ?? FirstLine(result.Stderr)}");
    }

    private static NativeSymbol PeImport(JsonElement row)
    {
        var library = Str(Prop(row, "library"), "text") ?? "unknown";
        return new NativeSymbol
        {
            Name = Str(Prop(row, "name"), "text") ?? $"{library}#{OrdinalText(row)}",
            Library = library,
        };
    }

    private static NativeSymbol PeExport(JsonElement row) => new()
    {
        Name = Str(Prop(row, "name"), "text") ?? $"#{OrdinalText(row)}",
        Address = TryULong(row, "target_address", out var address) ? address : null,
        ForwardsTo = Str(Prop(row, "forwarder"), "text") ?? Str(row, "forwarder"),
    };

    private static NativeSymbol Symbol(JsonElement row) => new()
    {
        Name = Str(row, "name") ?? "(unnamed)",
        Library = Str(row, "library"),
        Address = TryULong(row, "address", out var address) ? address : null,
    };

    private static string OrdinalText(JsonElement row) => TryLong(row, "ordinal", out var ordinal) ? Text(ordinal) : "?";

    private static string? Address(JsonElement row, string name) => TryULong(row, name, out var address) ? ZwordSweepParser.FormatAddress(address) : null;

    private static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    private static string? Str(JsonElement e, string name) =>
        Prop(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    /// <summary>The name of a function row, unless it is an ARM mapping symbol, which marks code or data and names nothing.</summary>
    private static string? SymbolName(JsonElement row) => Str(row, "name") is { } name && !MappingSymbol().IsMatch(name) ? name : null;

    private static bool TryLong(JsonElement e, string name, out long value)
    {
        value = 0;
        return Prop(e, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out value);
    }

    private static bool TryULong(JsonElement e, string name, out ulong value)
    {
        value = 0;
        return Prop(e, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetUInt64(out value);
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no output";

    [GeneratedRegex(@"^\$[atdx](\.|$)", RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant)]
    private static partial Regex MappingSymbol();

    [GeneratedRegex(@"\bzword (?<v>\d+(\.\d+)+[0-9A-Za-z.+-]*)", RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
}
