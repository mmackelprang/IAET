using System.Text;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Export;
using Prybar.Native;
using Prybar.Native.Zword;

namespace Prybar.Cli.Commands;

/// <summary>
/// Builds function dossiers for <c>prybar native function</c>: what knowledge stores, plus what zword answers on demand
/// for the parts that are not stored. Every part names the engine it came from.
/// </summary>
/// <param name="projectDirectory">The project.</param>
/// <param name="zword">Runs zword; null when it is not available.</param>
/// <param name="zwordMissing">Why it is not.</param>
/// <param name="timeout">For one zword command.</param>
/// <param name="hide">Hides credentials, given what a text is and the text, as <see cref="Export.TrafficRedactor.RedactFound"/> does.</param>
internal sealed class NativeFunctionLookup(string projectDirectory, IZwordRunner? zword, string? zwordMissing, TimeSpan timeout, Func<string, string, string>? hide = null)
{
    private readonly List<string> _notes = [];
    private readonly List<string> _misses = [];
    private readonly Dictionary<string, ZwordClient?> _clients = new(StringComparer.Ordinal);

    /// <summary>Why something could not be looked up.</summary>
    public IReadOnlyList<string> Notes => _notes;

    /// <summary>One line per searched binary without a match, saying whether that settles the question.</summary>
    public IReadOnlyList<string> Misses => _misses;

    /// <summary>Whether the name is one of a .NET type, whose source the misses name.</summary>
    public bool IsType { get; private set; }

    public async Task<IReadOnlyList<string>> FindAsync(IReadOnlyList<NativeBinaryInfo> binaries, string nameOrAddress, string? binaryFilter, CancellationToken ct)
    {
        var dossiers = new List<string>();
        foreach (var binary in binaries.Where(b => binaryFilter is null || Path.GetFileName(b.Path).Equals(binaryFilter, StringComparison.OrdinalIgnoreCase)))
        {
            // Without stored functions zword can still answer when it could at least read the file.
            var fromZword = (NativeBinaryAnalyzer.FunctionEngine(binary) ?? binary.Providers.FirstOrDefault(p => p == "zword")) == "zword";
            var stored = binary.Functions.Where(f => Matches(f, nameOrAddress)).ToList();
            foreach (var function in stored)
            {
                // Engines can place an image at different base addresses, so a Ghidra function is asked for by name.
                ZwordFunctionAnswer? answer = null;
                if (fromZword || function.Pseudocode is null)
                    (answer, _) = await AskAsync(binary, fromZword ? function.EntryAddress : function.Name, reportUnknownFunction: true, ct).ConfigureAwait(false);
                dossiers.Add(Render(binary, function, answer, hide));
            }
            if (stored.Count > 0)
                continue;

            var types = DotNetTypeSource.Find(projectDirectory, binary, nameOrAddress, ct);
            if (types.Count > 0)
            {
                IsType = true;
                _misses.AddRange(types);
                continue;
            }

            // The stored list can be truncated, and an address inside a function matches no stored start.
            var (found, zwordAnswered) = fromZword
                ? await AskAsync(binary, ToAddress(nameOrAddress), reportUnknownFunction: false, ct).ConfigureAwait(false)
                : (null, false);
            if (found is not null)
                dossiers.Add(Render(binary, binary.Functions.FirstOrDefault(f => Matches(f, found.Address)), found, hide));
            else
                _misses.Add(DescribeMiss(binary, nameOrAddress, fromZword, zwordAnswered));
        }
        return dossiers;
    }

    private static bool Matches(NativeFunction function, string nameOrAddress) =>
        function.Name.Equals(nameOrAddress, StringComparison.OrdinalIgnoreCase) || function.EntryAddress.Equals(nameOrAddress, StringComparison.OrdinalIgnoreCase);

    /// <summary><c>sub_1800030e0</c> is a label made from the address, not a symbol zword can look up.</summary>
    private static string ToAddress(string name) =>
        name.StartsWith("sub_", StringComparison.OrdinalIgnoreCase) && ZwordSweepParser.TryParseAddress("0x" + name[4..], out var address)
            ? ZwordSweepParser.FormatAddress(address) : name;

