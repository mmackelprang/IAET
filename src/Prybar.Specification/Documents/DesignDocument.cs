using System.Net;
using System.Text.RegularExpressions;
using Prybar.Core.Models;
using Prybar.Export.Generators;
using Prybar.Specification.Facts;

namespace Prybar.Specification.Documents;

/// <summary>How the program is built, for the person who builds a new one.</summary>
public static partial class DesignDocument
{
    private const int ShownGroups = 40;
    private const int ShownSettings = 100;
    private const string LinqToSql = "System.Data.Linq";
    private const string NothingLacks = "Nothing was found that a current version of .NET lacks. Prybar knows only some of these parts.";

    public static string Generate(DocumentInput input)
    {
        var parts = new DocumentParts(input);
        parts.Start("how it is built", $"This document says how {parts.Program} is built today, for whoever builds a new version. It is more technical than `prd.md`, which says what the program does.");
        Overview(parts);
        ProgramFile(parts);
        HowItRuns(parts);
        Components(parts);
        Data(parts);
        Interfaces(parts);
        Configuration(parts);
        Platform(parts);
        parts.NotKnown();
        parts.Coverage();
        parts.Evidence();
        return parts.ToString();
    }

    private static void Overview(DocumentParts parts)
    {
        parts.Section("Overview");
        var target = parts.Facts(FactKind.Metadata).FirstOrDefault(f => f.Subject == MetadataFacts.TargetFramework);
        var tables = parts.Facts(FactKind.Table).Count(DocumentParts.IsUsed);
        var platform = parts.Facts(FactKind.Platform).Count;
        var features = parts.Of(EntryKind.Feature).ToList();
        parts.List([
            target is null ? $"The files of {parts.Program} do not state the version of .NET it was made for." : $"The program {parts.Program} was made for {DocumentParts.Prose(FrameworkOf(target))} ({parts.Cite(target.Id)}).",
            $"What it does: {(features.Count > 0 ? string.Join(", ", features.Select(parts.Name)) : "no feature is written yet")}.",
            tables == 0 ? "No mapped table was found that its code certainly uses." : $"Its code uses {DocumentParts.Many(tables, "table")} of a database that the code describes{(parts.Facts(FactKind.SqlText).Count > 0 ? ", and its database commands can use others" : "")}; see Data.",
            platform == 0 ? NothingLacks : $"{DocumentParts.Many(platform, "thing")} about its platform {(platform == 1 ? "matters" : "matter")} for a new version; see Platform.",
        ]);
    }

    private static void ProgramFile(DocumentParts parts)
    {
        parts.Section("The program file");
        var facts = parts.Facts(FactKind.Metadata).Where(IsOfBuild).OrderBy(f => MetadataFacts.OfBuild.Index().First(l => l.Item == f.Subject).Index).ToList();
        if (facts.Count > 0)
            parts.Paragraph("What the file says about itself, *observed*:");
        parts.List(facts.Select(f => $"{parts.Cite(f.Id)}: {f.Subject} {DocumentParts.Code(f.Value)}{MeaningOf(f)}"), "The program file says nothing about its build that Prybar can read.");
        if (facts.Exists(f => f.Subject == MetadataFacts.PdbFile))
            parts.Paragraph("Look at the path before you share this document: a folder can have the name of a person or a customer.");
    }

    private static string MeaningOf(SpecFact fact) => (fact.Subject, fact.Value) switch
    {
        (MetadataFacts.PdbFile, _) => ", the place of its debug data on the computer that built it. It can hint at the project and its purpose",
        (MetadataFacts.Build, MetadataFacts.Optimized) => ", which is usual for a program that is given to its users",
        (MetadataFacts.Build, _) => ", which is usual while a program is developed",
        _ => "",
    };

    private static bool IsOfBuild(SpecFact fact) => MetadataFacts.OfBuild.Contains(fact.Subject);

    private static string FrameworkOf(SpecFact target) => NativeFacts.TargetFramework(new DotNetAssembly { Name = "", TargetFramework = target.Value });

