using Prybar.Core.Models;
using Prybar.Native.Ghidra;

namespace Prybar.Native;

/// <summary>Keeps what an engine found in an earlier run when a new run of the same bytes did not find it.</summary>
public static class EarlierResults
{
    // These texts, except StoppedEarly, are stored in knowledge and compared later; do not reword.
    internal const string Marker = "From an earlier run of Prybar on the same bytes";
    internal const string FormerMarker = "From an earlier run of IAET on the same bytes";
    internal const string OtherNames = " Names in it can differ, because only one of the two runs used the debug file.";
    internal const string StoppedEarly = " In a later run Ghidra stopped its analysis at the time limit, so those functions, which can be incomplete, were not taken. " + EngineRun.MoreTime;
    internal const string CodeNote = "The pseudocode of ";
    internal const string CodeTimedOut = " Ghidra had stopped that analysis at the time limit.";
    internal const string CodeFromEarlier = " is from an earlier run on the same bytes; the last run did not ask for it.";
    private static readonly string[] EngineProviders = ["zword", "ghidra"];

    public static NativeBinaryInfo Keep(NativeBinaryInfo? earlier, NativeBinaryInfo fresh)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        if (earlier is null || earlier.Sha256 != fresh.Sha256)
            return fresh;

        // Zword only stood in for Ghidra, whose earlier functions of the same bytes are better. So are functions with the
        // names of the debug file. But code that was asked for is worth more than functions without any, and a run to the
        // end is worth more than one that Ghidra stopped at the time limit.
        var onlyFreshHasCode = fresh.Functions.Any(f => f.Pseudocode is not null) && earlier.Functions.All(f => f.Pseudocode is null);
        var standIn = fresh.Engine?.ZwordStoodIn == true && NativeBinaryAnalyzer.FunctionEngine(fresh) == "zword";
        var lostDebugFile = !standIn && fresh.Engine?.GhidraRuledOut == false && fresh.Functions.Count > 0
            && UsedDebugFile(earlier) && !UsedDebugFile(fresh) ? fresh : null;
        var stoppedEarly = TimedOut(fresh) && !TimedOut(earlier);
        var ghidraStays = (standIn || stoppedEarly || lostDebugFile is not null) && !onlyFreshHasCode && (!TimedOut(earlier) || TimedOut(fresh)) && NativeBinaryAnalyzer.FunctionEngine(earlier) == "ghidra";
        fresh = ghidraStays ? WithoutFunctions(fresh) : KeepPseudocode(earlier, fresh);

        var keepFunctions = earlier.Functions.Count > 0 && NativeBinaryAnalyzer.FunctionEngine(fresh) is null;
        // Export types depend on the function starts, so tables stay with the functions they were read with. Otherwise the
        // types are set again below.
        var keepTables = earlier.Evidence.Any(IsTables) && ((keepFunctions && !ghidraStays) || !fresh.Evidence.Any(IsTables));
        if (!keepFunctions && !keepTables)
            return fresh;

        // Advice to look for a file that is there by now would be wrong.
        var foundSince = keepFunctions && earlier.DebugFile?.State == DebugFileState.NotFound && fresh.DebugFile?.State is DebugFileState.Used or DebugFileState.NotUsed or DebugFileState.Refused
            ? fresh.DebugFile : null;
        IEnumerable<string> Current(IEnumerable<string> notes) => foundSince is null || !notes.Any(IsNotFound) ? notes
            : [.. notes.Where(l => !IsNotFound(l)), $"{RecordedDebugFile.NoteStart}{foundSince.Name} was found since. These functions were made without it.", .. new[] { fresh.Engine?.DebugFileNote }.OfType<string>()];