    private static string DescribeMiss(NativeBinaryInfo binary, string name, bool fromZword, bool zwordAnswered)
    {
        var file = Path.GetFileName(binary.Path);
        var stored = binary.Functions.Count;
        if (zwordAnswered)
            return $"{file}: no function named '{name}' (zword knows no such name or address).";
        if (stored == 0)
            return $"{file}: '{name}' not found, because no functions are stored for this binary{(fromZword ? " and zword could not be asked" : string.Empty)}.";

        var truncated = binary.FunctionTotal > stored;
        var count = truncated ? $"{stored} of {binary.FunctionTotal}" : $"{stored}";
        if (fromZword)
            return $"{file}: '{name}' is not in the stored list ({count} functions stored), and zword could not be asked, so it may still exist.";
        return truncated
            ? $"{file}: '{name}' is not in the stored list ({count} functions stored). Re-run `prybar native analyze` with a higher --max-functions."
            : $"{file}: no function named '{name}' ({count} functions stored).";
    }

    /// <summary><c>Answered</c> is true when zword replied, also when the reply was that it knows no such function.</summary>
    private async Task<(ZwordFunctionAnswer? Answer, bool Answered)> AskAsync(NativeBinaryInfo binary, string nameOrAddress, bool reportUnknownFunction, CancellationToken ct)
    {
        if (!_clients.TryGetValue(binary.Path, out var client))
        {
            client = await OpenAsync(binary, ct).ConfigureAwait(false);
            _clients[binary.Path] = client;
        }
        if (client is null)
            return (null, false);

        var (answer, error) = await client.DescribeFunctionAsync(binary.Sha256, nameOrAddress, ct).ConfigureAwait(false);
        // "Not in this binary" is the normal case when several binaries are searched.
        if (error is not null && (reportUnknownFunction || error != ZwordClient.FunctionNotFound))
            _notes.Add($"{Path.GetFileName(binary.Path)}: {error}");
        return (answer, answer is not null || error == ZwordClient.FunctionNotFound);
    }

    private async Task<ZwordClient?> OpenAsync(NativeBinaryInfo binary, CancellationToken ct)
    {
        var fileName = Path.GetFileName(binary.Path);
        var path = Path.Combine(projectDirectory, binary.Path);
        if (zword is null)
        {
            _notes.Add($"{fileName}: showing stored data only. {zwordMissing}");
            return null;
        }
        if (!File.Exists(path))
        {
            _notes.Add($"{fileName}: showing stored data only, because {binary.Path} no longer exists.");
            return null;
        }

        var workDirectory = Path.Combine(projectDirectory, "native", "work");
        var (version, error) = await new ZwordClient(zword, workDirectory, timeout).GetVersionAsync(ct).ConfigureAwait(false);
        if (version is not null)
        {
            if (ZwordClient.UntestedVersionNote(version) is { } note)
                _notes.Add(note);
            var client = new ZwordClient(zword, NativeBinaryAnalyzer.ZwordStorePath(workDirectory, version), timeout);
            (var id, error) = await client.ImportAsync(path, ct).ConfigureAwait(false);
            if (id == binary.Sha256)
                return client;
            error ??= $"{binary.Path} changed since it was analyzed; run `prybar native analyze` again";
        }
        _notes.Add($"{fileName}: showing stored data only. {error}");
        return null;
    }

    /// <summary>Calls the pseudocode shows and zword's list does not have, for example through a pointer zword resolved.</summary>
    private static List<string> CallsOnlyInPseudocode(NativeBinaryInfo binary, string functionName, ZwordFunctionAnswer? answer)
    {
        if (answer?.Pseudocode is null)
            return [];
        var listed = (answer.Callees ?? []).Append(functionName.Split(' ')[0]).Select(Plain).ToHashSet(StringComparer.Ordinal);
        return ZwordSweepParser.ExtractCalls(answer.Pseudocode).Where(call => !IsListed(call) && !IsNotation(call)).ToList();

        // C++ names are listed in their mangled form, which contains the plain name.
        bool IsListed(string call) => listed.Contains(Plain(call))
            || (call.Contains("::", StringComparison.Ordinal) && listed.Any(l => l.Contains(call[(call.LastIndexOf(':') + 1)..], StringComparison.Ordinal)));

        // Names like __rotate_left16 and zw_divsd stand for an instruction, unless the binary has a symbol of that name.
        bool IsNotation(string call) => (call.StartsWith("__", StringComparison.Ordinal) || call.StartsWith("zw_", StringComparison.Ordinal))
            && !binary.Imports.Concat(binary.Exports).Any(s => Plain(s.Name) == Plain(call))
            && !binary.Functions.Any(f => Plain(f.Name) == Plain(call));
    }

    /// <summary>A name without library, version suffix and leading underscores, which the list and the pseudocode write differently.</summary>
    private static string Plain(string label)
    {
        var name = label[(label.LastIndexOf('!') + 1)..];
        var at = name.IndexOf('@', 1 <= name.Length ? 1 : 0);
        return (at > 0 ? name[..at] : name).TrimStart('_');
    }

