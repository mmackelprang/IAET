using System.CommandLine;
using System.Text;
using FluentAssertions;
using Prybar.Cli.Commands;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Export;
using Prybar.Native.DotNet;
using Prybar.Projects;
using Prybar.Specification;
using Prybar.Tests.Probes;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Tests;

/// <summary>Runs <c>native analyze --program</c> and <c>spec facts</c> on a small .NET file with invented source.</summary>
public sealed class SpecCommandTests : IDisposable
{
    private const string Source = """
        using System;
        namespace ShopFill;
        internal class Program
        {
            private static void Main(string[] args)
            {
                Load(args[0]);
                Console.WriteLine("Orders filled.");
                Console.WriteLine("Orders filled.");
            }
            private static void Load(string file)
            {
                if (file.Length == 0)
                    throw new ArgumentException("No file.");
            }
        }
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("prybar-spec-").FullName;
    private readonly ServiceProvider _services;
    private readonly FakeIlspy _ilspy = new() { Source = Source };
    private string _error = string.Empty;

    public SpecCommandTests()
    {
        _services = new ServiceCollection().AddPrybarProjects(Path.Combine(_dir, "projects")).AddSingleton<IIlspyRunner>(_ilspy).BuildServiceProvider();
        new ProjectStore(Path.Combine(_dir, "projects")).CreateAsync(new ProjectConfig
        {
            Name = "demo", DisplayName = "Demo", TargetType = TargetType.Desktop, EntryPoints = [new EntryPoint { Url = "file://demo", Label = "Main" }],
        }).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(_dir, "ShopFill.exe.config"), "<configuration><appSettings><add key=\"MaxRows\" value=\"500\" /></appSettings></configuration>");
        Build(0);
    }

    private string Project => Path.Combine(_dir, "projects", "demo");
    private SpecStore Store => new(Project);

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private void Build(byte number) => File.WriteAllBytes(Path.Combine(_dir, "ShopFill.exe"), [.. TestAssembly.CreateProgram("ShopFill", "ShopFill", "Program"), number]);

    private async Task<int> RunAsync(params string[] args)
    {
        using var error = new StringWriter();
        var root = new RootCommand { NativeCommand.Create(_services), SpecCommand.Create(_services), ExportCommand.Create(_services) };
        var exit = await CliRunner.RunAsync(root, args, _services.GetRequiredService<IProjectStore>(), error);
        _error = error.ToString();
        return exit;
    }

    private Task<int> AnalyzeAsync(params string[] args) => RunAsync(["native", "analyze", "--project", "demo", "--program", Path.Combine(_dir, "ShopFill.exe"), .. args]);

    private Task<int> FactsAsync() => RunAsync("spec", "facts", "--project", "demo");

    private static string Describe(FactsResult result) => string.Join('\n', SpecCommand.Describe(result, "demo", new TrafficRedactor([])));

    private static FactsResult Unchanged(AppSpec spec, params IReadOnlyList<string> withoutSource) => new(new FactChanges(spec, [], spec.Facts.Count, []), withoutSource);

    [Fact]
    public async Task Facts_are_written_and_counted_per_kind()
    {
        (await AnalyzeAsync()).Should().Be(0);
        (await FactsAsync()).Should().Be(0);

        var spec = (await Store.LoadAsync())!;
        spec.Program.Should().Be("ShopFill.exe");
        spec.Facts.Should().ContainSingle(f => f.Kind == FactKind.Message).Which.Limitations.Should().Contain(l => l.Contains("on 2 lines", StringComparison.Ordinal));
        spec.Facts.Should().ContainSingle(f => f.Kind == FactKind.Step).Which.Value.Should().Be("Load");
        spec.Facts.Should().ContainSingle(f => f.Kind == FactKind.Setting);

        var output = Describe(new FactsResult(new FactChanges(spec, [spec.Facts[0]], spec.Facts.Count - 1, [spec.Facts[0] with { Kind = FactKind.Table }]), []));
        output.Should().StartWith($"Facts about ShopFill.exe: {spec.Facts.Count} (1 new, {spec.Facts.Count - 1} kept), 1 gone\n")
            .And.Contain("     1  messages\n").And.Contain("     1  settings\n").And.Contain("     0  database tables (1 gone)\n").And.Contain("Next: ")
            .And.NotContain("Orders filled.").And.NotContain("500").And.NotContain("C# source:");
    }

    [Fact]
    public async Task Running_twice_changes_nothing()
    {
        await AnalyzeAsync();
        await FactsAsync();
        var before = Bytes();

        (await FactsAsync()).Should().Be(0);

        Bytes().Should().Equal(before);
        byte[] Bytes() => File.ReadAllBytes(Path.Combine(Project, "spec", "spec.json"));
    }

    [Fact]
    public async Task A_new_build_keeps_ids_and_the_entries_that_lost_a_fact_are_named()
    {
        await AnalyzeAsync();
        await FactsAsync();
        var first = (await Store.LoadAsync())!;
        var message = first.Facts.Single(f => f.Kind == FactKind.Message);
        var entry = new SpecEntry { Id = "REQ-1", Kind = EntryKind.Requirement, Title = "t", Text = "t", Certainty = Certainty.FromCode, BasedOn = [message.Id, first.Facts[0].Id] };
        await Store.SaveAsync(first with { Entries = [entry] });

        Build(1);
        _ilspy.Source = "// new\n" + Source.Replace("Orders filled.", "Ready.", StringComparison.Ordinal);
        (await AnalyzeAsync()).Should().Be(0);
        (await FactsAsync()).Should().Be(0);

        var second = (await Store.LoadAsync())!;
        second.Retired.Should().Equal(message.Id);
        second.Facts.Where(f => f.Value != "Ready.").Select(f => f.Id).Should().BeEquivalentTo(first.Facts.Where(f => f != message).Select(f => f.Id));
        second.Entries.Should().ContainSingle().Which.Should().BeEquivalentTo(entry);
        Describe(Unchanged(second)).Should().Contain($"rest on facts that are gone. They were kept, and need to be checked:\n  REQ-1: {message.Id}\n").And.Contain("Next: correct the entries");
    }

    [Fact]
    public async Task What_a_new_build_changed_is_named_and_the_owner_is_asked_again()
    {
        await AnalyzeAsync();
        await FactsAsync();
        var first = (await Store.LoadAsync())!;
        var step = first.Facts.First(f => f.File.StartsWith("source/", StringComparison.Ordinal));
        await Store.SaveAsync(first with { Entries = [new SpecEntry { Id = "REQ-1", Kind = EntryKind.Requirement, Title = "Fills", Text = "It fills orders.", Certainty = Certainty.FromCode, BasedOn = [step.Id] }] });
        (await RunAsync("spec", "decide", "REQ-1", "keep", "--project", "demo")).Should().Be(0);

        Build(1);
        _ilspy.Source = Source.Replace("Orders filled.", "Ready.", StringComparison.Ordinal);
        await AnalyzeAsync();
        var result = await FactsRun.WriteAsync(Project, new TrafficRedactor([]), TimeSpan.Zero);

        var added = result.Changes.Added.Should().ContainSingle(f => f.Value == "Ready.").Subject;
        Describe(result).Should().Contain("The code of these types and members changed:\n  ").And.Contain($"Look whether a statement is not true any more because of one of them:\n  {added.Id}: messages, ")
            .And.Contain("These entries may no longer be true, because the code behind them changed. Send each one again in a draft, also when it did not change:\n  REQ-1: ")
            .And.Contain("shows them:\n  REQ-1 (decision)\n").And.Contain("Next: correct the entries").And.NotContain("Ready.");
        Describe(result).Should().NotContain("same as in the last run");
        Describe(await FactsRun.WriteAsync(Project, new TrafficRedactor([]), TimeSpan.Zero)).Should().Contain("The program is the same as in the last run. This is what the last new build changed, found on ").And.Contain("The code of these types and members changed:\n  ");
        Describe(result with { LastBuild = result.LastBuild! with { Perhaps = [new CallsChanged("REQ-7", ["Program.Load"])] } }).Should().Contain("it calls something that changed. Look whether that matters to them:\n  REQ-7: Program.Load\n");
        (await QuestionsAsync()).Should().Contain("What you decided or corrected, and what has to be looked at again:").And.Contain("REQ-1: Fills").And.Contain("The code behind it changed since your decision: ");
        (await RunAsync("spec", "decide", "REQ-1", "keep", "--project", "demo")).Should().Be(0);
        (await QuestionsAsync()).Should().NotContain("looked at again");
    }

    [Fact]
    public async Task The_first_facts_are_not_listed_as_new()
    {
        await AnalyzeAsync();

        Describe(await FactsRun.WriteAsync(Project, new TrafficRedactor([]), TimeSpan.Zero)).Should().NotContain("These facts are new").And.NotContain("changed:");
    }

    [Fact]
    public async Task Without_one_program_it_says_what_to_run_first()
    {
        const string Message = "This project has no single program. Run \"prybar native analyze --project demo --program <file>\" first.";
        (await FactsAsync()).Should().Be(1);
        _error.Should().Contain(Message);

        await RunAsync("native", "analyze", "--project", "demo", "--app", Directory.CreateDirectory(Path.Combine(_dir, "app")).FullName);
        (await FactsAsync()).Should().Be(1);
        _error.Should().Contain(Message);
        Directory.Exists(Path.Combine(Project, "spec")).Should().BeFalse();

        await File.WriteAllTextAsync(Path.Combine(Project, "knowledge", "app-inventory.json"), "{ broken");
        (await FactsAsync()).Should().Be(1);
        _error.Should().Contain("app-inventory.json could not be read").And.Contain("Nothing was changed.");
    }

    [Fact]
    public async Task Without_source_there_are_facts_but_no_rules_and_it_says_how_to_get_them()
    {
        await AnalyzeAsync("--engine", "none");
        (await FactsAsync()).Should().Be(0);

        var spec = (await Store.LoadAsync())!;
        spec.Facts.Should().NotBeEmpty().And.NotContain(f => f.Kind == FactKind.Message);
        spec.Notes[0].Should().StartWith("There are no rules from code");
        Describe(Unchanged(spec, "ShopFill.exe")).Should().Contain("There are no rules from code").And.Contain("dotnet tool install --global ilspycmd").And.Contain("prybar native analyze --project demo --program <file>");
    }

    [Fact]
    public async Task Source_that_is_lost_is_refused_without_the_option()
    {
        await AnalyzeAsync();
        await FactsAsync();
        var before = await File.ReadAllTextAsync(Path.Combine(Project, "spec", "spec.json"));
        Build(1);
        await AnalyzeAsync("--engine", "none");

        (await FactsAsync()).Should().Be(1);
        _error.Should().Contain("ShopFill (").And.Contain("--engine none").And.Contain("--accept-missing");
        (await File.ReadAllTextAsync(Path.Combine(Project, "spec", "spec.json"))).Should().Be(before);

        (await RunAsync("spec", "facts", "--project", "demo", "--accept-missing")).Should().Be(0);
        (await Store.LoadAsync())!.Facts.Should().NotContain(f => f.Kind == FactKind.Message);
    }

    // ── Drafts ───────────────────────────────────────────────────────────────

    private async Task<int> ApplyAsync(string draft)
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "draft.json"), draft);
        return await RunAsync("spec", "apply", "--project", "demo", "--file", Path.Combine(_dir, "draft.json"));
    }

    private Task<int> CheckAsync() => RunAsync("spec", "check", "--project", "demo");

    /// <summary>A draft that passes the check.</summary>
    private async Task<string> DraftAsync()
    {
        var facts = (await Store.LoadAsync())!.Facts;
        var message = facts.Single(f => f.Kind == FactKind.Message).Id;
        var line = Array.FindIndex((await File.ReadAllTextAsync(Path.Combine(Project, "spec", "evidence", "source", "ShopFill", "Program.cs"))).Split('\n'), l => l.Contains("file.Length == 0", StringComparison.Ordinal)) + 1;
        return $$"""
            { "facts": [{ "id": "new:empty", "subject": "Program.Load", "value": "Stops without a file name.", "quote": "if (file.Length == 0)", "file": "source/ShopFill/Program.cs", "line": {{line}} }],
              "entries": [
                { "id": "new:fill", "kind": "feature", "title": "Fill orders", "text": "It fills orders.", "certainty": "inferred", "reason": "The message says so.", "basedOn": ["{{message}}"] },
                { "id": "new:stop", "kind": "requirement", "title": "No file", "text": "Without a file name it stops.", "certainty": "fromCode", "basedOn": ["new:empty"], "feature": "new:fill" },
                { "id": "new:test", "kind": "test", "title": "No file", "text": "An empty name.", "certainty": "fromCode", "given": "an empty name", "when": "it runs", "then": "it stops", "covers": ["new:stop"], "expectedFrom": "new:empty" }] }
            """;
    }

    [Fact]
    public async Task A_draft_is_applied_and_checked()
    {
        await AnalyzeAsync();
        await FactsAsync();
        (await CheckAsync()).Should().Be(1, "there are no entries yet");

        (await ApplyAsync(await DraftAsync())).Should().Be(0);
        (await CheckAsync()).Should().Be(0);

        var spec = (await Store.LoadAsync())!;
        spec.Entries.Select(e => e.Id).Should().Equal("FEA-1", "REQ-1", "TST-1");
        spec.Facts.Should().ContainSingle(f => f.ByAgent);
        // The facts are kept with their entries by the next run.
        (await FactsAsync()).Should().Be(0);
        (await CheckAsync()).Should().Be(0);

        await File.AppendAllTextAsync(Path.Combine(Project, "spec", "evidence", "source", "ShopFill", "Program.cs"), " ");
        (await CheckAsync()).Should().Be(1);
    }

    [Fact]
    public async Task The_check_can_name_all_unused_facts()
    {
        await AnalyzeAsync();
        await FactsAsync();
        await ApplyAsync(await DraftAsync());

        (await RunAsync("spec", "check", "--all", "--project", "demo")).Should().Be(0);
    }

    [Fact]
    public async Task A_draft_with_problems_exits_with_1_and_lists_all_of_them_safely()
    {
        await AnalyzeAsync();
        await FactsAsync();
        var before = await File.ReadAllTextAsync(Path.Combine(Project, "spec", "spec.json"));

        (await ApplyAsync("""{ "facts": [], "entries": [{ "id": "REQ-7\u001b[31m\nError: forged", "kind": "feature", "title": "Orders", "text": "Password=hunter2-Correct", "certainty": "confirmed", "Password=hunter2-Correct": 1 }] }""")).Should().Be(1);

        _error.Should().Contain("The draft has 4 problems, so nothing was changed.").And.Contain("there is no such property").And.Contain("only the owner confirms").And.Contain("was never given out").And.Contain("looks like it holds a credential")
            .And.NotContain("\u001b").And.NotContain("\nError: forged").And.NotContain("hunter2");
        (await File.ReadAllTextAsync(Path.Combine(Project, "spec", "spec.json"))).Should().Be(before);
    }

    [Fact]
    public async Task Without_a_specification_nothing_is_applied_or_checked()
    {
        (await CheckAsync()).Should().Be(1);
        _error.Should().Contain("Run \"prybar spec facts\" first.");
        (await ApplyAsync("""{ "facts": [], "entries": [] }""")).Should().Be(1);
        _error.Should().Contain("Run `prybar spec facts` first.");
        Directory.Exists(Path.Combine(Project, "spec")).Should().BeFalse();
    }

    [Fact]
    public void What_a_draft_changed_is_told()
    {
        var entry = new SpecEntry { Id = "REQ-1", Kind = EntryKind.Requirement, Title = "t", Text = "t", Certainty = Certainty.FromCode };
        var result = new DraftResult([], new AppSpec { Program = "ShopFill.exe", Entries = [entry, entry with { Id = "REQ-2" }] })
        {
            NewIds = [("new:a", "REQ-2")], CorrectedLines = [("F-4", 3, 7)], Retired = [("REQ-9", "Old\u001b[31m")], KeptForOwner = ["QUE-1"], ChangedAfterOwner = [("REQ-1", ["basedOn", "reason"])], OpenAgain = ["QUE-2"], ChangedOnAnswer = [("REQ-5", ["text"], ["QUE-6"])], KeptFacts = [("F-5", ["QUE-3", "REQ-1"])],
        };

        string.Join('\n', SpecCommand.Describe(result, "demo", new TrafficRedactor([]))).Should().Contain("with 0 facts of an agent and 2 requirements.").And.Contain("\n  new:a: REQ-2\n").And.Contain("\n  F-4: line 7 instead of 3\n")
            .And.Contain("ids are retired:\n  REQ-9: Old\\u{1b}[31m\n").And.Contain("or decided them:\n  QUE-1\n").And.Contain("\n  REQ-1: basedOn, reason\n").And.Contain("asked again:\n  QUE-2\n").And.Contain("still fits:\n  REQ-5: text (rests on QUE-6)\n").And.Contain("rest on them:\n  F-5: QUE-3, REQ-1\n").And.EndWith("Next: prybar spec check --project demo");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Another_order_of_the_entries_is_told(bool isOnlyReordered) =>
        SpecCommand.Describe(new DraftResult([], new AppSpec { Program = "ShopFill.exe" }) { IsOnlyReordered = isOnlyReordered }, "demo", new TrafficRedactor([]))
            .Contains("The order of the entries changed.").Should().Be(isOnlyReordered);

    [Fact]
    public void The_check_prints_errors_and_then_warnings()
    {
        var spec = new AppSpec { Program = "ShopFill.exe" };
        string Print(params IReadOnlyList<CheckProblem> problems) => string.Join('\n', SpecCommand.Describe(spec, problems, new TrafficRedactor([])));

        Print(new CheckProblem("REQ-1\n", "no feature.", true), new CheckProblem("message", "2 facts.", false)).Should().Be("Checked 0 facts and 0 entries: 1 error, 1 warning\nErrors:\n  REQ-1\\u{a}: no feature.\nWarnings:\n  message: 2 facts.");
        Print().Should().Contain("0 errors, 0 warnings\nEvery quote is there");
    }

    [Fact]
    public void Only_this_command_is_not_ended_by_force_after_Ctrl_C()
    {
        var root = new RootCommand { SpecCommand.Create(_services), NativeCommand.Create(_services) };

        CliRunner.ConfigurationFor(root.Parse(["spec", "facts", "--project", "demo"])).ProcessTerminationTimeout.Should().Be(Timeout.InfiniteTimeSpan);
        // Without any timeout, System.CommandLine does not listen to Ctrl+C at all.
        CliRunner.ConfigurationFor(root.Parse(["native", "analyze", "--project", "demo"])).ProcessTerminationTimeout.Should().BePositive();
    }

    [Fact]
    public void Facts_of_an_agent_that_are_gone_are_named()
    {
        var spec = new AppSpec { Program = "ShopFill.exe" };
        var fact = new SpecFact { Id = "F-9", Kind = FactKind.Code, Subject = "Program.Load", Value = "secret value", Quote = "q", File = "f", Sha256 = "s", Evidence = EvidenceKind.Derivation, ByAgent = true };

        Describe(new FactsResult(new FactChanges(spec, [], 0, [fact]), []) { OpenAgain = ["QUE-4"] }).Should().Contain("asked again:\n  QUE-4\n")
            .And.Contain("facts of an agent are gone").And.Contain("\n  F-9: Program.Load\n").And.NotContain("secret value");
    }

    [Fact]
    public void Names_are_cleaned_and_many_notes_are_shortened()
    {
        var spec = new AppSpec { Program = "Shop\u001b[31m.exe", Notes = [new string('a', 1000) + "end", "b\ufeff\nc", .. Enumerable.Range(1, 20).Select(n => $"note {n}.")] };

        var output = Describe(Unchanged(spec));

        output.Should().NotContain("\u001b").And.NotContain("\ufeff").And.Contain("b\\u{feff}\\u{a}c").And.NotContain("aend").And.Contain("note 8.").And.NotContain("note 9.").And.Contain("and 12 more. All of them");
    }

    // ── Documents ────────────────────────────────────────────────────────────

    private Task<int> ExportAsync(params string[] args) => RunAsync(["export", "spec", "--project", "demo", .. args]);

    private string[] Documents() => Directory.Exists(Path.Combine(Project, "output")) ? [.. Directory.GetFiles(Path.Combine(Project, "output")).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)] : [];

    [Fact]
    public async Task The_documents_are_written_and_are_the_same_the_next_time()
    {
        await AnalyzeAsync();
        await FactsAsync();
        (await ApplyAsync(await DraftAsync())).Should().Be(0);

        (await ExportAsync()).Should().Be(0);

        Documents().Should().Equal("design.md", "prd.md", "questions.md", "test-plan.md");
        var prd = await File.ReadAllTextAsync(Path.Combine(Project, "output", "prd.md"));
        prd.Should().StartWith("Generated by Prybar.").And.Contain("# Demo: what it does").And.Contain("Without a file name it stops.").And.NotContain(_dir).And.Contain("--project demo").And.NotContain("<project>");
        (await ExportAsync("--draft")).Should().Be(0);
        (await File.ReadAllTextAsync(Path.Combine(Project, "output", "prd.md"))).Should().Be(prd, "without errors, --draft changes nothing");
    }

    [Fact]
    public async Task Without_a_good_check_only_a_draft_is_written()
    {
        await AnalyzeAsync();
        await FactsAsync();
        await ApplyAsync(await DraftAsync());
        await File.AppendAllTextAsync(Path.Combine(Project, "spec", "evidence", "source", "ShopFill", "Program.cs"), " ");

        (await ExportAsync()).Should().Be(1);

        _error.Should().Contain("The specification has 1 error, so no document was written.").And.Contain("--draft").And.Contain("evidence/source/ShopFill/Program.cs: ");
        Documents().Should().BeEmpty();

        (await ExportAsync("--draft")).Should().Be(0);
        foreach (var name in Documents())
            (await File.ReadAllTextAsync(Path.Combine(Project, "output", name))).Should().StartWith("NOT CHECKED: 1 problem");
        Documents().Should().HaveCount(4);
    }

    [Fact]
    public async Task When_one_document_cannot_be_written_none_is()
    {
        await AnalyzeAsync();
        await FactsAsync();
        await ApplyAsync(await DraftAsync());
        Directory.CreateDirectory(Path.Combine(Project, "output", "questions.md"));

        (await ExportAsync()).Should().Be(1);

        _error.Should().StartWith("Error: The documents could not be written.").And.Contain("questions.md").And.Contain("Every file is as it was before.");
        Documents().Should().BeEmpty();
    }

    [Fact]
    public async Task Without_a_specification_there_are_no_documents()
    {
        (await ExportAsync()).Should().Be(1);
        _error.Should().Contain("Run \"prybar spec facts\" first.");
        (await RunAsync("export", "spec", "--project", "other")).Should().Be(1);
        _error.Should().Contain("Project 'other' not found.");
    }

    // ── Words of the owner ───────────────────────────────────────────────────

    private async Task SaveEntriesAsync()
    {
        await AnalyzeAsync();
        await FactsAsync();
        var spec = (await Store.LoadAsync())!;
        var entry = new SpecEntry { Id = "QUE-1", Kind = EntryKind.Question, Title = "Runs", Text = "Who runs it?", Certainty = Certainty.Unknown, BasedOn = [spec.Facts[0].Id], WhyItMatters = "It decides the screens.", ProposedAnswer = "The shop." };
        await Store.SaveAsync(spec with { Entries = [entry, entry with { Id = "QUE-2", Text = "How often?", Importance = 1 }, new SpecEntry { Id = "REQ-1", Kind = EntryKind.Requirement, Title = "Stop", Text = "It stops.", Certainty = Certainty.Unknown }] });
    }

    private Task<int> OwnerAsync(string command, params string[] args) => RunAsync(["spec", command, .. args, "--project", "demo"]);

    private async Task<string> QuestionsAsync(bool all = false) => string.Join('\n', SpecCommand.Describe(await OwnerRun.QuestionsAsync(Project), all, "demo", new TrafficRedactor([])));

    [Fact]
    public async Task Answers_decisions_and_corrections_are_stored()
    {
        await SaveEntriesAsync();
        (await QuestionsAsync()).Should().StartWith("2 open questions, most important first:\n\nQUE-2 (importance 1): Runs\n  How often?\n  Why it matters: It decides the screens.\n  Proposed answer: The shop.\n\nQUE-1 ")
            .And.EndWith("\n\nAnswered: 0 of 2.\nTo answer: prybar spec answer QUE-2 \"<your answer>\" --project demo\nIf an answer is not what you typed, put it in a file and use --file.");

        (await OwnerAsync("answer", "que-1", "Password=hunter2-Correct\nfor all")).Should().Be(0);
        (await OwnerAsync("decide", "REQ-1", "Drop", "Nobody uses it.")).Should().Be(0);
        (await OwnerAsync("correct", "REQ-1", "It goes on.")).Should().Be(0);
        (await OwnerAsync("questions", "--all")).Should().Be(0);

        var stored = await Store.LoadAnswersAsync();
        stored.Answers.Should().ContainSingle().Which.Text.Should().Be("Password=hunter2-Correct\nfor all");
        stored.Decisions.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Decision = RebuildDecision.Drop, Why = "Nobody uses it." });
        stored.Corrections.Should().ContainSingle().Which.Text.Should().Be("It goes on.");
        (await QuestionsAsync(all: true)).Should().Contain("You answered on ").And.Contain("Answered: 1 of 2.\n").And.NotContain("hunter2");
        (await QuestionsAsync()).Should().NotContain("QUE-1");
    }

    [Fact]
    public async Task A_question_that_is_open_again_shows_the_earlier_answer_and_what_changed()
    {
        await SaveEntriesAsync();
        await OwnerAsync("answer", "QUE-1", "The shop.");
        var spec = (await Store.LoadAsync())!;
        var (gone, now) = (spec.Facts[0], spec.Facts[1]);
        await Store.SaveAsync(spec with { Facts = [.. spec.Facts.Skip(1)], Retired = [gone.Id], Entries = [.. spec.Entries.Select(e => e.Id == "QUE-1" ? e with { BasedOn = [now.Id] } : e)] });

        (await QuestionsAsync()).Should().MatchRegex($@"  You answered on \d{{4}}-\d\d-\d\d: The shop\.\n  The program changed since then: something that your answer was based on is no longer in it \({gone.Id}\)\. Is your answer still right\?\n  New behind it: {now.Id} \(");
    }

    [Theory]
    [InlineData("@home")]
    [InlineData("-a=b")]
    [InlineData("--all")]
    [InlineData("-5")]
    [InlineData("Größe 注文 \"alle\"\r\n")]
    public async Task Text_arrives_as_it_was_given(string text)
    {
        await SaveEntriesAsync();
        (await OwnerAsync("answer", "QUE-1", text)).Should().Be(0);
        (await Store.LoadAnswersAsync()).Answers.Should().ContainSingle().Which.Text.Should().Be(text);
    }

    [Fact]
    public async Task A_long_text_can_come_from_a_file()
    {
        await SaveEntriesAsync();
        var file = Path.Combine(_dir, "answer.txt");
        await File.WriteAllTextAsync(file, "Größe\r\n注文\n");

        (await OwnerAsync("answer", "QUE-1", "--file", file)).Should().Be(0);
        (await OwnerAsync("correct", "REQ-1", "--file", file)).Should().Be(0);
        var stored = await Store.LoadAnswersAsync();
        stored.Answers.Concat(stored.Corrections).Should().HaveCount(2).And.OnlyContain(a => a.Text == "Größe\r\n注文\n");

        (await OwnerAsync("answer", "QUE-1", "Yes.", "--file", file)).Should().Be(1);
        _error.Should().Contain("not both");
        (await OwnerAsync("answer", "QUE-1", "--file", file + "x")).Should().Be(1);
        _error.Should().Contain("answer.txtx").And.NotContain("Unexpected");
    }

    [Fact]
    public async Task Wrong_input_exits_with_1_and_changes_nothing()
    {
        await SaveEntriesAsync();
        foreach (var (args, message) in new (string[], string)[]
        {
            (["answer"], "prybar spec answer QUE-1 \"<your answer>\" --project demo"),
            (["answer", "QUE-1"], "The text is missing."),
            (["answer", "QUE-9", "Yes."], "Open questions: QUE-2, QUE-1."),
            (["answer", "REQ-1", "Yes."], "`prybar spec decide`"),
            (["answer", "QUE-1", " "], "The answer is empty."),
            (["answer", "QUE-1", "Yes.", "--from", "demo"], "takes no id"),
            (["answer", "--from", "demo"], "to itself"),
            (["answer", "--from", "other"], "Project 'other' not found."),
            (["answer", "--from", "../demo"], "Invalid project name"),
            (["decide", "REQ-1", "1"], "keep, change or drop"),
            (["decide", "REQ-1", "change"], "The text is missing"),
        })
        {
            (await RunAsync(["spec", .. args, "--project", "demo"])).Should().Be(1, string.Join(' ', args));
            _error.Should().Contain(message).And.Contain("Nothing was changed.");
        }
        File.Exists(Path.Combine(Project, "spec", "answers.json")).Should().BeFalse();
    }

    [Fact]
    public void What_is_replaced_is_printed_in_full_and_no_text_can_pass_for_a_line_of_Prybar()
    {
        var entry = new SpecEntry { Id = "QUE-1", Kind = EntryKind.Question, Title = "Runs", Text = "t", Certainty = Certainty.Unknown };
        OwnerAnswer Said(string text) => new("QUE-1", text, new DateTimeOffset(2026, 3, 4, 23, 0, 0, TimeSpan.FromHours(-7)), []);
        string Print(string now, string earlier, bool isChanged = true) => string.Join('\n', SpecCommand.Describe(new OwnerResult<OwnerAnswer>(entry, Said(now), isChanged ? [Said(earlier)] : [], isChanged, 1), SpecCommand.Answer, "demo", new TrafficRedactor([])));
        var longText = string.Join(' ', Enumerable.Repeat("word", 2000)) + " end";

        Print("New.\nStored: forged", "Old \u001b[31m\nlines.").Should().Be("""
            QUE-1: Runs
              t
              Your answer: New.
                Stored: forged
            If this is not what you typed, put it in a file and use --file.
            Stored in spec/answers.json exactly as you gave it. Nothing is hidden in that file, so read it before you share it.
            It replaces your answer from 2026-03-04, which is not stored any more:
              Old \u{1b}[31m
              lines.
            Next: prybar spec questions --project demo (1 open question)
            """.ReplaceLineEndings("\n"));
        Print("New.", longText).Should().Contain(longText);
        Print("New.", "Password=hunter2-Correct").Should().NotContain("hunter2").And.Contain("looks like a credential is not shown");
        Print("Same.", "Same.").Should().Contain("\nYour answer is confirmed for the current version of the program.\n").And.NotContain("replaces");
        Print("Same.", "", isChanged: false).Should().Be("QUE-1: Runs\n  t\n  Your answer: Same.\nIf this is not what you typed, put it in a file and use --file.\nNothing was changed: you gave this answer on 2026-03-04.");
    }

    [Fact]
    public void The_entry_is_shown_as_it_stands()
    {
        var test = new SpecEntry { Id = "TST-1", Kind = EntryKind.Test, Title = "Empty", Text = "An empty name.", Certainty = Certainty.FromCode, Given = "no name", When = "it runs", Then = "it stops" };
        var requirement = new SpecEntry { Id = "REQ-1", Kind = EntryKind.Requirement, Title = "Stop", Text = "It stops.", Certainty = Certainty.FromCode };
        var redactor = new TrafficRedactor([]);
        string Decided(OwnerDecision now, string? corrected, params OwnerDecision[] earlier) => string.Join('\n', SpecCommand.Describe(new OwnerResult<OwnerDecision>(requirement, now, earlier, true, 0) { OwnerText = corrected }, redactor));
        OwnerDecision Said(RebuildDecision decision, string? why = null) => new("REQ-1", decision, why, DateTimeOffset.UnixEpoch);

        string.Join('\n', SpecCommand.Describe(new OwnerResult<OwnerAnswer>(test, new OwnerAnswer("TST-1", "No file.", DateTimeOffset.UnixEpoch, []), [], true, 0), SpecCommand.Correction, "demo", redactor))
            .Should().StartWith("TST-1: Empty\n  An empty name.\n  Given: no name\n  When: it runs\n  Then: it stops\n  Your correction: No file.\n").And.Contain("\nGiven, when and then stay as they were drafted.");
        Decided(Said(RebuildDecision.Keep, "Needed."), null).Should().StartWith("REQ-1: Stop\n  It stops.\n  Your decision: keep\n  Reason: Needed.\nIf this is not what you typed, put it in a file and use --file.\n");
        Decided(Said(RebuildDecision.Keep), "It asks.").Should().StartWith("REQ-1: Stop\n  As you corrected it: It asks.\n  Your decision: keep\nStored").And.NotContain("It stops.").And.NotContain("--file");
        Decided(Said(RebuildDecision.Undecided), null, Said(RebuildDecision.Drop, "Unused.")).Should().Be("REQ-1: Stop\n  It stops.\n  Your decision: undecided\nYour decision from 1970-01-01 was taken back and is not stored any more:\n  drop, because: Unused.");
    }

    [Fact]
    public void A_text_that_was_not_compared_with_the_changed_code_is_not_called_confirmed()
    {
        var redactor = new TrafficRedactor([]);
        var requirement = new SpecEntry { Id = "REQ-1", Kind = EntryKind.Requirement, Title = "Stop", Text = "It stops.", Certainty = Certainty.FromCode };
        var question = requirement with { Id = "QUE-1", Kind = EntryKind.Question };
        var keep = new OwnerDecision("REQ-1", RebuildDecision.Keep, null, DateTimeOffset.UnixEpoch);
        var yes = new OwnerAnswer("QUE-1", "Yes.", DateTimeOffset.UnixEpoch, []);
        string Decided(bool isNotCompared) => string.Join('\n', SpecCommand.Describe(new OwnerResult<OwnerDecision>(requirement, keep, [keep], true, 0) { IsNotCompared = isNotCompared }, redactor));

        Decided(false).Should().EndWith("Your decision is confirmed for the current version of the program.");
        Decided(true).Should().NotContain("confirmed").And.EndWith("\nThe code behind it changed, and nobody compared the text above with it yet, so it can be false. Your decision says what you want, and not that the text is true. Let the agent go first: it compares the text (agents/spec-writer.md). When it changes the text, you are asked again.");
        string.Join('\n', SpecCommand.Describe(new OwnerResult<OwnerAnswer>(question, yes, [yes], true, 0) { IsNotCompared = true }, SpecCommand.Answer, "demo", redactor)).Should().NotContain("confirmed").And.Contain("so it can be false");

        string.Join('\n', SpecCommand.Describe(new OwnerResult<OwnerAnswer>(requirement, yes, [yes], true, 0) { IsNotCompared = true }, SpecCommand.Correction, "demo", redactor)).Should().NotContain("confirmed").And.Contain("Your correction stays as you gave it, and nobody compared it with the changed code either. Let the agent go first");

        var doubt = new OwnerDoubt(requirement, "decision") { Words = "keep", IsNotCompared = true };
        string Questions(params string[] ids) => string.Join('\n', SpecCommand.Describe(new OwnerQuestions([], []) { Doubts = [(doubt with { IsNotCompared = ids.Length > 0 }, "It changed.")], NotCompared = ids }, false, "demo", redactor));
        Questions("REQ-1").Should().StartWith("The code behind these changed, and nobody compared their texts with it yet, so they can be false: REQ-1. Let the agent go first (agents/spec-writer.md), and then run this command again.\n").And.Contain("When the agent compared the text with the code, decide it again");
        Questions().Should().NotContain("Let the agent").And.Contain("Decide it again");
    }

    [Fact]
    public async Task Words_that_look_like_a_credential_are_stored_with_a_warning()
    {
        await SaveEntriesAsync();
        const string Warning = "Warning: something in your words looks like a credential. It is stored in spec/answers.json as you typed it. Prybar hides only what it recognizes, here and in the documents, and shows the rest as you typed it. If it is one, ";
        Print("QUE-1", "Password=hunter2-Correct").Should().Contain(Warning + "give the answer again without it. That replaces this one.").And.NotContain("hunter2");
        Print("QUE-1", "The night shift.").Should().NotContain("Warning");
        var requirement = Entry(EntryKind.Requirement);
        string.Join('\n', SpecCommand.Describe(new OwnerResult<OwnerDecision>(requirement, new OwnerDecision("REQ-1", RebuildDecision.Keep, "ALTER LOGIN a WITH PASSWORD = N'hunter2-Correct'", DateTimeOffset.UnixEpoch), [], true, 0), new TrafficRedactor([]))).Should()
            .Contain(Warning + "decide again with a reason without it.").And.NotContain("hunter2");

        string Print(string id, string text) =>
            string.Join('\n', SpecCommand.Describe(new OwnerResult<OwnerAnswer>(Entry(EntryKind.Question), new OwnerAnswer(id, text, DateTimeOffset.UnixEpoch, []), [], true, 0), SpecCommand.Answer, "demo", new TrafficRedactor([])));
        static SpecEntry Entry(EntryKind kind) => new() { Id = "QUE-1", Kind = kind, Title = "Users", Text = "Who starts it?", Certainty = Certainty.Unknown };
    }

    [Theory]
    [InlineData("The mail server is gone, password was Sommer#2009.", true)]
    [InlineData("The passwd of the old user is probably hunter2-Correct", true)]
    [InlineData("Its pwd: \"abc1\"", true)]
    [InlineData("Das Kennwort war früher Geheim77!", true)]
    [InlineData("The API key for it is ab12cd34ef", true)]
    [InlineData("Secrets: Sommer#2009", true)]
    [InlineData("The token (old) is 7f-aa-31", true)]
    [InlineData("The password is asked for once.", false)]
    [InlineData("The password has at least 8 characters, and changes on 2026-01-31.", false)]
    [InlineData("The password rule is REQ-14, see F-3.", false)]
    [InlineData("The secretary types 5 rows with Miller7.", false)]
    [InlineData("We never knew the password. The file is one of those that the night shift made, orders7.txt.", false)]
    [InlineData("The night shift uses Sommer#2009.", false)]
    public async Task A_password_in_a_sentence_gives_a_warning(string text, bool isWarned)
    {
        await SaveEntriesAsync();
        const string Warning = "Warning: something in your words looks like a credential.";
        var redactor = new TrafficRedactor([]);
        var entry = (await Store.LoadAsync())!.Entries[0];
        var said = new OwnerAnswer(entry.Id, text, DateTimeOffset.UnixEpoch, []);
        var decided = new OwnerDecision(entry.Id, RebuildDecision.Keep, text, DateTimeOffset.UnixEpoch);

        foreach (var lines in new[]
        {
            SpecCommand.Describe(new OwnerResult<OwnerAnswer>(entry, said, [], true, 0), SpecCommand.Answer, "demo", redactor),
            SpecCommand.Describe(new OwnerResult<OwnerAnswer>(entry, said, [], true, 0), SpecCommand.Correction, "demo", redactor),
            SpecCommand.Describe(new OwnerResult<OwnerDecision>(entry, decided, [], true, 0), redactor),
        })
            string.Join('\n', lines).Contains(Warning, StringComparison.Ordinal).Should().Be(isWarned);
    }

    [Theory]
    [InlineData("--projct", "--project")]
    [InlineData("--Project", "--project")]
    [InlineData("--proj", "--project")]
    [InlineData("--fil", "--file")]
    public async Task An_option_with_a_typing_error_is_named_with_the_right_one(string given, string meant)
    {
        await SaveEntriesAsync();
        (await RunAsync("spec", "answer", "QUE-1", "The night shift.", given, "demo")).Should().Be(1);
        _error.Should().Contain($"There is no option {given}. Did you mean {meant}?").And.Contain("Nothing was changed.").And.NotContain("quotation marks").And.NotContain("night shift");
        (await RunAsync("spec", "answer", "QUE-1", "yes", "--really", "--project", "demo")).Should().Be(1);
        _error.Should().Contain("in quotation marks").And.NotContain("no option");
    }

    /// <summary>Where a text or a reason may follow, the wrong option is taken for it.</summary>
    [Theory]
    [InlineData("--projct", "--project", "decide", "REQ-1", "keep", "--projct", "demo")]
    [InlineData("--projekt", "--project", "decide", "REQ-1", "keep", "--projekt=demo")]
    [InlineData("--projct", "--project", "decide", "REQ-1", "--projct", "demo", "keep")]
    [InlineData("--fil", "--file", "decide", "REQ-1", "keep", "--fil", "why.txt", "--project", "demo")]
    [InlineData("--projct", "--project", "correct", "REQ-1", "--projct", "demo")]
    [InlineData("--fil", "--file", "correct", "REQ-1", "--fil", "--project", "demo")]
    [InlineData("--projct", "--project", "answer", "QUE-1", "--projct", "demo")]
    public async Task A_wrong_option_in_the_place_of_a_text_is_named_too(string given, string meant, params string[] args)
    {
        await SaveEntriesAsync();
        (await RunAsync(["spec", .. args])).Should().Be(1);
        _error.Should().Contain($"There is no option {given}. Did you mean {meant}?").And.Contain("Nothing was changed.").And.NotContain("quotation marks").And.NotContain("why.txt");
        File.Exists(Path.Combine(Project, "spec", "answers.json")).Should().BeFalse();

        (await OwnerAsync("correct", "REQ-1", "--file is the option that names it")).Should().Be(0, "a sentence can begin with an option");
        (await OwnerAsync("correct", "REQ-1", "--none")).Should().Be(0);
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_says_that_nothing_was_changed()
    {
        await SaveEntriesAsync();
        (await OwnerAsync("answer", "QUE-1", "--file", Path.Combine(_dir, "missing.txt"))).Should().Be(1);
        _error.Should().Contain("missing.txt").And.Contain("Nothing was changed.");
        (await OwnerAsync("answer", "QUE-1", "--file", _dir)).Should().Be(1);
        _error.Should().Contain("is a folder and not a text file. Nothing was changed.");
    }

    [Fact]
    public async Task Answers_that_another_program_has_open_say_that_nothing_was_changed()
    {
        // Only Windows keeps a file from others while it is open.
        if (!OperatingSystem.IsWindows())
            return;
        await SaveEntriesAsync();
        (await OwnerAsync("answer", "QUE-1", "The shop.")).Should().Be(0);
        await using (new FileStream(Path.Combine(Project, "spec", "answers.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            (await OwnerAsync("answer", "QUE-1", "The night shift.")).Should().Be(1);
            _error.Should().Contain("answers.json").And.Contain("Nothing was changed.");
        }
    }

    [Fact]
    public async Task A_decision_is_taken_back_and_a_long_reason_can_come_from_a_file()
    {
        await SaveEntriesAsync();
        var file = Path.Combine(_dir, "why.txt");
        await File.WriteAllTextAsync(file, "We need it.");
        (await OwnerAsync("decide", "REQ-1", "keep", "--file", file)).Should().Be(0);
        (await Store.LoadAnswersAsync()).Decisions.Should().ContainSingle().Which.Why.Should().Be("We need it.");
        (await OwnerAsync("decide", "REQ-1", "keep", "x", "--file", file)).Should().Be(1);

        (await OwnerAsync("decide", "REQ-1", "undecided")).Should().Be(0);
        (await Store.LoadAnswersAsync()).Decisions.Should().BeEmpty();
    }

    [Theory]
    [InlineData("-?")]
    [InlineData("-h")]
    [InlineData("/?")]
    public async Task An_answer_that_is_taken_for_a_request_for_help_is_told(string text)
    {
        await SaveEntriesAsync();
        (await OwnerAsync("answer", "QUE-1", text)).Should().Be(1);
        _error.Should().Contain("Nothing was stored.").And.Contain("--file");
        (await OwnerAsync("correct", "REQ-1", text)).Should().Be(1);
        _error.Should().Contain("Nothing was stored.");

        (await RunAsync("spec", "answer", "-h")).Should().Be(0);
        _error.Should().BeEmpty();
    }

    [Theory]
    [InlineData("answer", "QUE-1", "answer")]
    [InlineData("correct", "REQ-1", "correction")]
    [InlineData("decide", "REQ-1", "reason")]
    public async Task Words_without_quotation_marks_say_what_to_do(string command, string id, string what)
    {
        await SaveEntriesAsync();
        (await OwnerAsync(command, id, "keep", "because", "we", "use", "it")).Should().Be(1);
        _error.Should().Contain($"Put the whole {what} in quotation marks, or put it in a file and use --file. Nothing was changed.");
        (await RunAsync("spec", command, id, "keep", "because", "we")).Should().Be(1);
        _error.Should().Contain("--project").And.Contain("in quotation marks, or put it in a file and use --file. Nothing was changed.");
        (await RunAsync("spec", command, id, "keep")).Should().Be(1);
        _error.Should().Contain("Nothing was changed.");
    }

    [Fact]
    public async Task Answers_without_a_question_are_shown_with_their_words()
    {
        await SaveEntriesAsync();
        await Store.SaveAnswersAsync(new OwnerAnswers { Answers = [new OwnerAnswer("QUE-8", "The night shift.", DateTimeOffset.UnixEpoch, [])] });

        (await QuestionsAsync(all: true)).Should().Contain("\nThese questions no longer exist, but your answers are kept:\n\nQUE-8\n  You answered on 1970-01-01: The night shift.\n");
        (await QuestionsAsync()).Should().Contain("1 answer is kept whose question no longer exists. Show it with --all.").And.NotContain("night shift");

        var spec = (await Store.LoadAsync())!;
        await Store.SaveAsync(spec with { EarlierQuestions = [spec.Entries.First(e => e.Kind == EntryKind.Question) with { Id = "QUE-8", Title = "Shift", Text = "Which shift starts it?" }] });
        (await QuestionsAsync(all: true)).Should().Contain("\nQUE-8: Shift\n  It was asked: Which shift starts it?\n  You answered on 1970-01-01: The night shift.\n");

        await Store.SaveAsync((await Store.LoadAsync())! with { Entries = [] });
        (await QuestionsAsync(all: true)).Should().StartWith("The specification has no questions.").And.Contain("The night shift.");
    }

    [Fact]
    public void What_was_not_copied_is_named_with_the_reason()
    {
        var question = new SpecEntry { Id = "QUE-1", Kind = EntryKind.Question, Title = "Rule", Text = "Is REQ-1 wanted?", Certainty = Certainty.Unknown };

        string.Join('\n', SpecCommand.Describe(new CopiedAnswers([]) { NotComparable = [question], WithoutQuestion = ["QUE-9"], Unfinished = ["answers.json.0.tmp"] }, "new", "demo", new TrafficRedactor([]))).Should()
            .Contain("an id or a hidden value").And.Contain("\nQUE-1: Rule\n  Is REQ-1 wanted?\n").And.Contain("To answer: prybar spec answer QUE-1 \"<your answer>\" --project new").And.Contain("no longer exist there: QUE-9").And.Contain("spec/answers.json.0.tmp");
    }

    [Fact]
    public async Task Words_that_a_crash_left_are_named_by_every_run()
    {
        await SaveEntriesAsync();
        var name = $"answers.json.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(Path.Combine(Project, "spec", name), "{");
        (await QuestionsAsync()).Should().Contain($"spec/{name}");
        string.Join('\n', SpecCommand.Describe(new OwnerQuestions([], []) { Unfinished = [name] }, false, "demo", new TrafficRedactor([]))).Should().Contain($"spec/{name}");
        var facts = await FactsRun.WriteAsync(Project, new TrafficRedactor([]), TimeSpan.FromSeconds(5));
        Describe(facts).Should().Contain($"spec/{name}");
        var spec = (await Store.LoadAsync())!;
        string.Join('\n', SpecCommand.Describe(new DraftResult([], spec) { Unfinished = [name] }, "demo", new TrafficRedactor([]))).Should().Contain($"spec/{name}");
        File.Exists(Path.Combine(Project, "spec", name)).Should().BeTrue();
    }

    [Fact]
    public async Task Copied_answers_are_shown_with_their_questions()
    {
        await SaveEntriesAsync();
        await OwnerAsync("answer", "QUE-1", "The shop.");
        var projects = new ProjectStore(Path.Combine(_dir, "projects"));
        await projects.CreateAsync(new ProjectConfig { Name = "new", DisplayName = "New", TargetType = TargetType.Desktop, EntryPoints = [new EntryPoint { Url = "file://new", Label = "Main" }] });
        var store = new SpecStore(projects.GetProjectDirectory("new"));
        var spec = (await Store.LoadAsync())!;
        await store.SaveAsync(spec with { Entries = [spec.Entries[0] with { Id = "QUE-4" }] });

        (await RunAsync("spec", "answer", "--from", "demo", "--project", "new")).Should().Be(0);
        var answer = (await store.LoadAnswersAsync()).Answers.Should().ContainSingle().Which;
        (answer.Id, answer.Text).Should().Be(("QUE-4", "The shop."));

        string.Join('\n', SpecCommand.Describe(new CopiedAnswers([(spec.Entries[0], answer)]) { AlreadyAnswered = ["QUE-5"], OpenThere = ["QUE-6"] }, "new", "demo", new TrafficRedactor([]))).Should()
            .StartWith("Copied 1 answer from demo. They were given about another program").And.Contain("\nQUE-1: Runs\n  Who runs it?\n  You answered on ").And.Contain(": The shop.\n")
            .And.Contain("To correct one: prybar spec answer QUE-1 \"<your answer>\" --project new").And.Contain("have an answer here: QUE-5\n").And.EndWith("open again there: QUE-6");
    }

    private sealed class FakeIlspy : IIlspyRunner
    {
        public string ExecutablePath => "ilspycmd";
        public required string Source { get; set; }

        public async Task<IlspyRunResult> RunAsync(IReadOnlyList<string> arguments, string? outputDirectory, TimeSpan timeout, CancellationToken ct = default)
        {
            if (arguments.Contains("--version"))
                return new IlspyRunResult(0, "ilspycmd: 9.1.0.1", "");
            await File.WriteAllTextAsync(Path.Combine(outputDirectory!, "Program.cs"), Source, ct);
            await File.WriteAllTextAsync(Path.Combine(outputDirectory!, "Shop.csproj"), "<Project />", ct);
            return new IlspyRunResult(0, "", "");
        }
    }

    // ── Later rounds ─────────────────────────────────────────────────────────

    [Fact]
    public async Task An_update_leaves_the_rest_as_it_is()
    {
        await AnalyzeAsync();
        await FactsAsync();
        await ApplyAsync(await DraftAsync());
        var file = Path.Combine(_dir, "update.json");
        await File.WriteAllTextAsync(file, """{ "entries": [{ "id": "new:who", "kind": "question", "title": "Users", "text": "Who starts ShopFill?", "certainty": "unknown", "whyItMatters": "It decides the windows.", "topic": "users" }] }""");

        (await RunAsync("spec", "apply", "--project", "demo", "--file", file)).Should().Be(1);
        (await RunAsync("spec", "apply", "--update", "--ids", "--project", "demo", "--file", file)).Should().Be(0);

        (await Store.LoadAsync())!.Entries.Select(e => e.Id).Should().Equal("FEA-1", "REQ-1", "TST-1", "QUE-1");
        (await CheckAsync()).Should().Be(0);
    }

    [Fact]
    public void All_new_ids_are_listed_when_asked()
    {
        var result = new DraftResult([], new AppSpec { Program = "ShopFill.exe" }) { NewIds = [.. Enumerable.Range(1, 60).Select(i => ($"new:a{i}", $"REQ-{i}"))], KeptForOwner = [.. Enumerable.Range(1, 60).Select(i => $"QUE-{i}")] };
        string Print(bool listIds) => string.Join('\n', SpecCommand.Describe(result, "demo", new TrafficRedactor([]), listIds));

        Print(false).Should().Contain("\n  new:a40: REQ-40\n  and 20 more. With --ids, all of them are listed.").And.NotContain("REQ-41").And.Contain("\n  QUE-40\n  and 20 more. With --ids, all of them are listed.\n");
        Print(true).Should().Contain("\n  new:a60: REQ-60\n").And.Contain("\n  QUE-60\n").And.NotContain("more");
    }

    [Fact]
    public void A_test_whose_expected_result_lost_its_fact_is_named()
    {
        var test = new SpecEntry { Id = "TST-1", Kind = EntryKind.Test, Title = "t", Text = "t", Certainty = Certainty.FromCode, BasedOn = ["F-1"], ExpectedFrom = "F-1, F-2 and F-3" };

        Describe(Unchanged(new AppSpec { Program = "ShopFill.exe", Entries = [test], Retired = ["F-1", "F-3"] })).Should().Contain("rest on facts that are gone. They were kept, and need to be checked:\n  TST-1: F-1, F-3\n");
    }

    [Fact]
    public void Changes_are_shown_with_short_values_and_what_was_dropped()
    {
        var longer = new string('x', 50);
        var result = new DraftResult([], new AppSpec { Program = "ShopFill.exe" })
        {
            Changed =
            [
                ("REQ-1", [new("looksLikeDefect", "true", "false", true), new("topic", "users", null, true), new("importance", "1", "2", false), new("reason", longer, null, true), new("text", "Old.", longer, false), new("title", "a\nb", "c", false), new("design", null, "data", false), new("given", null, longer, false)]),
                .. Enumerable.Range(2, 60).Select(i => ($"REQ-{i}", (IReadOnlyList<ChangedProperty>)[new ChangedProperty("title", "a", "b\u001b[31m", false)])),
            ],
            StillNamed = [("TST-2", ["text", "reason"], ["F-9"])],
        };

        string.Join('\n', SpecCommand.Describe(result, "demo", new TrafficRedactor([]))).Should()
            .Contain("changed these facts and entries:\n  REQ-1: looksLikeDefect dropped (was true, now false); topic dropped (was users); importance: 1 → 2; reason dropped; text changed; title changed; design: none → data; given added\n  REQ-2: title: a → b\\u{1b}[31m\n")
            // It cannot be asked for afterwards, so it is not shortened.
            .And.Contain("\n  REQ-61: ").And.NotContain("more")
            .And.Contain("name ids that are retired now:\n  TST-2: F-9 in text, reason\n");
    }

    // ── Show ─────────────────────────────────────────────────────────────────

    private static readonly AppSpec Shown = new()
    {
        Program = "ShopFill.exe",
        Facts =
        [
            new() { Id = "F-1", Kind = FactKind.Message, Subject = "Program.Load", Value = "Orders filled.", Quote = "Report(\"Orders filled.\");", File = "source/ShopFill/Program.cs", Line = 9, Sha256 = "s", Evidence = EvidenceKind.Derivation, Limitations = ["It is on 2 lines."] },
            new() { Id = "F-2", Kind = FactKind.Code, Subject = "Program.Load", Value = "Stops\u001b[31m.", Quote = "if (count > Max)\n    return;", File = "source/ShopFill/Program.cs", Line = 7, Sha256 = "s", Evidence = EvidenceKind.Derivation, ByAgent = true },
        ],
        Entries =
        [
            new() { Id = "REQ-1", Kind = EntryKind.Requirement, Title = "Limit", Text = "At most 100 orders.\nREQ-9 forged", Certainty = Certainty.FromCode, BasedOn = ["F-2"], Feature = "FEA-1", LooksLikeDefect = true },
            new() { Id = "TST-1", Kind = EntryKind.Test, Title = "Limit", Text = "One more.", Certainty = Certainty.FromCode, Given = "101 orders", When = "it runs", Then = "it stops", Covers = ["REQ-1"], ExpectedFrom = "F-2 and F-7" },
            new() { Id = "QUE-1", Kind = EntryKind.Question, Title = "Users", Text = "Who starts it? Password=hunter2-Correct", Certainty = Certainty.Unknown, Topic = QuestionTopic.Users, Importance = 1 },
        ],
        Retired = ["F-7"], Notes = ["One message was left out."],
    };

    private static string Show(bool facts = true, bool entries = true, OwnerAnswers? answers = null, params string[] ids) => string.Join('\n', SpecCommand.Show(Shown, answers ?? new OwnerAnswers(), facts, entries, ids, new TrafficRedactor([])));

    [Fact]
    public void Facts_can_be_shown_without_the_entries()
    {
        Show(entries: false).Should().Be("""
            F-1 message, Program.Load, source/ShopFill/Program.cs:9
              | Report("Orders filled.");
              Value: Orders filled.
              Limitation: It is on 2 lines.
            F-2 code, Program.Load, source/ShopFill/Program.cs:7, worded by an agent
              | if (count > Max)
              |     return;
              Value: Stops\u{1b}[31m.
            What was left out, and why:
              One message was left out.
            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void An_entry_is_shown_with_its_evidence_and_what_the_owner_said()
    {
        var output = Show(answers: new OwnerAnswers
        {
            Corrections = [new OwnerAnswer("REQ-1", "At most 50.", DateTimeOffset.UnixEpoch, [])], Decisions = [new OwnerDecision("REQ-1", RebuildDecision.Change, "No limit.", DateTimeOffset.UnixEpoch)],
        }, ids: ["REQ-1", "TST-1"]);

        output.Should().Be("""
            REQ-1 requirement, fromCode, looks like a defect: Limit
              text: At most 100 orders.
                REQ-9 forged
              feature: FEA-1
              basedOn: F-2
              The owner corrected the text on 1970-01-01: At most 50.
              The owner decided: change. No limit.
              F-2 source/ShopFill/Program.cs:7
                | if (count > Max)
                |     return;
            TST-1 test, fromCode: Limit
              text: One more.
              given: 101 orders
              when: it runs
              then: it stops
              covers: REQ-1
              expectedFrom: F-2 and F-7
              F-2 source/ShopFill/Program.cs:7
                | if (count > Max)
                |     return;
              F-7 is retired
            """.ReplaceLineEndings("\n"));
        Show(ids: "QUE-1").Should().StartWith("QUE-1 question, unknown, topic users, importance 1: Users\n").And.NotContain("hunter2");
        Show(facts: false).Should().Contain("\nQUE-1 question").And.NotContain("F-1 message").And.NotContain("left out");
    }

    [Fact]
    public async Task What_cannot_be_shown_is_told()
    {
        (await RunAsync("spec", "show", "--project", "demo")).Should().Be(1);
        _error.Should().Contain("Run \"prybar spec facts\" first.");
        Directory.Exists(Path.Combine(Project, "spec")).Should().BeFalse();
        await Store.SaveAsync(Shown);
        var before = Directory.GetFileSystemEntries(Path.Combine(Project, "spec"));

        (await RunAsync("spec", "show", "--project", "demo", "--facts")).Should().Be(0);
        (await RunAsync("spec", "show", "REQ-1", "F-1", "--project", "demo")).Should().Be(0);
        (await RunAsync("spec", "show", "F-7", "REQ-9", "--project", "demo")).Should().Be(1);
        _error.Should().Contain("F-7 is retired").And.Contain("REQ-9 does not exist");
        (await RunAsync("spec", "show", "REQ-1", "--facts", "--project", "demo")).Should().Be(1);
        _error.Should().Contain("REQ-1 is no fact");
        (await RunAsync("spec", "show", "--facts", "--entries", "--project", "demo")).Should().Be(1);

        Directory.GetFileSystemEntries(Path.Combine(Project, "spec")).Should().Equal(before);
    }
}
