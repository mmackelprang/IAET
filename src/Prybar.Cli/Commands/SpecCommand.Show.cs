// CA1303: CLI output strings are intentionally not localized.
#pragma warning disable CA1303

using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Prybar.Core.Abstractions;
using Prybar.Core.Utilities;
using Prybar.Export;
using Prybar.Specification;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Commands;

/// <summary>Prints facts and entries, so that whoever reads a specification needs no script. A critic can read the facts without the entries.</summary>
internal static partial class SpecCommand
{
    private static Command CreateShowCmd(IServiceProvider services)
    {
        var cmd = new Command("show", "Print facts and entries, each entry with the lines that it rests on and what the owner said about it. It changes nothing");
        var idsArgument = new Argument<string[]>("ids") { Description = "Print only these, such as F-12 or REQ-3", Arity = ArgumentArity.ZeroOrMore };
        var projectOption = ProjectOption();
        var factsOption = new Option<bool>("--facts") { Description = "Print only facts, and what was left out of them" };
        var entriesOption = new Option<bool>("--entries") { Description = "Print only features, requirements, design entries, tests and questions" };
        cmd.Add(idsArgument);
        cmd.Add(projectOption);
        cmd.Add(factsOption);
        cmd.Add(entriesOption);
        cmd.SetAction((parseResult, ct) => ShowAsync(services, parseResult.GetRequiredValue(projectOption), parseResult.GetValue(factsOption), parseResult.GetValue(entriesOption), parseResult.GetValue(idsArgument) ?? [], ct));
        return cmd;
    }

    private static async Task<int> ShowAsync(IServiceProvider services, string project, bool onlyFacts, bool onlyEntries, string[] ids, CancellationToken ct)
    {
        if (onlyFacts && onlyEntries)
            throw new CliException("Give --facts or --entries, or none of them to print both.");
        using var scope = services.CreateScope();
        var store = new SpecStore(scope.ServiceProvider.GetRequiredService<IProjectStore>().GetProjectDirectory(project));
        var spec = await store.LoadAsync(ct).ConfigureAwait(false) ?? throw new CliException("This project has no specification. Run \"prybar spec facts\" first.");
        var answers = await store.LoadAnswersAsync(ct).ConfigureAwait(false);
        var redactor = await ExportCommand.CreateRedactorForFilesAsync(scope.ServiceProvider).ConfigureAwait(false);

        var facts = spec.Facts.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var entries = spec.Entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var problems = ids.Select(id =>
            !facts.Contains(id) && !entries.Contains(id) ? NotThere(spec, id)
            : onlyFacts && !facts.Contains(id) ? $"{id} is no fact. Leave out --facts"
            : onlyEntries && !entries.Contains(id) ? $"{id} is a fact. Leave out --entries" : null).OfType<string>().ToList();
        if (problems.Count > 0)
            throw new CliException($"Nothing was printed:{string.Concat(problems.Select(p => $"\n  {Safe(redactor, p)}."))}");

        foreach (var line in Show(spec, answers, !onlyEntries, !onlyFacts, ids, redactor))
            Console.WriteLine(line);
        return 0;
    }

    private static string NotThere(AppSpec spec, string id) => spec.Retired.Contains(id, StringComparer.Ordinal) ? $"{id} is retired" : $"{id} does not exist";

