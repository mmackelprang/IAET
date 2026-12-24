using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Prybar.Export;
using Prybar.Native;
using static Prybar.Specification.Tests.SpecFolder;

namespace Prybar.Specification.Tests;

public sealed class DraftRunTests : IDisposable
{
    private readonly SpecFolder _folder = new();
    private readonly TrafficRedactor _redactor = new([]);

    private string DraftPath => Path.Combine(_folder.Project, "draft.json");
    private string SpecPath => Path.Combine(_folder.Folder, "spec.json");

    public DraftRunTests() => _folder.Store.SaveAsync(_folder.Spec).GetAwaiter().GetResult();

    public void Dispose() => _folder.Dispose();

    private static JsonObject NewFact(string quote = "if (count > Max)", int line = 7, string subject = "Program.Load", string file = ProgramCopy, string id = "new:limit") =>
        new() { ["id"] = id, ["subject"] = subject, ["value"] = "At most 100 orders.", ["quote"] = quote, ["file"] = file, ["line"] = line };

    private async Task<DraftResult> ApplyAsync(IEnumerable<SpecEntry> entries, params JsonObject[] facts)
    {
        var draft = new JsonObject { ["facts"] = new JsonArray([.. facts]), ["entries"] = JsonSerializer.SerializeToNode(entries, NativeBinaryAnalyzer.JsonOptions) };
        await File.WriteAllTextAsync(DraftPath, draft.ToJsonString());
        return await RunAsync();
    }

    private Task<DraftResult> RunAsync() => DraftRun.ApplyAsync(_folder.Project, DraftPath, _redactor, TimeSpan.Zero);

    private async Task AssertRefusedAsync(string problem, params JsonObject[] facts)
    {
        var before = await File.ReadAllBytesAsync(SpecPath);
        (await ApplyAsync(Valid.Entries, facts)).Problems.Should().ContainSingle().Which.Should().Match(problem);
        (await File.ReadAllBytesAsync(SpecPath)).Should().Equal(before);
    }