    /// <summary>Writes the entries of these kinds, each with what a new version has to replace in it.</summary>
    private static bool Entries(DocumentParts parts, params DesignKind[] kinds)
    {
        var entries = parts.Designs(kinds).ToList();
        foreach (var entry in entries)
        {
            parts.Statement(entry);
            foreach (var note in parts.Facts(FactKind.Platform).Where(n => RestsOn(parts, entry, n)))
                Replace(parts, note);
        }
        return entries.Count > 0;
    }

    private static void Replace(DocumentParts parts, SpecFact note, string about = "") => parts.Paragraph($"**To replace in a new version**: {DocumentParts.Prose(note.Value)}{about} ({parts.Cite(note.Id)})");

    /// <summary>Whether an entry names the note, or the reference or version that the note is about.</summary>
    private static bool RestsOn(DocumentParts parts, EffectiveEntry entry, SpecFact note) => entry.Entry.BasedOn.Contains(note.Id, StringComparer.Ordinal)
        || parts.Facts(FactKind.Reference).Concat(parts.Facts(FactKind.Metadata)).Any(f => IsAbout(note, f) && entry.Entry.BasedOn.Contains(f.Id, StringComparer.Ordinal));

    /// <summary>A note is made from the line that states a reference or version.</summary>
    private static bool IsAbout(SpecFact note, SpecFact stated) => note.File == stated.File && note.Line == stated.Line;

    // ── Running ──────────────────────────────────────────────────────────────