    /// <summary>The lines to print, safe for a terminal. Only the first line of a fact or entry is not indented.</summary>
    /// <param name="spec">The specification.</param>
    /// <param name="answers">What the owner said.</param>
    /// <param name="facts">Whether to print facts.</param>
    /// <param name="entries">Whether to print entries.</param>
    /// <param name="ids">Prints only these; all when it is empty.</param>
    /// <param name="redactor">Hides credentials.</param>
    internal static IEnumerable<string> Show(AppSpec spec, OwnerAnswers answers, bool facts, bool entries, IReadOnlyList<string> ids, TrafficRedactor redactor)
    {
        var asked = ids.ToHashSet(StringComparer.Ordinal);
        bool IsAsked(string id) => asked.Count == 0 || asked.Contains(id);

        foreach (var fact in spec.Facts.Where(f => facts && IsAsked(f.Id)))
        {
            yield return Safe(redactor, $"{fact.Id} {Json(fact.Kind)}, {fact.Subject}, {PlaceOf(fact)}{(fact.ByAgent ? ", worded by an agent" : "")}");
            foreach (var line in QuoteOf(fact, "  ").Concat(Labelled(redactor, "Value: ", fact.Value)).Concat(fact.Limitations.SelectMany(l => Labelled(redactor, "Limitation: ", l))))
                yield return line;
        }
        if (facts && asked.Count == 0 && spec.Notes.Count > 0)
        {
            yield return "What was left out, and why:";
            foreach (var line in spec.Notes.SelectMany(n => Labelled(redactor, string.Empty, n)))
                yield return line;
        }

        var byId = spec.Facts.ToLookup(f => f.Id, StringComparer.Ordinal);
        var effective = EffectiveSpec.Build(spec, answers);
        foreach (var entry in effective.Where(e => entries && IsAsked(e.Entry.Id)))
        {
            foreach (var line in Drafted(entry).Concat(OwnerSaid(entry)))
                yield return line;
            foreach (var id in entry.Entry.BasedOn.Concat(SpecCheck.IdsIn(entry.Entry.ExpectedFrom)).Distinct(StringComparer.Ordinal))
            {
                if (byId[id].FirstOrDefault() is { } fact)
                {
                    yield return $"  {Safe(redactor, $"{id} {PlaceOf(fact)}")}";
                    foreach (var line in QuoteOf(fact, "    "))
                        yield return line;
                }
                else if (effective.FirstOrDefault(e => e.Entry.Id == id) is { } other)
                {
                    foreach (var line in Labelled(redactor, $"{Safe(redactor, id)}: ", other.OriginalText ?? other.Entry.Text).Concat(OwnerSaid(other)))
                        yield return line;
                }
                else
                    yield return $"  {Safe(redactor, NotThere(spec, id))}";
            }
        }

        IEnumerable<string> Drafted(EffectiveEntry shown)
        {
            var entry = shown.Entry;
            string?[] about =
            [
                Json(shown.OriginalCertainty ?? entry.Certainty), entry.Design is { } design ? Json(design) : null, entry.LooksLikeDefect ? "looks like a defect" : null,
                entry.Topic is { } topic ? $"topic {Json(topic)}" : null, entry.Kind == EntryKind.Question ? string.Create(CultureInfo.InvariantCulture, $"importance {entry.Importance}") : null,
            ];
            yield return Safe(redactor, $"{entry.Id} {Json(entry.Kind)}, {string.Join(", ", about.OfType<string>())}: {entry.Title}");
            foreach (var (name, text) in new[]
            {
                ("text", shown.OriginalText ?? entry.Text), ("reason", entry.Reason), ("given", entry.Given), ("when", entry.When), ("then", entry.Then), ("whyItMatters", entry.WhyItMatters),
                ("proposedAnswer", entry.ProposedAnswer), ("noTestReason", entry.NoTestReason), ("feature", entry.Feature), ("basedOn", string.Join(", ", entry.BasedOn)),
                ("covers", string.Join(", ", entry.Covers)), ("affects", string.Join(", ", entry.Affects)), ("expectedFrom", entry.ExpectedFrom),
            })
            {
                foreach (var line in Labelled(redactor, $"{name}: ", text))
                    yield return line;
            }
        }

        IEnumerable<string> OwnerSaid(EffectiveEntry entry)
        {
            var what = entry.Entry.Kind == EntryKind.Question ? "answered" : "corrected the text";
            var again = entry.IsReopened ? " (it does not count any more, and the owner has to be asked again)" : "";
            var said = entry.SaidAt is { } at ? Labelled(redactor, $"The owner {what} on {Date(at)}{again}: ", entry.OwnerText) : [];
            if (entry.Review is not null)
                said = [.. said, "  The code behind it changed, and nobody compared it with the changed code yet."];
            return entry.Decision == RebuildDecision.Undecided ? said : said.Concat(Labelled(redactor, "The owner decided: ", $"{NameOf(entry.Decision)}. {entry.DecisionReason}".Trim()));
        }

        // Of the copy of the program, where credentials are hidden already. As in the documents, it is not read as a sentence.
        IEnumerable<string> QuoteOf(SpecFact fact, string indent) =>
            TerminalText.Escape(redactor.RemoveKnown(redactor.RedactFound("string", fact.Quote)), keepLines: true).Split('\n').Select(line => $"{indent}| {line}");

        static string PlaceOf(SpecFact fact) => string.Create(CultureInfo.InvariantCulture, $"{fact.File}:{fact.Line}");
        static string Json<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
    }
}
