using System.Text;
using Iaet.Core.Models;
using Iaet.Native;
using Iaet.Native.Zword;

namespace Iaet.Cli.Commands;

/// <summary>
/// Builds function dossiers for <c>iaet native function</c>: what knowledge stores, plus what zword answers on demand
/// for the parts that are not stored. Every part names the engine it came from.
/// </summary>
internal sealed class NativeFunctionLookup(string projectDirectory, IZwordRunner? zword, string? zwordMissing, TimeSpan timeout)
{
    private readonly List<string> _notes = [];
    private readonly Dictionary<string, ZwordClient?> _clients = new(StringComparer.Ordinal);

    /// <summary>Why something could not be looked up.</summary>
    public IReadOnlyList<string> Notes => _notes;

    public async Task<IReadOnlyList<string>> FindAsync(IReadOnlyList<NativeBinaryInfo> binaries, string nameOrAddress, string? binaryFilter, CancellationToken ct)
    {
        var dossiers = new List<string>();
        foreach (var binary in binaries.Where(b => binaryFilter is null || Path.GetFileName(b.Path).Equals(binaryFilter, StringComparison.OrdinalIgnoreCase)))
        {
            var fromZword = NativeBinaryAnalyzer.FunctionEngine(binary) == "zword";
            var stored = binary.Functions.Where(f => Matches(f, nameOrAddress)).ToList();
            foreach (var function in stored)
            {
                // Engines can place an image at different base addresses, so a Ghidra function is asked for by name.
                var answer = fromZword || function.Pseudocode is null
                    ? await AskAsync(binary, fromZword ? function.EntryAddress : function.Name, reportUnknownFunction: true, ct).ConfigureAwait(false)
                    : null;
                dossiers.Add(Render(binary, function, answer));
            }

            // The stored list can be truncated, and an address inside a function matches no stored start.
            if (stored.Count == 0 && fromZword
                && await AskAsync(binary, nameOrAddress, reportUnknownFunction: false, ct).ConfigureAwait(false) is { } found)
            {
                dossiers.Add(Render(binary, binary.Functions.FirstOrDefault(f => Matches(f, found.Address)), found));
            }
        }
        return dossiers;
    }

    private static bool Matches(NativeFunction function, string nameOrAddress) =>
        function.Name.Equals(nameOrAddress, StringComparison.OrdinalIgnoreCase) || function.EntryAddress.Equals(nameOrAddress, StringComparison.OrdinalIgnoreCase);

    private async Task<ZwordFunctionAnswer?> AskAsync(NativeBinaryInfo binary, string nameOrAddress, bool reportUnknownFunction, CancellationToken ct)
    {
        if (!_clients.TryGetValue(binary.Path, out var client))
        {
            client = await OpenAsync(binary, ct).ConfigureAwait(false);
            _clients[binary.Path] = client;
        }
        if (client is null)
            return null;

        var (answer, error) = await client.DescribeFunctionAsync(binary.Sha256, nameOrAddress, ct).ConfigureAwait(false);
        // "Not in this binary" is the normal case when several binaries are searched.
        if (error is not null && (reportUnknownFunction || error != ZwordClient.FunctionNotFound))
            _notes.Add($"{Path.GetFileName(binary.Path)}: {error}");
        return answer;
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
            error ??= $"{binary.Path} changed since it was analyzed; run `iaet native analyze` again";
        }
        _notes.Add($"{fileName}: showing stored data only. {error}");
        return null;
    }

    internal static string Render(NativeBinaryInfo binary, NativeFunction? stored, ZwordFunctionAnswer? answer)
    {
        var engine = NativeCommand.EngineLabel(NativeBinaryAnalyzer.FunctionEngine(binary));
        // Zword's stored entries never hold callers or callees, so an empty list there means "not asked".
        var callsStored = stored is not null && engine != "zword";
        var name = stored is not null && answer?.Name.Contains(" (part of ", StringComparison.Ordinal) != true ? stored.Name : answer?.Name ?? stored!.Name;

        var sb = new StringBuilder();
        var details = new List<string> { Path.GetFileName(binary.Path) };
        if (stored?.Size > 0)
            details.Add($"{stored.Size} bytes");
        if (stored?.IsThunk == true)
            details.Add("thunk");
        if (stored?.IsExternal == true)
            details.Add("external");
        Line($"## {name} @ {stored?.EntryAddress ?? answer!.Address}  ({string.Join(", ", details)})");
        AppendCalls("Callers", callsStored ? stored!.Callers : answer?.Callers);
        AppendCalls("Callees", callsStored ? stored!.Callees : answer?.Callees);

        var strings = stored?.ReferencedStrings ?? ZwordSweepParser.ExtractStrings(answer?.Pseudocode ?? string.Empty);
        if (strings.Count > 0)
        {
            Line("Strings:");
            foreach (var s in strings)
                Line($"  \"{s}\"");
        }
        var jni = binary.JniBindings.FirstOrDefault(j => j.Symbol.Equals(name, StringComparison.Ordinal));
        if (jni is not null)
            Line($"JNI: {jni.JavaClass}.{jni.JavaMethod}{(jni.Signature is null ? string.Empty : $" ({jni.Signature})")}");
        Line(string.Empty);

        // A stored copy is capped, so the text zword just returned is preferred when there is one.
        var pseudocode = answer?.Pseudocode ?? stored?.Pseudocode;
        Line(pseudocode ?? "(no pseudocode — re-run `iaet native analyze --decompile`)");
        Line(string.Empty);

        var status = answer?.Pseudocode is not null ? answer.PseudocodeStatus : stored?.Status;
        if (pseudocode is not null && status is not null and not "complete")
            Line($"Warning: decompilation status is {status}; the pseudocode does not cover everything the function does.");
        foreach (var problem in answer?.Problems ?? [])
            Line($"Limitation: {problem}");

        var engines = new List<string>();
        if (stored is not null)
            engines.Add($"{engine} (stored)");
        if (answer is not null)
            engines.Add("zword (asked now)");
        Line($"Evidence: static decompilation by {string.Join(" and ", engines)}; resolved calls only, no runtime confirmation.");
        return sb.ToString();

        void Line(string text) => sb.AppendLine(text);

        void AppendCalls(string label, IReadOnlyList<string>? calls) => Line(calls is null
            ? $"{label}: not known (zword was not able to answer)"
            : $"{label} ({calls.Count}): {(calls.Count == 0 ? "none found; indirect calls are not followed" : string.Join(", ", calls))}");
    }
}