    [Fact]
    public async Task A_draft_is_stored_and_passes_the_check()
    {
        var result = await ApplyAsync([.. Valid.Entries, Entry("new:r", EntryKind.Requirement, Certainty.FromCode, "new:limit") with { Feature = "FEA-1", NoTestReason = "It is too slow." }], NewFact(line: 3));

        result.Problems.Should().BeEmpty();
        result.NewIds.Should().Equal(("new:limit", "F-4"), ("new:r", "REQ-4"));
        result.CorrectedLines.Should().Equal(("F-4", 3, 7));
        var spec = (await _folder.Store.LoadAsync())!;
        spec.Should().BeEquivalentTo(result.Spec);
        spec.EvidenceSha256.Should().Be(_folder.Spec.EvidenceSha256);
        spec.Facts.Single(f => f.Id == "F-4").Should().Match<SpecFact>(f => f.Line == 7 && f.Sha256 == SourceSamples.Sha && f.ByAgent);
        (await SpecCheck.RunAsync(spec, new OwnerAnswers(), _folder.Folder)).Should().ContainSingle().Which.Should().Match<CheckProblem>(p => !p.IsError && p.Message.StartsWith("F-2, F-4 rest on one quote", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_draft_with_a_problem_changes_nothing()
    {
        var before = await File.ReadAllBytesAsync(SpecPath);

        // One of each step: the form, the quote, the references and the texts.
        var result = await ApplyAsync(
        [
            .. Valid.Entries, Entry("", EntryKind.Feature, Certainty.Unknown), Entry("new:a", EntryKind.Feature, Certainty.Inferred, "F-99"),
            Entry("new:b", EntryKind.Feature, Certainty.Inferred, "F-1") with { Text = "It signs in with Password=hunter2-Correct" },
        ], NewFact("if (count > 5)"));

        result.Spec.Should().BeNull();
        result.Problems.Should().SatisfyRespectively(
            p => p.Should().StartWith("entries[6].id: it is empty"), p => p.Should().StartWith("facts[0].quote (new:limit): this is not in"),
            p => p.Should().StartWith("entries[7].basedOn (new:a): F-99"), p => p.Should().Be("entries[8].text: this looks like it holds a credential. Write it without the value."));
        (await File.ReadAllBytesAsync(SpecPath)).Should().Equal(before);
    }

    [Fact]
    public async Task A_reference_to_an_item_that_could_not_be_read_is_not_a_second_problem() =>
        (await ApplyAsync([.. Valid.Entries, Entry("new:f", EntryKind.Feature, Certainty.Inferred, "F-1") with { Title = "" }, Entry("new:r", EntryKind.Requirement, Certainty.FromCode, "F-1") with { Feature = "new:f" }]))
            .Problems.Should().ContainSingle().Which.Should().StartWith("entries[6].title (new:f): it is empty");

    [Fact]
    public async Task An_item_with_a_superfluous_property_is_judged_all_the_same()
    {
        var fact = NewFact("}", 9);
        fact["kind"] = "code";

        (await ApplyAsync(Valid.Entries, fact)).Problems.Should().SatisfyRespectively(p => p.Should().StartWith("facts[0].kind (new:limit): Prybar sets this itself"), p => p.Should().StartWith("facts[0].quote (new:limit): this proves nothing"));
    }

    [Theory]
    [InlineData("}", 9)]
    [InlineData("Max", 7)]
    [InlineData("count", 7)]
    [InlineData("// At most 5 orders are filled.", 18)]
    [InlineData("At most 5 orders are filled.", 18)]
    [InlineData("//IL_0001: Unknown result type (might be due to invalid IL)", 19)]
    [InlineData("/*Error: could not decompile Region North*/", 20)]
    [InlineData("Region North", 20)]
    [InlineData("disposing)", 24)]
    [InlineData("(disposing", 24)]
    [InlineData("item in items)", 25)]
    [InlineData("\"Limits\"", 26)]
    [InlineData("return text", 27)]
    [InlineData("return", 27)]
    [InlineData("Order.Limits", 26)]
    [InlineData("foreach", 25)]
    [InlineData("int num", 21)]
    [InlineData("num = 0", 21)]
    public Task A_quote_that_proves_nothing_is_refused(string quote, int line) => AssertRefusedAsync("facts[0].quote (new:limit): this proves nothing*add the condition or line before it*", NewFact(quote, line, subject: line > 16 ? "Other.Run" : "Program.Load"));

    [Theory]
    [InlineData("if (count > Max) return;", 7, "Program.Load", "*quote (new:limit): this is not in source/ShopFill/Program.cs*")]
    [InlineData("if (count > Ma", 7, "Program.Load", "*quote (new:limit): this is not in*")]
    [InlineData("Report(\"Orders filled.\");", 8, "Program.Load", "*line (new:limit): the quote is not at line 8*but at lines 9, 13*")]
    [InlineData("var key = Read(\"[REDACTED]\");", 14, "Program.Close", "*quote (new:limit): a value in it is hidden*")]
    [InlineData("var key", 14, "Program.Close", "*quote (new:limit): a value in line 14*is hidden*")]
    [InlineData("if (count > Max)", 7, "the limit", "*subject (new:limit): *type and member*Here that is Program.Load.")]
    [InlineData("if (count > Max)", 7, "Program", "*subject (new:limit): *Here that is Program.Load.")]
    [InlineData("if (count > Max)", 7, "ShopFill.Program", "*subject (new:limit): *Here that is Program.Load.")]
    [InlineData("if (count > Max)", 7, "Program.Close", "*subject (new:limit): *Here that is Program.Load.")]
    [InlineData("class Program\n{\nconst int Max = 100;", 2, "Program.Load", "*subject (new:limit): *Here that is Program.")]
    public Task A_fact_names_a_quote_and_the_member_that_holds_it(string quote, int line, string subject, string problem) => AssertRefusedAsync(problem, NewFact(quote, line, subject));

    private const string Declarations = """
        [assembly: System.Reflection.AssemblyTitle("Shop")]
        [assembly: CLSCompliant]
        namespace ShopFill;
        enum Region
        {
            North,
            South,
            East = 4
        }
        class Store : IStore
        {
            const string Mode = "";
            int max;
            [Obsolete]
            void Close() { }
            enum State
            {
                Open,
                Closed
            }
            int Rows { get; set; } = 0;
            string Name(Region region) => region switch
            {
                Region.North => "N",
                _ => null
            };
            Store() : base(max) { }
            int this[int at] => at;
            public static Store operator +(Store a, Store b) => a;
            void IStore.Save() { Close(); }
            delegate void Changed();
            event Changed Moved;
        }
        [Serializable]
        class Small
        {
            int a;
            int b;
        }
        record Line(int Id,
            string Text);
        record struct Key(int Id);
        interface IStore { }
        class Late : Exception { }
        """;

    /// <summary>Whatever the draft says first, the message names a subject with which the same quote is taken.</summary>
    [Theory]
    [InlineData("North,", 6, "Region.North", "Region")]
    [InlineData("North", 6, "Region.North", "ShopFill.Region")]
    [InlineData("East = 4", 8, "Region.East", "Region")]
    [InlineData("North,\nSouth,\nEast = 4", 6, "Region", "ShopFill.Region")]
    [InlineData("enum Region\n{\nNorth,\nSouth,\nEast = 4\n}", 4, "Region", null)]
    [InlineData("enum Region", 4, "Region", null)]
    [InlineData("Open,", 18, "Store.State.Open", "Store.State")]
    [InlineData("Open,\nClosed", 18, "Store.State", "Store+State")]
    [InlineData("enum State\n{\nOpen,\nClosed\n}", 16, "Store.State", "ShopFill.Store.State")]
    [InlineData("class Store : IStore", 10, "Store", "Store.Store")]
    [InlineData(": IStore", 10, "Store", null)]
    [InlineData("const string Mode = \"\";", 12, "Store.Mode", null)]
    [InlineData("const string Mode = \"\";\nint max;", 12, "Store", null)]
    [InlineData("int max;", 13, "Store.max", null)]
    [InlineData("[Obsolete]", 14, "Store.Close", null)]
    [InlineData("[Obsolete]\nvoid Close() { }", 14, "Store.Close", null)]
    [InlineData("int Rows { get; set; } = 0;", 21, "Store.Rows", "Store.get_Rows")]
    [InlineData("Region.North => \"N\",", 24, "Store.Name", "Store.Name(Region)")]
    [InlineData("_ => null", 25, "Store.Name", null)]
    [InlineData("Store() : base(max) { }", 27, "Store.Store", "Store..ctor")]
    [InlineData(": base(max)", 27, "Store.Store", null)]
    [InlineData("int this[int at] => at;", 28, "Store.this[]", null)]
    [InlineData("public static Store operator +(Store a, Store b) => a;", 29, null, null)]
    [InlineData("void IStore.Save() { Close(); }", 30, null, null)]
    [InlineData("delegate void Changed();", 31, "Store.Changed", null)]
    [InlineData("event Changed Moved;", 32, "Store.Moved", null)]
    [InlineData("[Serializable]", 34, "Small", null)]
    [InlineData("[Serializable]\nclass Small\n{\nint a;\nint b;\n}", 34, "Small", null)]
    [InlineData("int a;\nint b;", 37, "Small", null)]
    [InlineData("record Line(int Id,\nstring Text);", 40, "Line", null)]
    [InlineData("int Id,", 40, "Line", null)]
    [InlineData("record struct Key(int Id);", 42, "Key", null)]
    [InlineData("interface IStore { }", 43, "IStore", null)]
    [InlineData("class Late : Exception { }", 44, "Late", null)]
    [InlineData("[assembly: System.Reflection.AssemblyTitle(\"Shop\")]", 1, "Declarations", null)]
    [InlineData("[assembly: CLSCompliant]", 2, "Declarations", null)]
    [InlineData("record struct Key(int Id);\ninterface IStore { }", 42, "Declarations", null)]
    public async Task A_declaration_can_be_quoted_with_the_subject_that_the_message_names(string quote, int line, string? named, string? other)
    {
        const string Copy = "source/ShopFill/Declarations.cs";
        await _folder.Store.SaveAsync(_folder.Replace(Copy, Declarations));

        var problem = (await ApplyAsync(Valid.Entries, NewFact(quote, line, "Wrong.Name", Copy))).Problems.Should().ContainSingle().Which;
        problem.Should().StartWith("facts[0].subject (new:limit): ").And.Contain("Here that is ");
        var subject = problem[(problem.LastIndexOf("Here that is ", StringComparison.Ordinal) + 13)..^1];
        if (named is not null)
            subject.Should().Be(named);
        (await ApplyAsync(Valid.Entries, NewFact(quote, line, subject, Copy))).Problems.Should().BeEmpty();
        if (other is not null)
            (await ApplyAsync(Valid.Entries, NewFact(quote, line, other, Copy))).Problems.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Open,", 18, "Region")]
    [InlineData("Open,", 18, "Store")]
    [InlineData("Open,\nClosed", 18, "Store")]
    [InlineData("North,", 6, "Region.South")]
    [InlineData("int max;", 13, "Store")]
    [InlineData("int max;", 13, "Declarations")]
    public async Task A_subject_that_is_too_wide_or_another_one_is_refused(string quote, int line, string subject)
    {
        await _folder.Store.SaveAsync(_folder.Replace("source/ShopFill/Declarations.cs", Declarations));

        await AssertRefusedAsync("facts[0].subject (new:limit): *Here that is*", NewFact(quote, line, subject, "source/ShopFill/Declarations.cs"));
    }

    [Fact]
    public async Task A_file_without_types_has_its_name_as_subject()
    {
        await _folder.Store.SaveAsync(_folder.Replace("source/ShopFill/AssemblyInfo.cs", "[assembly: AssemblyVersion(\"1.2.0.0\")]"));
        const string Quote = "[assembly: AssemblyVersion(\"1.2.0.0\")]";

        await AssertRefusedAsync("facts[0].subject (new:limit): *Here that is AssemblyInfo.", NewFact(Quote, 1, "version", "source/ShopFill/AssemblyInfo.cs"));
        (await ApplyAsync(Valid.Entries, NewFact(Quote, 1, "AssemblyInfo", "source/ShopFill/AssemblyInfo.cs"))).Problems.Should().BeEmpty();
    }

    [Fact]
    public async Task Quotes_can_have_several_lines_or_come_from_the_settings()
    {
        (await ApplyAsync(Valid.Entries, NewFact("if (count > Max)\r\n   throw new System.ArgumentException(\"Too many orders.\");", subject: "ShopFill.Program.Load(int)"),
            NewFact("<add key=\"MaxRows\" value=\"500\" />", 2, "MaxRows", SettingsCopy, "new:rows"))).Problems.Should().BeEmpty();
        (await AssertStored("F-4")).Quote.Should().Be("if (count > Max)\nthrow new System.ArgumentException(\"Too many orders.\");");
        await AssertRefusedAsync("*this proves nothing*", NewFact("</configuration>", 3, "MaxRows", SettingsCopy));

        async Task<SpecFact> AssertStored(string id) => (await _folder.Store.LoadAsync())!.Facts.Single(f => f.Id == id);
    }

    [Theory]
    [InlineData("catch", 5, false)]
    [InlineData("catch { }", 5, true)]
    [InlineData("catch { return false; }", 6, true)]
    [InlineData("{ }", 5, false)]
    [InlineData("Load(", 5, false)]
    public async Task A_whole_catch_block_can_be_quoted(string quote, int line, bool isTaken)
    {
        await _folder.Store.SaveAsync(_folder.Replace("source/ShopFill/Short.cs", "class Short\n{\nbool Run()\n{\ntry { Load(); } catch { }\ntry { } catch { return false; }\n}\n}"));

        (await ApplyAsync(Valid.Entries, NewFact(quote, line, "Short.Run", "source/ShopFill/Short.cs"))).Problems.Should().HaveCount(isTaken ? 0 : 1);
    }

    [Fact]
    public async Task A_using_proves_nothing()
    {
        await _folder.Store.SaveAsync(_folder.Replace("source/ShopFill/Short.cs", "using System.Collections.Generic;\nclass Short { }"));

        await AssertRefusedAsync("facts[0].quote (new:limit): this proves nothing*", NewFact("using System.Collections.Generic;", 1, "Short.Run", "source/ShopFill/Short.cs"));
    }

    [Theory]
    [InlineData("return 5;")]
    [InlineData("return 0;")]
    [InlineData("return text;")]
    [InlineData("return Region.North;")]
    [InlineData("return Settings.Region;")]
    [InlineData("SaveOrders();")]
    [InlineData("await SaveAsync();")]
    [InlineData("retries = 0;")]
    [InlineData("connection = null;")]
    [InlineData("num++;")]
    [InlineData("int num = 0;")]
    [InlineData("break;")]
    [InlineData("try { Load(); } catch { return false; }")]
    [InlineData("var o = new Order { Count = 0 };")]
    [InlineData("if (count > 5)")]
    [InlineData("n > 5")]
    [InlineData("if (isClosed)")]
    [InlineData("throw new Late();")]
    [InlineData("Close(order);")]
    [InlineData("items.Clear();")]
    [InlineData("int Max = 100;")]
    [InlineData("public string Name { get; set; }")]
    [InlineData("return \"x\"; // the default")]
    [InlineData("Too many orders.")]
    [InlineData("SELECT Id FROM dbo.shop_Orders")]
    [InlineData("total += count;")]
    [InlineData("case 7:")]
    [InlineData("int num = 0;\nitems.Clear();")]
    [InlineData("return text ?? other;")]
    public async Task A_short_quote_that_says_something_is_taken(string quote)
    {
        var line = quote is "Too many orders." or "SELECT Id FROM dbo.shop_Orders" ? $"Run(@\"{quote}\");" : quote == "n > 5" ? "var b = n > 5;" : quote;
        await _folder.Store.SaveAsync(_folder.Replace("source/ShopFill/Short.cs", $"class Short\n{{\nvoid Run()\n{{\n{line}\n}}\n}}") with { Facts = _folder.Spec.Facts });

        (await ApplyAsync(Valid.Entries, NewFact(quote, 5, "Short.Run", "source/ShopFill/Short.cs"))).Problems.Should().BeEmpty();
    }

    [Theory]
    [InlineData("settings/a.json", "\"Limits\": {", 2, false)]
    [InlineData("settings/a.json", "\"Limits\"", 2, false)]
    [InlineData("settings/a.json", "\"MaxRows\":", 3, false)]
    [InlineData("settings/a.json", "// \"MaxRows\": 7", 4, false)]
    [InlineData("settings/a.json", "\"MaxRows\": 500", 3, true)]
    [InlineData("settings/a.json", "\"Limits\": {\n\"MaxRows\": 500", 2, true)]
    [InlineData("settings/a.json", "\"Url\": \"http://shop.test\"", 5, true)]
    [InlineData("settings/a.json", "\"Names\": [ \"a\" ]", 6, true)]
    [InlineData("settings/a.json", "\"Names\": [", 6, false)]
    [InlineData("settings/a.json", "\"Plugins\": []", 7, true)]
    [InlineData("settings/a.json", "\"Paths\": { }", 8, true)]
    [InlineData("settings/a.config", "<value></value>", 5, true)]
    [InlineData("settings/a.config", "<clear />", 6, true)]
    [InlineData("settings/a.config", "<add key=\"Bare\" />", 7, false)]
    [InlineData("settings/a.config", "<add key=\"MaxRows\"", 2, false)]
    [InlineData("settings/a.config", "<appSettings>", 1, false)]
    [InlineData("settings/a.config", "<add key=\"Old\" value=\"1\" />", 3, false)] // In a comment.
    [InlineData("settings/a.config", "<add key=\"MaxRows\" value=\"500\" />", 2, true)]
    [InlineData("settings/a.config", "<value>True</value>", 4, true)]
    [InlineData("libraries/a.txt", "target framework:", 1, false)]
    [InlineData("libraries/a.txt", "reference: Shop.Core", 2, false)]
    [InlineData("libraries/a.txt", "reference: Shop.Core 1.0.0.0", 2, true)]
    public async Task A_quote_of_a_setting_has_its_value(string file, string quote, int line, bool isTaken)
    {
        var text = file switch
        {
            "settings/a.json" => "{\n\"Limits\": {\n\"MaxRows\": 500,\n// \"MaxRows\": 7\n\"Url\": \"http://shop.test\",\n\"Names\": [ \"a\" ],\n\"Plugins\": [],\n\"Paths\": { } } }",
            "settings/a.config" => "<appSettings>\n<add key=\"MaxRows\" value=\"500\" />\n<!-- <add key=\"Old\" value=\"1\" /> -->\n<value>True</value>\n<value></value>\n<clear />\n<add key=\"Bare\" />\n</appSettings>",
            _ => "target framework: .NETCoreApp,Version=v10.0\nreference: Shop.Core 1.0.0.0\n",
        };
        await _folder.Store.SaveAsync(_folder.Replace(file, text));

        var problems = (await ApplyAsync(Valid.Entries, NewFact(quote, line, "MaxRows", file))).Problems;

        if (isTaken)
            problems.Should().BeEmpty();
        else
            problems.Should().ContainSingle().Which.Should().StartWith("facts[0].quote (new:limit): this proves nothing");
    }

    [Theory]
    [InlineData("The user is asked for \"Password:\" and then for \"Again:\".", false)]
    [InlineData("It shows \"Password: \" and waits.", false)]
    [InlineData("The prompts are \"User:\", \"Password:\" and \"Again:\".", false)]
    [InlineData("It asks for \"Password:\" hunter2-Correct", true)]
    [InlineData("It asks for \"Password:\" and hunter2-Correct is right", true)]
    [InlineData("It asks for \"Password:\" and sends Password=hunter2-Correct", true)]
    [InlineData("It uses Password: \"hunter2-Correct\"", true)]
    public async Task The_label_of_a_password_is_no_credential(string text, bool isRefused) =>
        (await ApplyAsync(SpecFolder.With(Valid, "FEA-1", e => e with { Text = text }).Entries)).Problems.Should().HaveCount(isRefused ? 1 : 0);

    [Fact]
    public async Task A_value_or_subject_of_a_fact_needs_words()
    {
        var fact = NewFact();
        fact["value"] = ".";
        await AssertRefusedAsync("facts[0].value (new:limit): *words*", fact);
        await AssertRefusedAsync("facts[0].subject (new:limit): *", NewFact("<add key=\"MaxRows\" value=\"500\" />", 2, ".", SettingsCopy));
    }

    [Fact]
    public async Task No_file_outside_the_evidence_is_opened()
    {
        await File.WriteAllTextAsync(Path.Combine(_folder.Project, "secret.cs"), Source);
        await using var open = new FileStream(Path.Combine(_folder.Project, "secret.cs"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        await AssertRefusedAsync("facts[0].file (new:limit): this is not a file of spec/evidence*", NewFact(file: "../../secret.cs"));
    }

    [Fact]
    public async Task A_quote_is_not_looked_for_in_a_copy_that_was_changed()
    {
        await File.AppendAllTextAsync(_folder.PathOf(ProgramCopy), "\n// At most 5 orders are filled.");

        await AssertRefusedAsync("facts[0].file (new:limit): the copy was changed after it was made*", NewFact("At most 5 orders are filled.", 17));

        await File.AppendAllTextAsync(_folder.PathOf("index.json"), "\n");
        (await FluentActions.Awaiting(RunAsync).Should().ThrowAsync<InvalidDataException>()).WithMessage("spec/evidence/index.json*not those from which*Nothing was changed.");
    }

    [Fact]
    public async Task The_words_of_the_owner_are_kept()
    {
        await _folder.Store.SaveAnswersAsync(Answered("QUE-1"));
        var answers = await File.ReadAllBytesAsync(Path.Combine(_folder.Folder, "answers.json"));

        var result = await ApplyAsync(Valid.Entries.Where(e => e.Id != "QUE-1"));

        result.KeptForOwner.Should().Equal("QUE-1");
        (await _folder.Store.LoadAsync())!.Entries.Should().Contain(e => e.Id == "QUE-1");
        (await File.ReadAllBytesAsync(Path.Combine(_folder.Folder, "answers.json"))).Should().Equal(answers);
    }

    [Fact]
    public async Task What_cannot_be_applied_is_reported_and_changes_nothing()
    {
        async Task FailsAsync<T>(string message) where T : Exception => (await FluentActions.Awaiting(RunAsync).Should().ThrowAsync<T>()).WithMessage(message);

        await FailsAsync<InvalidDataException>("The draft *draft.json does not exist. Nothing was changed.");
        await FluentActions.Awaiting(() => DraftRun.ApplyAsync(_folder.Project, "", _redactor, TimeSpan.Zero)).Should().ThrowAsync<InvalidDataException>().WithMessage("*--file*Nothing was changed.");
        // Not also that the list of entries is empty.
        await File.WriteAllTextAsync(DraftPath, """{ "facts": [], "entries": [,] }""");
        (await RunAsync()).Problems.Should().ContainSingle().Which.Should().Contain("this is not JSON");
        await File.WriteAllTextAsync(DraftPath, """{ "facts": [], "entries": [7] }""");
        (await RunAsync()).Problems.Should().ContainSingle().Which.Should().StartWith("entries[0]: this has to be an object");
        await File.WriteAllBytesAsync(DraftPath, new byte[DraftFile.MaxBytes + 1]);
        await FailsAsync<InvalidDataException>("*is larger than 5 MB*Nothing was changed.");
        await File.WriteAllTextAsync(DraftPath, """{ "facts": [], "entries": [] }""");
        using (await _folder.Store.LockAsync(TimeSpan.Zero))
            await FailsAsync<IOException>("*another run of prybar*");
        await File.WriteAllTextAsync(SpecPath, "{ broken");
        await FailsAsync<InvalidDataException>("*spec.json*");
        Directory.Delete(_folder.Folder, recursive: true);
        await FailsAsync<InvalidDataException>("There is no specification yet. Run `prybar spec facts` first.*");
        Directory.Exists(_folder.Folder).Should().BeFalse();
    }

    [Fact]
    public async Task An_update_is_stored_and_a_refused_one_changes_nothing()
    {
        async Task<DraftResult> UpdateAsync(string json)
        {
            await File.WriteAllTextAsync(DraftPath, json);
            return await DraftRun.ApplyAsync(_folder.Project, DraftPath, _redactor, TimeSpan.Zero, isUpdate: true);
        }

        (await UpdateAsync("""{ "remove": ["DES-1"] }""")).Problems.Should().BeEmpty();
        var spec = (await _folder.Store.LoadAsync())!;
        spec.Entries.Should().BeEquivalentTo(Valid.Entries.Where(e => e.Id != "DES-1"));
        spec.Retired.Should().Contain("DES-1");

        var before = await File.ReadAllBytesAsync(SpecPath);
        (await UpdateAsync("""{ "remove": ["Password=hunter2-Correct"] }""")).Problems.Should().Contain("remove[0]: this looks like it holds a credential. Write it without the value.");
        (await File.ReadAllBytesAsync(SpecPath)).Should().Equal(before);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Everything_that_a_draft_changes_is_told(bool isUpdate)
    {
        await _folder.Store.SaveAsync(SpecFolder.With(SpecFolder.With(_folder.Spec, "REQ-1", e => e with { LooksLikeDefect = true, Reason = "It is so." }), "QUE-1", e => e with { Topic = QuestionTopic.Users })
            with { Facts = [.. _folder.Spec.Facts.Select(f => f.Id == "F-2" ? f with { Limitations = ["Only when it is called."] } : f)] });
        string Entries(params string[] changed) => string.Join(",\n", isUpdate ? changed : [.. changed, .. Valid.Entries.Where(e => e.Id is not ("REQ-1" or "QUE-1" or "DES-1")).Select(e => JsonSerializer.Serialize(e, NativeBinaryAnalyzer.JsonOptions))]);
        await File.WriteAllTextAsync(DraftPath, $$"""
            { "facts": [{ "id": "new:same", "subject": "Program.Load", "value": "value of F-2", "quote": "if (count > Max)\n throw new System.ArgumentException(\"Too many orders.\");", "file": "source/ShopFill/Program.cs", "line": 7 }],
              "entries": [{{Entries(
                """{ "id": "REQ-1", "kind": "requirement", "title": "Title of REQ-1", "text": "Another text of REQ-1", "certainty": "fromCode", "basedOn": ["F-1"], "feature": "FEA-1" }""",
                """{ "id": "QUE-1", "kind": "question", "title": "Title of QUE-1", "text": "Text of QUE-1", "certainty": "unknown", "basedOn": ["new:same"], "proposedAnswer": null, "importance": 2 }""",
                """{ "id": "DES-1", "kind": "design", "title": "Title of DES-1", "text": "Text of DES-1", "certainty": "observed", "basedOn": ["F-3"], "design": "runtime" }""")}}] }
            """);

        var result = await DraftRun.ApplyAsync(_folder.Project, DraftPath, _redactor, TimeSpan.Zero, isUpdate);

        result.Problems.Should().BeEmpty();
        result.Changed.Select(c => c.Id).Should().BeEquivalentTo("F-2", "REQ-1", "QUE-1", "DES-1");
        IReadOnlyList<ChangedProperty> Of(string id) => result.Changed.Single(c => c.Id == id).Properties;
        Of("F-2").Should().BeEquivalentTo(new ChangedProperty[] { new("quote", "if (count > Max)", "if (count > Max)\nthrow new System.ArgumentException(\"Too many orders.\");", false), new("limitations", "Only when it is called.", null, true) });
        Of("REQ-1").Should().BeEquivalentTo(new ChangedProperty[]
        {
            new("text", "Text of REQ-1", "Another text of REQ-1", false), new("looksLikeDefect", "true", "false", true), new("basedOn", "F-1, F-2", "F-1", false), new("reason", "It is so.", null, true),
        });
        Of("QUE-1").Should().BeEquivalentTo(new ChangedProperty[]
        {
            new("whyItMatters", "It decides the order.", null, true), new("proposedAnswer", "Yes", null, true), new("basedOn", null, "F-2", false), new("affects", "REQ-2", null, true), new("importance", "1", "2", false), new("topic", "users", null, true),
        });
        Of("DES-1").Should().Equal(new ChangedProperty("design", "configuration", "runtime", false));
        (await DraftRun.ApplyAsync(_folder.Project, DraftPath, _redactor, TimeSpan.Zero, isUpdate)).Changed.Should().BeEmpty("the second time, nothing changes");
    }

    [Fact]
    public async Task Another_order_is_told_when_nothing_else_changed()
    {
        var other = Valid.Entries.Reverse().ToList();

        (await ApplyAsync(Valid.Entries)).IsOnlyReordered.Should().BeFalse("nothing changed");
        (await ApplyAsync(other)).IsOnlyReordered.Should().BeTrue();
        (await ApplyAsync(other)).IsOnlyReordered.Should().BeFalse("it is the stored order now");
        (await ApplyAsync(Valid.Entries, NewFact())).Should().Match<DraftResult>(r => r.Problems.Count == 0 && !r.IsOnlyReordered, "a fact is new");
        (await ApplyAsync(other.Select(e => e.Id == "QUE-1" ? e with { Importance = 3 } : e))).IsOnlyReordered.Should().BeFalse("a value changed too");
        (await ApplyAsync([Entry("new:f", EntryKind.Feature, Certainty.Inferred, "F-1") with { Reason = "It is so." }, .. other])).Should().Match<DraftResult>(r => r.Problems.Count == 0 && !r.IsOnlyReordered);
    }

    [Fact]
    public async Task A_value_that_is_written_is_not_dropped()
    {
        await _folder.Store.SaveAsync(SpecFolder.With(_folder.Spec, "REQ-1", e => e with { LooksLikeDefect = true }));

        var result = await ApplyAsync(Valid.Entries.Select(e => e.Id == "QUE-1" ? e with { Importance = 3 } : e));

        result.Changed.Select(c => (c.Id, c.Properties.Single())).Should().Equal(("REQ-1", new ChangedProperty("looksLikeDefect", "true", "false", false)), ("QUE-1", new ChangedProperty("importance", "1", "3", false)));
    }

}
