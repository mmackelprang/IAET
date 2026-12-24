using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Core.Utilities;

namespace Prybar.Specification.Tests;

public sealed class SpecStoreTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 12, 23, 10, 30, 0, TimeSpan.FromHours(1));

    private readonly string _project = Directory.CreateTempSubdirectory("prybar-spec-").FullName;
    private readonly SpecStore _store;

    public SpecStoreTests() => _store = new SpecStore(_project);

    private string SpecPath => Path.Combine(_project, "spec", "spec.json");
    private string AnswersPath => Path.Combine(_project, "spec", "answers.json");

    private static SpecFact Fact(string id) => new()
    {
        Id = id,
        Kind = FactKind.SqlText,
        Subject = "ShopFill.Program.Main",
        Value = "reads dbo.shop_Orders",
        Quote = "SELECT Id FROM dbo.shop_Orders",
        File = "ShopFill/Program.cs",
        Line = 12,
        Sha256 = new string('a', 64),
        Evidence = EvidenceKind.Derivation,
        ByAgent = true,
        Limitations = ["Decompiled code."],
    };

    private static SpecEntry Entry(string id, EntryKind kind) => new()
    {
        Id = id,
        Kind = kind,
        Title = "Orders are read",
        Text = "The program reads all orders.",
        Certainty = Certainty.FromCode,
    };

    private static readonly AppSpec Spec = new()
    {
        Program = "ShopFill.exe",
        Facts = [Fact("F-1")],
        Entries =
        [
            Entry("REQ-1", EntryKind.Requirement) with { BasedOn = ["F-1"], Feature = "FEA-1", LooksLikeDefect = true, NoTestReason = "Needs a database.", Reason = "One query." },
            Entry("DES-1", EntryKind.Design) with { Design = DesignKind.ExternalSystem },
            Entry("TST-1", EntryKind.Test) with { Given = "two orders", When = "the program runs", Then = "both are read", Covers = ["REQ-1"], ExpectedFrom = "F-1" },
            Entry("QUE-1", EntryKind.Question) with { WhyItMatters = "Decides the table.", ProposedAnswer = "Yes", Affects = ["REQ-1"], Importance = 1 },
        ],
        LastIds = new Dictionary<string, int> { ["F"] = 1, ["REQ"] = 4 },
        Retired = ["REQ-4"],
        Notes = ["2 files were left out: not decompiled."],
    };

    private static readonly OwnerAnswers Answers = new()
    {
        Answers = [new OwnerAnswer("QUE-1", "Yes, \"always\".", At, ["F-1"])],
        Decisions = [new OwnerDecision("REQ-1", RebuildDecision.Keep, null, At), new OwnerDecision("REQ-2", RebuildDecision.Drop, "Not used.", At)],
        Corrections = [new OwnerAnswer("REQ-1", "Only open orders.", At, [])],
    };

    [Fact]
    public async Task Spec_and_answers_survive_a_round_trip()
    {
        await _store.SaveAsync(Spec);
        await _store.SaveAnswersAsync(Answers);

        (await _store.LoadAsync()).Should().BeEquivalentTo(Spec);
        (await _store.LoadAnswersAsync()).Should().BeEquivalentTo(Answers);
        (await File.ReadAllTextAsync(SpecPath)).Should().Contain("\"kind\": \"sqlText\"").And.Contain("\"REQ\": 4");
    }

    [Fact]
    public async Task Nothing_stored_is_no_specification_and_no_answers()
    {
        (await _store.LoadAsync()).Should().BeNull();
        (await _store.LoadAnswersAsync()).Should().BeEquivalentTo(new OwnerAnswers());
        Directory.Exists(_store.Folder).Should().BeFalse("reading creates nothing");
    }

    [Theory]
    [InlineData("{")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("""{ "version": 1 }""")]
    [InlineData("""{ "program": "ShopFill.exe", "facts": null }""")]
    [InlineData("""{ "program": "ShopFill.exe", "Facts": [] }""")]
    [InlineData("""{ "program": "ShopFill.exe", "remarks": [] }""")]
    [InlineData("""{ "program": "ShopFill.exe", "facts": [null] }""")]
    [InlineData("""{ "program": "ShopFill.exe", "facts": [{ "kind": "table", "subject": "a", "value": "b", "quote": "c", "file": "d", "sha256": "e", "evidence": "observation" }] }""")]
    public async Task A_damaged_file_is_reported_and_kept(string content)
    {
        Directory.CreateDirectory(_store.Folder);
        await File.WriteAllTextAsync(SpecPath, content);

        var load = () => _store.LoadAsync();
        var save = () => _store.SaveAsync(Spec);

        (await load.Should().ThrowAsync<InvalidDataException>()).Which.Message.Should().Contain(SpecPath);
        (await save.Should().ThrowAsync<InvalidDataException>()).Which.Message.Should().Contain(SpecPath);
        (await File.ReadAllTextAsync(SpecPath)).Should().Be(content);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("""{ "Answers": [{ "id": "QUE-1", "text": "Yes", "at": "2026-12-23T10:30:00+01:00", "facts": [] }] }""")]
    [InlineData("""{ "remarks": [] }""")]
    [InlineData("""{ "answers": [{ "id": "QUE-1", "text": "Yes", "at": "2026-12-23T10:30:00+01:00", "facts": [] }], "answers": [] }""")]
    [InlineData("""{ "answers": [{ "id": "QUE-1", "text": "Yes", "at": "2026-12-23T10:30:00+01:00" }] }""")]
    [InlineData("""{ "decisions": [{ "id": "REQ-1", "at": "2026-12-23T10:30:00+01:00" }] }""")]
    public async Task Damaged_answers_are_reported_and_kept(string content)
    {
        Directory.CreateDirectory(_store.Folder);
        await File.WriteAllTextAsync(AnswersPath, content);

        var load = () => _store.LoadAnswersAsync();
        var save = () => _store.SaveAnswersAsync(Answers);

        (await load.Should().ThrowAsync<InvalidDataException>()).Which.Message.Should().Contain(AnswersPath);
        (await save.Should().ThrowAsync<InvalidDataException>()).Which.Message.Should().Contain(AnswersPath);
        (await File.ReadAllTextAsync(AnswersPath)).Should().Be(content);
    }

    [Fact]
    public async Task A_file_of_a_newer_Prybar_is_reported_and_kept()
    {
        const string content = """{ "version": 2, "program": "ShopFill.exe", "screens": [] }""";
        Directory.CreateDirectory(_store.Folder);
        await File.WriteAllTextAsync(SpecPath, content);

        var load = () => _store.LoadAsync();
        var save = () => _store.SaveAsync(Spec);

        (await load.Should().ThrowAsync<InvalidDataException>()).Which.Message.Should().Contain(SpecPath).And.Contain("newer Prybar");
        (await save.Should().ThrowAsync<InvalidDataException>()).Which.Message.Should().Contain("newer Prybar");
        (await File.ReadAllTextAsync(SpecPath)).Should().Be(content);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public async Task A_version_that_never_was_is_refused(string version)
    {
        var content = $$"""{ "version": {{version}}, "answers": [] }""";
        Directory.CreateDirectory(_store.Folder);
        await File.WriteAllTextAsync(AnswersPath, content);

        foreach (var run in new Func<Task>[] { () => _store.LoadAnswersAsync(), () => _store.SaveAnswersAsync(Answers) })
            (await run.Should().ThrowAsync<InvalidDataException>()).Which.Message.Should().Contain(AnswersPath).And.Contain($"version {version},").And.Contain("Nothing was changed.");
        (await File.ReadAllTextAsync(AnswersPath)).Should().Be(content);
    }

    [Theory]
    [InlineData("""{ "version": 2, "answers": [], "remarks": [] }""")]
    [InlineData("""{ "version": 2, "answers": [{ "id": "QUE-1", "text": "Yes", "at": "2026-12-23T10:30:00+01:00", "facts": [] }] }""")]
    public async Task Answers_of_a_newer_Prybar_are_reported_and_kept(string content)
    {
        Directory.CreateDirectory(_store.Folder);
        await File.WriteAllTextAsync(AnswersPath, content);

        var load = () => _store.LoadAnswersAsync();
        var save = () => _store.SaveAnswersAsync(Answers);

        foreach (var error in new[] { (await load.Should().ThrowAsync<InvalidDataException>()).Which, (await save.Should().ThrowAsync<InvalidDataException>()).Which })
            error.Message.Should().Contain(AnswersPath).And.Contain("newer Prybar").And.Contain("Nothing was changed.").And.NotContain("damaged");
        (await File.ReadAllTextAsync(AnswersPath)).Should().Be(content);
        Directory.EnumerateFiles(_store.Folder).Should().ContainSingle();
    }

    [Fact]
    public async Task Answers_without_a_version_are_read_and_get_one_with_the_next_words()
    {
        Directory.CreateDirectory(_store.Folder);
        await File.WriteAllTextAsync(AnswersPath, """{ "answers": [{ "id": "QUE-1", "text": "Yes", "at": "2026-12-23T10:30:00+01:00", "facts": ["F-1"] }] }""");

        var stored = await _store.LoadAnswersAsync();
        (await File.ReadAllTextAsync(AnswersPath)).Should().NotContain("version", "reading changes nothing");
        await _store.SaveAnswersAsync(stored with { Decisions = Answers.Decisions });

        (await File.ReadAllTextAsync(AnswersPath)).Should().MatchRegex(@"\A\{\s*""version"": 1,");
        var again = await _store.LoadAnswersAsync();
        again.Answers.Should().BeEquivalentTo(stored.Answers).And.ContainSingle();
        again.Decisions.Should().BeEquivalentTo(Answers.Decisions);
    }

    [Fact]
    public async Task Earlier_answers_stay_when_the_new_ones_cannot_be_written()
    {
        await _store.SaveAnswersAsync(Answers);
        var before = await File.ReadAllBytesAsync(AnswersPath);
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();

        await FluentActions.Awaiting(() => _store.SaveAnswersAsync(new OwnerAnswers(), stop.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await File.ReadAllBytesAsync(AnswersPath)).Should().Equal(before);
        Directory.EnumerateFiles(_store.Folder).Should().ContainSingle();
    }

    [Fact]
    public async Task A_file_that_is_open_elsewhere_for_a_moment_is_waited_for()
    {
        await _store.SaveAnswersAsync(Answers);
        Task<OwnerAnswers> load;
        using (new FileStream(AnswersPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            load = _store.LoadAnswersAsync();
            load.IsCompleted.Should().BeFalse();
        }

        (await load).Should().BeEquivalentTo(Answers);
    }

    [Fact]
    public async Task Saving_the_specification_does_not_touch_answers()
    {
        await _store.SaveAnswersAsync(Answers);
        var before = await File.ReadAllBytesAsync(AnswersPath);

        await _store.SaveAsync(Spec);

        (await File.ReadAllBytesAsync(AnswersPath)).Should().Equal(before);
    }

    [Fact]
    public async Task A_second_run_waits_for_the_first()
    {
        var first = await _store.LockAsync(TimeSpan.Zero);
        var second = new SpecStore(_project).LockAsync(TimeSpan.FromSeconds(30));
        second.IsCompleted.Should().BeFalse();

        first.Dispose();

        (await second).Dispose();
    }

    [Fact]
    public async Task The_wait_for_another_run_ends_with_an_error_that_names_the_lock()
    {
        using var held = await _store.LockAsync(TimeSpan.Zero);

        var act = () => new SpecStore(_project).LockAsync(TimeSpan.FromMilliseconds(150));

        var error = (await act.Should().ThrowAsync<IOException>()).Which;
        error.Message.Should().Contain("another run").And.Contain(Path.Combine(_store.Folder, ".lock"));
        FileInUse.Is(error).Should().BeTrue();
    }

    [Fact]
    public async Task A_lock_that_cannot_be_set_is_not_blamed_on_another_run()
    {
        Directory.CreateDirectory(Path.Combine(_store.Folder, ".lock"));

        var act = () => _store.LockAsync(TimeSpan.FromMinutes(1));

        (await act.Should().ThrowAsync<IOException>()).Which.Message.Should().Contain("cannot be set").And.NotContain("another run");
    }

    [Fact]
    public void Ids_continue_after_the_highest_one_ever_used()
    {
        var ids = new SpecIds(new AppSpec { Program = "ShopFill.exe", LastIds = new Dictionary<string, int> { ["REQ"] = 7 } }, new OwnerAnswers());

        ids.Next("REQ").Should().Be("REQ-8");
        ids.Next("REQ").Should().Be("REQ-9");
        ids.Next("F").Should().Be("F-1");
        ids.LastIds.Should().BeEquivalentTo(new Dictionary<string, int> { ["REQ"] = 9, ["F"] = 1 });
    }

    [Fact]
    public void Ids_in_use_or_retired_are_never_given_out_again()
    {
        var ids = new SpecIds(new AppSpec
        {
            Program = "ShopFill.exe",
            Facts = [Fact("F-12"), Fact("F-3")],
            Entries = [Entry("FEA-5", EntryKind.Feature), Entry("made up", EntryKind.Feature)],
            Retired = ["REQ-9", "FEA-2"],
            LastIds = new Dictionary<string, int> { ["F"] = 2, ["FEA"] = 1, ["REQ"] = 1 },
        }, new OwnerAnswers());

        ids.LastIds.Should().BeEquivalentTo(new Dictionary<string, int> { ["F"] = 12, ["FEA"] = 5, ["REQ"] = 9 });
        ids.Next("F").Should().Be("F-13");
        ids.Next("FEA").Should().Be("FEA-6");
        ids.Next("REQ").Should().Be("REQ-10");
    }

    [Fact]
    public void Ids_that_only_the_answers_still_have_are_never_given_out_again()
    {
        var ids = new SpecIds(new AppSpec { Program = "ShopFill.exe" }, new OwnerAnswers
        {
            Answers = [new OwnerAnswer("QUE-3", "Yes", At, ["F-7"])],
            Decisions = [new OwnerDecision("REQ-14", RebuildDecision.Keep, null, At)],
            Corrections = [new OwnerAnswer("DES-2", "Only open orders.", At, ["F-9"])],
        });

        ids.Next("QUE").Should().Be("QUE-4");
        ids.Next("REQ").Should().Be("REQ-15");
        ids.Next("DES").Should().Be("DES-3");
        ids.Next("F").Should().Be("F-10");
    }

    public void Dispose() => Directory.Delete(_project, recursive: true);
}