    internal static string Render(NativeBinaryInfo binary, NativeFunction? stored, ZwordFunctionAnswer? answer, Func<string, string, string>? hide = null)
    {
        var isHiding = hide is not null;
        hide ??= (_, text) => text;
        var engine = NativeCommand.EngineLabel(NativeBinaryAnalyzer.FunctionEngine(binary));
        // Zword's stored entries never hold callers or callees, so an empty list there means "not asked".
        var callsStored = stored is not null && engine != "zword";
        var name = stored is not null && answer?.Name.Contains(" (part of ", StringComparison.Ordinal) != true ? stored.Name : answer?.Name ?? stored!.Name;

        var sb = new StringBuilder();
        var details = new List<string> { hide("name", Path.GetFileName(binary.Path)) };
        if (stored?.Size > 0)
            details.Add($"{stored.Size} bytes");
        if (stored?.IsThunk == true)
            details.Add("thunk");
        if (stored?.IsExternal == true)
            details.Add("external");
        Line($"## {hide("name", name)} @ {stored?.EntryAddress ?? answer!.Address}  ({string.Join(", ", details)})");
        // Ghidra says nothing about calls it could not resolve; for zword the pseudocode shows whether there are any.
        var unresolved = callsStored || answer?.Pseudocode is null ? "; indirect calls are not followed"
            : ZwordSweepParser.HasIndirectCalls(answer.Pseudocode) ? "; the pseudocode has indirect calls, whose targets are not known" : string.Empty;
        var unlisted = callsStored ? [] : CallsOnlyInPseudocode(binary, name, answer);
        AppendCalls("Callers", callsStored ? stored!.Callers : answer?.Callers, "; calls through pointers and tables are not covered");
        AppendCalls("Callees", callsStored ? stored!.Callees : answer?.Callees is null && unlisted.Count == 0 ? null : [.. answer?.Callees ?? [], .. unlisted.Select(c => c + " (from the pseudocode)")], unresolved);

        var pseudocode = answer?.Pseudocode ?? stored?.Pseudocode;
        var strings = stored?.ReferencedStrings ?? ZwordSweepParser.ExtractStrings(answer?.Pseudocode ?? string.Empty);
        if (isHiding)
            strings = TrafficRedactor.RedactNamed(strings, pseudocode);
        if (strings.Count > 0)
        {
            Line("Strings:");
            foreach (var s in strings)
                Line($"  \"{CStringEscapes.Encode(hide("string", s))}\"");
        }
        var jni = binary.JniBindings.FirstOrDefault(j => j.Symbol.Equals(name, StringComparison.Ordinal));
        if (jni is not null)
            Line($"JNI: {hide("name", $"{jni.JavaClass}.{jni.JavaMethod}{(jni.Signature is null ? string.Empty : $" ({jni.Signature})")}")}");
        Line(string.Empty);

        // A stored copy is capped, so the text zword just returned is preferred when there is one.
        sb.AppendLine(TerminalText.Escape(pseudocode is null ? null : hide("source", pseudocode), keepLines: true) is { Length: > 0 } code ? code : "(no pseudocode — re-run `prybar native analyze --decompile`)");
        Line(string.Empty);

        var status = answer?.Pseudocode is not null ? answer.PseudocodeStatus : stored?.Status;
        if (pseudocode is not null && status is not null and not "complete")
            Line($"Warning: decompilation status is {status}; the pseudocode does not cover everything the function does.");
        if (unlisted.Count > 0)
            Line($"Limitation: zword's list of callees lacks {unlisted.Count} that its pseudocode shows; they are marked above.");
        foreach (var problem in answer?.Problems ?? [])
            Line($"Limitation: {hide("note", problem)}");

        var engines = new List<string>();
        if (stored is not null)
            engines.Add($"{engine} (stored)");
        if (answer is not null)
            engines.Add("zword (asked now)");
        Line($"Evidence: static decompilation by {string.Join(" and ", engines)}; resolved calls only, no runtime confirmation.");
        return sb.ToString();

        void Line(string text) => sb.AppendLine(TerminalText.Escape(text));

        void AppendCalls(string label, IReadOnlyList<string>? calls, string whenNone) => Line(calls is null
            ? $"{label}: not known (zword was not able to answer)"
            : $"{label} ({calls.Count}): {(calls.Count == 0 ? "none found" + whenNone : string.Join(", ", calls.Select(c => hide("name", c))))}");
    }
}
