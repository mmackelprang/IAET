using Prybar.Core.Models;

namespace Prybar.Native;

/// <summary>Keeps what an engine found in an earlier run when a new run of the same bytes did not find it.</summary>
public static class EarlierResults
{
    private const string Marker = "From an earlier run of Prybar on the same bytes";
    private const string FormerMarker = "From an earlier run of IAET on the same bytes";
    private static readonly string[] EngineProviders = ["zword", "ghidra"];

    public static NativeBinaryInfo Keep(NativeBinaryInfo? earlier, NativeBinaryInfo fresh)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        if (earlier is null || earlier.Sha256 != fresh.Sha256)
            return fresh;
        fresh = KeepPseudocode(earlier, fresh);

        var keepFunctions = earlier.Functions.Count > 0 && NativeBinaryAnalyzer.FunctionEngine(fresh) is null;
        // Export types depend on the function starts, so tables stay with the functions they were read with.
        var keepTables = earlier.Evidence.Any(IsTables) && (keepFunctions || !fresh.Evidence.Any(IsTables));
        if (!keepFunctions && !keepTables)
            return fresh;

        var kept = earlier.Evidence
            .Where(e => (keepTables && IsTables(e)) || (keepFunctions && IsFunctions(e)))
            .Select(e => e with { Limitations = e.Limitations.Where(l => l != FormerMarker).Append(Marker).Distinct(StringComparer.Ordinal).ToList() })
            .ToList();
        var gaps = keepFunctions ? fresh.Engine?.Gaps ?? [] : [];
        var limitations = fresh.Limitations
            .Where(l => !keepTables || !l.Contains(NativeBinaryAnalyzer.TablesNotRead, StringComparison.Ordinal))
            .Except(gaps.Select(g => g.Limitation), StringComparer.Ordinal)
            .ToList();
        // One statement, because "not recovered" next to functions reads like a contradiction.
        var what = keepFunctions ? $"Functions ({earlier.Functions.Count}, by {NativeBinaryAnalyzer.FunctionEngine(earlier)})" : null;
        var tables = keepTables ? "import and export tables" : null;
        var subject = what is null ? "Import and export tables" : tables is null ? what : $"{what} and {tables}";
        var reasons = string.Join(' ', gaps.Select(g => g.Reason).OfType<string>()
            // Functions that were found speak against this statement.
            .Where(r => r != NativeBinaryAnalyzer.NoCode).Select(r => r.EndsWith('.') ? r : r + "."));
        limitations.Add($"{subject} are from an earlier run on the same bytes."
            + (keepFunctions ? $" A later run did not recover them again{(reasons.Length > 0 ? ": " + reasons : ".")}" : string.Empty));
        limitations.AddRange(kept.SelectMany(e => e.Limitations).Where(l => l != Marker).Distinct(StringComparer.Ordinal).Except(limitations, StringComparer.Ordinal).ToList());

        var result = fresh with
        {
            Evidence = [.. fresh.Evidence.Where(e => !keepTables || !IsTables(e)), .. kept],
            Providers = fresh.Providers.Union(kept.Select(e => e.Provider), StringComparer.Ordinal).ToList(),
            Limitations = limitations,
        };
        if (keepTables)
            result = result with { Imports = earlier.Imports, Exports = earlier.Exports, NeededLibraries = earlier.NeededLibraries, JniBindings = earlier.JniBindings };
        if (keepFunctions)
        {
            result = result with
            {
                Functions = earlier.Functions,
                FunctionTotal = earlier.FunctionTotal,
                // The question an engine failure raises is answered by the functions that were kept.
                Unknowns = fresh.Unknowns.Where(u => u.Source != "decompiler" && !EngineProviders.Contains(u.Source, StringComparer.Ordinal)).ToList(),
            };
        }
        return result;
    }

    /// <summary>
    /// A run without <c>--decompile</c> lists functions without their code. It must not remove the code that the same
    /// engine wrote before.
    /// </summary>
    private static NativeBinaryInfo KeepPseudocode(NativeBinaryInfo earlier, NativeBinaryInfo fresh)
    {
        if (!fresh.Limitations.Contains(EngineRun.NoPseudocode) || NativeBinaryAnalyzer.FunctionEngine(fresh) is not { } engine || engine != NativeBinaryAnalyzer.FunctionEngine(earlier))
            return fresh;
        var code = new Dictionary<string, NativeFunction>(StringComparer.Ordinal);
        foreach (var function in earlier.Functions.Where(f => f.Pseudocode is not null))
            code.TryAdd(function.EntryAddress, function);
        // The status belongs to the code it was given for.
        var functions = fresh.Functions
            .Select(f => f.Pseudocode is null && code.TryGetValue(f.EntryAddress, out var old) ? f with { Pseudocode = old.Pseudocode, Status = old.Status } : f)
            .ToList();
        var kept = functions.Count(f => f.Pseudocode is not null);
        if (kept == 0)
            return fresh;
        var note = $"The pseudocode of {kept} of {functions.Count} functions is from an earlier run on the same bytes; the last run did not ask for it.";
        return fresh with
        {
            Functions = functions,
            Limitations = Replace(fresh.Limitations),
            Evidence = fresh.Evidence.Select(e => e with { Limitations = Replace(e.Limitations) }).ToList(),
        };

        List<string> Replace(IReadOnlyList<string> limitations) => limitations.Select(l => l == EngineRun.NoPseudocode ? note : l).ToList();
    }

    /// <summary>Only for PE and Mach-O; ELF tables are read by Prybar itself in every run.</summary>
    private static bool IsTables(Evidence e) => e.Provider == "zword" && e.Kind == EvidenceKind.Observation;

    private static bool IsFunctions(Evidence e) => e.Kind == EvidenceKind.Derivation && EngineProviders.Contains(e.Provider, StringComparer.Ordinal);
}