        var kept = earlier.Evidence
            .Where(e => (keepTables && IsTables(e)) || (keepFunctions && IsFunctions(e)))
            .Select(e => e with { Limitations = Current(e.Limitations).Where(l => l != FormerMarker).Append(Marker).Distinct(StringComparer.Ordinal).ToList() })
            .ToList();
        var gaps = keepFunctions ? fresh.Engine?.Gaps ?? [] : [];
        var limitations = fresh.Limitations
            .Where(l => !keepTables || !l.Contains(NativeBinaryAnalyzer.TablesNotRead, StringComparison.Ordinal))
            .Except(gaps.Select(g => g.Limitation), StringComparer.Ordinal)
            .ToList();
        var whyPoorer = (lostDebugFile is null ? string.Empty : WhyPoorer(lostDebugFile)) + (stoppedEarly ? StoppedEarly : string.Empty);
        // One statement, because "not recovered" next to functions reads like a contradiction.
        var what = keepFunctions ? $"Functions ({earlier.Functions.Count}, by {NativeBinaryAnalyzer.FunctionEngine(earlier)})" : null;
        var tables = keepTables ? "import and export tables" : null;
        var subject = what is null ? "Import and export tables" : tables is null ? what : $"{what} and {tables}";
        var reasons = string.Join(' ', gaps.Select(g => g.Reason).OfType<string>()
            // Functions that were found speak against this statement.
            .Where(r => r != NativeBinaryAnalyzer.NoCode).Select(r => r.EndsWith('.') ? r : r + "."));
        limitations.Add($"{subject} are from an earlier run on the same bytes."
            + (!keepFunctions ? string.Empty : ghidraStays && whyPoorer.Length > 0 ? whyPoorer + (reasons.Length > 0 ? " " + reasons : string.Empty) : $" A later run did not recover them again{(reasons.Length > 0 ? ": " + reasons : ".")}"));
        limitations.AddRange(kept.SelectMany(e => e.Limitations).Where(l => l != Marker).Distinct(StringComparer.Ordinal).Except(limitations, StringComparer.Ordinal).ToList());