    private static void HowItRuns(DocumentParts parts)
    {
        parts.Section("How it runs");
        Entries(parts, DesignKind.Runtime);

        parts.Paragraph("### Steps");
        var steps = parts.Facts(FactKind.Step);
        if (steps.Count == 0)
            parts.Paragraph("The order of its steps was not found. Coverage says why, when that is known.");
        foreach (var step in steps)
        {
            parts.Paragraph($"The program starts in {DocumentParts.Code(step.Subject)}, which calls these parts of the program in this order, {DocumentParts.FromCode} ({parts.Cite(step.Id)}):");
            var names = step.Value.Split(EntryPointFacts.Then);
            foreach (var (index, name) in names.Take(ShownGroups).Index())
                parts.Line($"{index + 1}. {StepOf(name)}");
            parts.Line();
            if (names.Length > ShownGroups)
                parts.Paragraph($"{names.Length - ShownGroups} more steps are in spec/spec.json.");
            parts.Paragraph("An error, or a part that ends the program, can end this order early.");
        }

        parts.Paragraph("### Arguments");
        parts.Paragraph("Arguments are what is typed after the name of the program to start it.");
        parts.List(parts.Facts(FactKind.Argument).GroupBy(f => f.Value, StringComparer.Ordinal).OrderBy(g => g.Key.Length).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{parts.Cite([.. g])}: {DocumentParts.Prose(g.Key)}, read by {string.Join(" and ", g.Take(ShownGroups).Select(f => $"{DocumentParts.Code(f.Quote)} in {DocumentParts.Code(f.Subject)}"))}{(g.Count() > ShownGroups ? $" and {g.Count() - ShownGroups} more" : "")}"), "None were found.");

        parts.Paragraph("### Texts that it can show");
        var messages = parts.Facts(FactKind.Message);
        if (messages.Count > 0)
            parts.Paragraph("*observed*: these texts are in the program. When each one appears is not said here. {…} stands for a value that the program fills in.");
        parts.List(parts.Grouped(messages, ShownGroups), "None were found.");

        parts.Paragraph("### Errors and exit codes");
        var failures = parts.Facts(FactKind.Failure);
        // Prybar recognizes only some ways to set an exit code.
        var ofAgents = parts.Facts(FactKind.Code).Where(f => ExitCode().IsMatch(f.Quote) || ExitCode().IsMatch(f.Value)).ToList();
        if (failures.Count + ofAgents.Count > 0)
            parts.Paragraph($"{DocumentParts.FromCode}. An exit code is the number that a program gives back when it ends; 0 usually means that all went well. \"throws\" means that a part stops with this error, and \"catches\" that a part takes over after it.");
        parts.List([
            .. ofAgents.Take(ShownGroups).Select(f => $"{parts.Cite(f.Id)}: {parts.Sentence(f.Value)} Found by an AI agent in {DocumentParts.Code(f.Subject)}: {DocumentParts.Code(f.Quote)}"),
            .. ofAgents.Count > ShownGroups ? [$"{ofAgents.Count - ShownGroups} more of an AI agent are in spec/spec.json."] : (string[])[],
            .. parts.Grouped(failures.OrderBy(OrderOf), ShownGroups),
        ], "None were found.");
    }

    [GeneratedRegex(@"exit[ _]?code|\bexit\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExitCode();

    private static int OrderOf(SpecFact failure) => failure.Value.StartsWith("exit code", StringComparison.Ordinal) ? 0 : failure.Value.StartsWith("throws", StringComparison.Ordinal) ? 1 : 2;

    private static string StepOf(string step)
    {
        foreach (var (mark, meaning) in new[] { (" (conditional)", " (not in every run)"), (" (repeated)", " (in a loop: any number of times, or not at all)") })
        {
            if (step.EndsWith(mark, StringComparison.Ordinal))
                return DocumentParts.Code(step[..^mark.Length]) + meaning;
        }
        return DocumentParts.Code(step);
    }

    // ── Parts ────────────────────────────────────────────────────────────────

    private static void Components(DocumentParts parts)
    {
        parts.Section("Components");
        if (!Entries(parts, DesignKind.Component))
            parts.Paragraph("No component is described.");
        parts.Paragraph("Libraries that it was built with, *observed* in the program file:");
        var references = parts.Facts(FactKind.Reference).GroupBy(r => r.Value, StringComparer.Ordinal).ToList();
        var notes = parts.Facts(FactKind.Platform);
        parts.List([
            .. references.Take(ShownGroups).Select(g => $"{parts.Cite([.. g])}: {DocumentParts.Code(g.Key)}{(notes.Any(n => g.Any(r => IsAbout(n, r))) ? ", to replace in a new version; see Platform" : "")}"),
            .. references.Count > ShownGroups ? [$"{references.Count - ShownGroups} more are in spec/spec.json."] : (string[])[],
        ], "None were found.");
    }

    private static void Data(DocumentParts parts)
    {
        parts.Section("Data");
        Entries(parts, DesignKind.Data);
        var tables = parts.Facts(FactKind.Table);
        var procedures = parts.Facts(FactKind.Procedure);
        if (tables.Count + procedures.Count == 0)
            parts.Paragraph("The code describes no tables or procedures.");
        else
            parts.Paragraph($"The tables and procedures below are {DocumentParts.FromCode}. They are what the program expects. The real database can differ. \"read\" and \"written\" mean that the code has statements that do it, not that a run does it.");
        // Prybar reads tables and procedures from the attributes of this library only. An entry above can have said it.
        if (tables.Count + procedures.Count > 0 && parts.Facts(FactKind.Platform).FirstOrDefault(n => NameOf(n) == LinqToSql) is { } linq && !parts.Designs(DesignKind.Data).Any(e => RestsOn(parts, e, linq)))
            Replace(parts, linq, " The code describes these tables and procedures with it.");

        foreach (var table in tables.Where(DocumentParts.IsUsed).OrderBy(t => t.Subject, StringComparer.Ordinal))
        {
            var (columns, use) = DocumentParts.PartsOf(table);
            parts.Paragraph($"### Table {DocumentParts.Code(table.Subject)}: {DocumentParts.Prose(use)} ({parts.Cite(table.Id)})");
            Reached(parts, table);
            parts.List(columns.Select(c => c.StartsWith("-> ", StringComparison.Ordinal) ? $"refers to {DocumentParts.Code(c[3..])}" : $"column {DocumentParts.Code(c)}"));
        }
        foreach (var procedure in procedures.Where(DocumentParts.IsUsed).OrderBy(p => p.Subject, StringComparer.Ordinal))
        {
            var (all, use) = DocumentParts.PartsOf(procedure);
            parts.Paragraph($"### Procedure {DocumentParts.Code(procedure.Subject)}: {DocumentParts.Prose(use)} ({parts.Cite(procedure.Id)})");
            Reached(parts, procedure);
            var (parameters, results) = DataFacts.SplitResults(all);
            parts.List([.. parameters.Select(p => p == DataFacts.NoParameters ? p : $"parameter {DocumentParts.Code(p)}"),
                .. results.Select(ResultOf), "What it does is not known: its code is in the database, not in the program."]);
        }
        var mapped = tables.Concat(procedures).Where(f => !DocumentParts.IsUsed(f)).ToList();
        if (mapped.Count > 0)
            parts.Paragraph($"Described in the code, but no use was found: {parts.Mapped(mapped)}.");

        var sql = parts.Facts(FactKind.SqlText);
        if (sql.Count == 0)
            return;
        parts.Paragraph("### Database commands in the code");
        parts.Paragraph($"{DocumentParts.FromCode}. Whether and when the program sends each one is not said here. A table that is only in these commands is not in the list above.");
        parts.List(parts.Grouped(sql, ShownGroups));
    }

    /// <summary>Says when the code that uses a table or procedure may never run.</summary>
    private static void Reached(DocumentParts parts, SpecFact mapped)
    {
        if (DocumentParts.ReachOf(mapped) is { } limit)
            parts.Paragraph(DocumentParts.Prose(limit));
    }

    private static string ResultOf(string part) => !DataFacts.IsColumn(part) ? DocumentParts.Prose(part)
        : DataFacts.Unnamed(part) is var (member, type) ? $"column without a name ({DocumentParts.Code(member)} in the code): {DocumentParts.Code(type)}" : $"column {DocumentParts.Code(part)}";

    private static void Interfaces(DocumentParts parts)
    {
        parts.Section("Interfaces and external systems");
        var any = Entries(parts, DesignKind.Interface, DesignKind.ExternalSystem);
        foreach (var (kind, title) in new[]
        {
            (FactKind.Address, "Addresses in its files, *observed*. Whether it uses them is not known:"),
            (FactKind.NativeCall, "Functions of the system or of other libraries that it declares, *observed*. Whether it calls them is not known:"),
        })
        {
            var facts = parts.Facts(kind);
            if (facts.Count == 0)
                continue;
            any = true;
            parts.Paragraph(title);
            parts.List(parts.Grouped(facts, ShownGroups));
        }
        var others = Elsewhere(parts);
        if (others.Count > 0)
        {
            parts.Paragraph(any ? "What else the program connects to, or names in its files:" : "No entry describes one, but the program connects to these, or names them in its files:");
            parts.List(others);
        }
        else if (!any)
        {
            parts.Paragraph("None were found. An address that the program puts together while it runs is not recognized.");
        }
    }

    /// <summary>Systems that other sections show: a database, and addresses in the settings and in the texts of the program.</summary>
    private static List<string> Elsewhere(DocumentParts parts)
    {
        var settings = parts.Facts(FactKind.Setting);
        var connections = settings.Where(s => ConnectionText.IsOne(s.Value)).ToList();
        var addresses = settings.Where(s => Address().IsMatch(s.Value)).Except(connections).ToList();
        var texts = parts.Facts(FactKind.SqlText).Concat(parts.Facts(FactKind.Message)).Concat(parts.Facts(FactKind.Code)).Where(f => Address().IsMatch(f.Kind == FactKind.Code ? f.Quote : f.Value) || (f.Kind == FactKind.SqlText && OtherServer().IsMatch(f.Value))).ToList();
        var hasDatabase = parts.Facts(FactKind.Table).Count + parts.Facts(FactKind.Procedure).Count + parts.Facts(FactKind.SqlText).Count > 0;
        return
        [
            .. hasDatabase ? [$"a database: see Data{(connections.Count == 0 ? ". No setting was found that says which one." : "")}"] : (string[])[],
            .. connections.Count > 0 ? [$"the connection to a database in {Names(connections)}: see Configuration"] : (string[])[],
            .. addresses.Count > 0 ? [$"an address in {Names(addresses)}: see Configuration"] : (string[])[],
            .. texts.Count > 0 ? [$"an address or another server in a text of the code: {parts.Cite(texts)}"] : (string[])[],
        ];

        string Names(List<SpecFact> of) => $"{string.Join(", ", of.Take(ShownGroups).Select(s => $"the setting {DocumentParts.Code(s.Subject)} ({parts.Cite(s.Id)})"))}{(of.Count > ShownGroups ? $" and {of.Count - ShownGroups} more" : "")}";
    }

    /// <summary>A web address, a folder on another computer, a mail address, or a number that a computer can have.</summary>
    [GeneratedRegex(@"\b[a-z][a-z0-9+.-]*://[^/\s]|(?<!\\)\\\\[\w.-]+\\\w|[\w.+-]+@[\w-]+\.\w|(?<![\w.])(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?::[0-9]+|(?![\w.]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Address();

    /// <summary>A name with four parts begins with a server, and these functions open one.</summary>
    [GeneratedRegex(@"\b(?:OPENROWSET|OPENDATASOURCE|OPENQUERY)\b|(?:\[[^\]]+\]|\b\w+)(?:\.(?:\[[^\]]+\]|\w+)){2}\.(?:\[[^\]]+\]|\w+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherServer();

    private static void Configuration(DocumentParts parts)
    {
        parts.Section("Configuration");
        Entries(parts, DesignKind.Configuration);
        var settings = parts.Facts(FactKind.Setting);
        if (settings.Count > 0)
            parts.Paragraph("Settings, *observed* in the settings file. Whether the program reads each one is not said here:");
        parts.List([
            .. settings.Take(ShownSettings).Select(s => $"{parts.Cite(s.Id)}: {DocumentParts.Code(s.Subject)} is {ValueOf(s)}"),
            .. settings.Count > ShownSettings ? [$"{settings.Count - ShownSettings} more are in spec/spec.json."] : (string[])[],
        ], "No settings file with settings was found.");
    }

    private static string ValueOf(SpecFact setting)
    {
        if (setting.Value == SettingsFacts.Hidden)
            return "not given here";
        // The parts of a connection get the same names and order, whatever the file has.
        var isRewritten = ConnectionText.IsOne(setting.Value) && !WebUtility.HtmlDecode(setting.Quote).Contains(setting.Value, StringComparison.Ordinal);
        return DocumentParts.Code(setting.Value) + (isRewritten ? " (rewritten: the file has other words for the same)" : "");
    }

    private static void Platform(DocumentParts parts)
    {
        parts.Section("Platform and what a current version lacks");
        var versions = parts.Facts(FactKind.Metadata).Where(f => !IsOfBuild(f)).ToList();
        parts.List([
            .. versions.Take(ShownGroups).Select(f => $"{parts.Cite(f.Id)}: {DocumentParts.Prose(f.Subject)} {DocumentParts.Code(f.Value)}"),
            .. versions.Count > ShownGroups ? [$"{versions.Count - ShownGroups} more are in spec/spec.json."] : (string[])[],
        ], "The files state no version.");
        var notes = parts.Facts(FactKind.Platform);
        if (notes.Count == 0)
        {
            parts.Paragraph(NothingLacks);
            return;
        }
        parts.Paragraph("What a new version has to replace or to consider. That the program was built with it is *observed* in the program file; the rest is from Microsoft's documentation:");
        parts.List(notes.Select(n => $"{parts.Cite(n.Id)}: {DocumentParts.Prose(n.Value)} {UsedAt(parts, n)}"));
    }

    private static string UsedAt(DocumentParts parts, SpecFact note)
    {
        if (NameOf(note) == MetadataFacts.TargetFramework)
            return "This is about the whole program.";
        List<string> places = [.. parts.Of(EntryKind.Design).Where(e => RestsOn(parts, e, note)).Select(parts.Name)];
        if (NameOf(note) == LinqToSql && parts.Facts(FactKind.Table).Count + parts.Facts(FactKind.Procedure).Count > 0)
            places.Insert(0, "the tables and procedures under Data");
        return places.Count == 0 ? "Where the program uses it was not found." : $"Used for: {string.Join(", ", places)}.";
    }

    /// <summary>A fact about a library has the name of the library first.</summary>
    private static string NameOf(SpecFact note) => note.Subject[(note.Subject.LastIndexOf(": ", StringComparison.Ordinal) is var at and >= 0 ? at + 2 : 0)..];
}
