using System.Globalization;
using System.Text.RegularExpressions;
using Prybar.Core.Utilities;

namespace Prybar.Specification;

/// <param name="Spec">The specification with the facts of this run. Its entries are those of before.</param>
/// <param name="Added">Facts that the earlier specification does not have, with their ids.</param>
/// <param name="Kept">Facts that kept their id.</param>
/// <param name="Gone">Facts of the earlier specification that were not found again. Their ids are retired.</param>
public sealed record FactChanges(AppSpec Spec, IReadOnlyList<SpecFact> Added, int Kept, IReadOnlyList<SpecFact> Gone);

/// <summary>
/// Puts what was found into a specification. The same finding keeps its id, because entries, documents and the answers of
/// the owner refer to it.
/// </summary>
public static partial class FactMerger
{
    /// <summary>On how many lines a fact was found.</summary>
    internal static int LinesOf(SpecFact fact) => fact.Limitations.Select(l => OnLines().Match(l)).FirstOrDefault(m => m.Success) is { } match
        && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var lines) ? lines : 1;

    /// <summary>Whether a limitation says on how many lines the fact is.</summary>
    internal static bool SaysLines(string limitation) => OnLines().IsMatch(limitation);

    // As Join writes it.
    [GeneratedRegex("^This is on ([0-9]+) lines, and the first one is given\\.", RegexOptions.CultureInvariant)]
    private static partial Regex OnLines();

    internal const string OtherLimits = "What else is said here is not true for all of them.";

    /// <param name="earlier">The specification so far; null for the first one.</param>
    /// <param name="program">The name of the program.</param>
    /// <param name="found">What Prybar found now, in any order and with the same fact as often as it was found.</param>
    /// <param name="findAgain">Looks for the quote of a fact that an agent added, and returns the fact with its new place, or null.</param>
    /// <param name="answers">What the owner said: an id that only an answer names is not given out again.</param>
    /// <param name="isSameFile">Whether the file that a fact was read from is still the same; null when that is not known.</param>
    /// <exception cref="InvalidDataException">An id of the earlier specification is missing, used twice or retired. Any repair would be a guess at which one an answer means.</exception>
    public static FactChanges Merge(AppSpec? earlier, string program, FoundFacts found, Func<SpecFact, SpecFact?> findAgain, OwnerAnswers answers, Func<SpecFact, bool>? isSameFile = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(found);
        ArgumentNullException.ThrowIfNull(findAgain);
        ArgumentNullException.ThrowIfNull(answers);

        var spec = (earlier ?? new AppSpec { Program = program }) with { Program = program };
        CheckIds(spec);
        var ids = new SpecIds(spec, answers);
        var now = Join(found.Facts).ToDictionary(f => (f.Kind, f.Subject, f.Value));
        var facts = new List<SpecFact>();
        var gone = new List<SpecFact>();
        var foundAgain = spec.Facts.ToDictionary(f => f.Id, f => f.ByAgent ? findAgain(f) : now.Remove((f.Kind, f.Subject, f.Value), out var same) ? same : null, StringComparer.Ordinal);
        foreach (var fact in spec.Facts)
        {
            if (foundAgain[fact.Id] is { } again)
                facts.Add(again with { Id = fact.Id });
            else
                gone.Add(fact);
        }
        var kept = facts.Count;
        var added = InOrder(now.Values).Select(f => f with { Id = ids.Next("F") }).ToList();
        facts.AddRange(added);

        return new FactChanges(spec with
        {
            Facts = [.. InOrder(facts).ThenBy(f => f.Id, StringComparer.Ordinal)],
            LastIds = ids.LastIds,
            Retired = [.. spec.Retired.Concat(gone.Select(f => f.Id)).Distinct(StringComparer.Ordinal)],
            Notes = [.. found.Notes.Distinct(StringComparer.Ordinal)],
            GoneWithoutChange = WithReason(spec, gone.Where(f => isSameFile?.Invoke(f) == true).Select(f => f.Id), GoneReason.ReadDifferently),
        }, added, kept, gone);
    }

    internal static Dictionary<string, GoneReason> WithReason(AppSpec spec, IEnumerable<string> gone, GoneReason reason)
    {
        var reasons = new Dictionary<string, GoneReason>(spec.GoneWithoutChange, StringComparer.Ordinal);
        foreach (var id in gone)
            reasons[id] = reason;
        return reasons;
    }

    /// <exception cref="InvalidDataException">An id is missing, used twice or retired.</exception>
    internal static void CheckIds(AppSpec spec)
    {
        foreach (var (_, problem) in IdProblems(spec))
            throw new InvalidDataException($"spec/spec.json is damaged: {TerminalText.Escape(problem)}. It was kept. Correct it by hand, or put back an earlier version of it.");
    }

    internal static IEnumerable<(string Id, string Problem)> IdProblems(AppSpec spec)
    {
        var retired = spec.Retired.ToHashSet(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in spec.Facts.Select(f => f.Id).Concat(spec.Entries.Select(e => e.Id)))
        {
            if (string.IsNullOrWhiteSpace(id))
                yield return (id, "a fact or entry has an empty id");
            else if (!used.Add(id))
                yield return (id, $"the id {id} is used twice");
            else if (retired.Contains(id))
                yield return (id, $"the id {id} is in use and also under \"retired\"");
        }
    }

    /// <summary>The same on every computer, whatever its language and the order in which files were read.</summary>
    internal static IOrderedEnumerable<SpecFact> InOrder(IEnumerable<SpecFact> facts) => facts
        .OrderBy(f => f.File, StringComparer.Ordinal).ThenBy(f => f.Line).ThenBy(f => f.Kind)
        .ThenBy(f => f.Subject, StringComparer.Ordinal).ThenBy(f => f.Value, StringComparer.Ordinal);

    /// <summary>How many calls end the line after the same text, when some do and some do not.</summary>
    private static string[] LineEndsOf(IEnumerable<SpecFact> same)
    {
        var ends = same.Where(f => f.EndsLine is not null).ToLookup(f => f.EndsLine == true);
        var (with, without) = (ends[true].Count(), ends[false].Count());
        return with == 0 || without == 0 ? [] : [string.Create(CultureInfo.InvariantCulture,
            $"{with} of the calls that write this text to the console {(with == 1 ? "ends" : "end")} the line after it, and {without} {(without == 1 ? "does" : "do")} not.")];
    }

    /// <summary>Makes one fact of those with the same kind, subject and value: the first one, which says how many places there are.</summary>
    private static IEnumerable<SpecFact> Join(IEnumerable<SpecFact> facts)
    {
        foreach (var same in InOrder(facts).GroupBy(f => (f.Kind, f.Subject, f.Value)))
        {
            var lineEnds = LineEndsOf(same);
            var all = same.Select(f => f with { EndsLine = null }).ToList();
            var places = all.Select(f => (f.File, f.Line)).Distinct().Count();
            if (places == 1)
            {
                yield return all[0] with { Limitations = [.. all[0].Limitations, .. lineEnds] };
                continue;
            }
            var limitations = all.SelectMany(f => f.Limitations).Distinct(StringComparer.Ordinal).ToList();
            var isSameForAll = all.TrueForAll(f => limitations.TrueForAll(l => f.Limitations.Contains(l, StringComparer.Ordinal)));
            var count = string.Create(CultureInfo.InvariantCulture, $"This is on {places} lines, and the first one is given.");
            yield return all[0] with { Limitations = [.. limitations, .. lineEnds, isSameForAll ? count : $"{count} {OtherLimits}"] };
        }
    }
}