        var result = fresh with
        {
            Evidence = [.. fresh.Evidence.Where(e => !keepTables || !IsTables(e)), .. kept],
            Providers = fresh.Providers.Union(kept.Select(e => e.Provider), StringComparer.Ordinal).ToList(),
            Limitations = limitations,
        };
        if (keepTables)
        {
            // Without functions of its own, the new run cannot say which exports are functions.
            var exports = keepFunctions || fresh.Functions.Count == 0 || fresh.Engine is null ? earlier.Exports : EngineRun.WithTypes(earlier.Exports, fresh.Engine.Starts);
            result = result with { Imports = earlier.Imports, Exports = exports, NeededLibraries = earlier.NeededLibraries, JniBindings = earlier.JniBindings };
        }
        else if (ghidraStays)
        {
            // The earlier exports also tell of functions past the limit, which are not stored.
            var starts = GhidraExportParser.StartsOf(earlier.Functions);
            starts.UnionWith(earlier.Exports.Where(e => e.Type == "function").Select(e => e.Address).OfType<ulong>());
            result = result with { Exports = EngineRun.WithTypes(fresh.Exports, starts) };
        }
        if (keepFunctions)
        {
            result = result with
            {
                Functions = earlier.Functions,
                FunctionTotal = earlier.FunctionTotal,
                // It says where the names of these functions are from. Older knowledge has no such entry.
                DebugFile = foundSince is { State: DebugFileState.Used } ? foundSince with { State = DebugFileState.NotUsed } : foundSince ?? earlier.DebugFile ?? fresh.DebugFile,
                // The question an engine failure raises is answered by the functions that were kept.
                Unknowns = fresh.Unknowns.Where(u => u.Source != "decompiler" && !EngineProviders.Contains(u.Source, StringComparer.Ordinal)).ToList(),
            };
        }
        return result;
    }

    private static bool IsNotFound(string limitation) => limitation.StartsWith(RecordedDebugFile.NotFoundStart, StringComparison.Ordinal);

    private static bool UsedDebugFile(NativeBinaryInfo info) => info.DebugFile?.State == DebugFileState.Used;

    /// <summary>Whether the functions are from an analysis that Ghidra did not finish.</summary>
    private static bool TimedOut(NativeBinaryInfo info) => info.Evidence.Any(e => IsFunctions(e) && e.Limitations.Contains(EngineRun.AnalysisTimedOut, StringComparer.Ordinal));

    private static string WhyPoorer(NativeBinaryInfo fresh) =>
        $" A later run did not {(fresh.DebugFile?.State == DebugFileState.NotFound ? "find" : "use")} the debug file, so its functions, which have fewer names, were not taken."
        + (fresh.Engine?.DebugFileNote is { } note ? " " + note : string.Empty);

    private static NativeBinaryInfo WithoutFunctions(NativeBinaryInfo fresh)
    {
        var evidence = fresh.Evidence.Where(e => !IsFunctions(e)).ToList();
        return fresh with
        {
            Functions = [],
            FunctionTotal = null,
            Evidence = evidence,
            Limitations = fresh.Limitations.Except(fresh.Engine?.FunctionNotes ?? [], StringComparer.Ordinal).ToList(),
            Providers = fresh.Providers.Where(p => !EngineProviders.Contains(p, StringComparer.Ordinal) || (p == "zword" && evidence.Any(IsTables))).ToList(),
        };
    }

    /// <summary>
    /// A run without <c>--decompile</c> lists functions without their code. It must not remove the code that the same
    /// engine wrote before. Code of another engine does not fit the new functions, so its loss is only mentioned.
    /// </summary>
    private static NativeBinaryInfo KeepPseudocode(NativeBinaryInfo earlier, NativeBinaryInfo fresh)
    {
        if (!fresh.Limitations.Contains(EngineRun.NoPseudocode) || NativeBinaryAnalyzer.FunctionEngine(fresh) is not { } engine || NativeBinaryAnalyzer.FunctionEngine(earlier) is not { } earlierEngine)
            return fresh;
        if (engine != earlierEngine)
        {
            var lost = $"The pseudocode of an earlier run by {Label(earlierEngine)} was removed, because the functions are now from {Label(engine)} and this run did not ask for code. Run it again with --decompile to get code back.";
            // Results are compared with the stored ones more than once in a run.
            return earlier.Functions.All(f => f.Pseudocode is null) || fresh.Limitations.Contains(lost) ? fresh : fresh with { Limitations = [.. fresh.Limitations, lost] };
        }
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
        // The code can be older than the functions of the earlier run, whose own statement then says so.
        var codeUsedDebugFile = UsedDebugFile(earlier) != earlier.Limitations.Any(l => l.EndsWith(OtherNames, StringComparison.Ordinal));
        var codeTimedOut = earlier.Limitations.FirstOrDefault(l => l.StartsWith(CodeNote, StringComparison.Ordinal) && l.Contains(CodeFromEarlier, StringComparison.Ordinal)) is { } earlierNote
            ? earlierNote.Contains(CodeTimedOut, StringComparison.Ordinal) : TimedOut(earlier);
        var note = $"{CodeNote}{kept} of {functions.Count} functions{CodeFromEarlier}"
            + (codeTimedOut ? CodeTimedOut : string.Empty)
            + (codeUsedDebugFile == UsedDebugFile(fresh) ? string.Empty : OtherNames);
        return fresh with
        {
            Functions = functions,
            Limitations = Replace(fresh.Limitations),
            Evidence = fresh.Evidence.Select(e => e with { Limitations = Replace(e.Limitations) }).ToList(),
        };

        static string Label(string name) => name == "ghidra" ? "Ghidra" : name;
        List<string> Replace(IReadOnlyList<string> limitations) => limitations.Select(l => l == EngineRun.NoPseudocode ? note : l).ToList();
    }

    /// <summary>Only for PE and Mach-O; ELF tables are read by Prybar itself in every run.</summary>
    private static bool IsTables(Evidence e) => e.Provider == "zword" && e.Kind == EvidenceKind.Observation;

    private static bool IsFunctions(Evidence e) => e.Kind == EvidenceKind.Derivation && EngineProviders.Contains(e.Provider, StringComparer.Ordinal);
}
