using System.Globalization;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Specification.Facts;

namespace Prybar.Specification.Tests;

public sealed class FactMergerTests
{
    private const string Program = "ShopFill.exe";

    private static SpecFact Fact(string value, int line = 5, FactKind kind = FactKind.Message, string subject = "Program.Main", string file = "source/ShopFill/Program.cs", string id = "") => new()
    {
        Id = id, Kind = kind, Subject = subject, Value = value, Quote = $"Console.WriteLine(\"{value}\");", File = file, Line = line, Sha256 = SourceSamples.Sha, Evidence = EvidenceKind.Derivation,
    };

    private static SpecFact AgentFact(string quote, int line = 5, string subject = "Program.Load", string file = "source/ShopFill/Program.cs") =>
        Fact("An order is filled once.", line, FactKind.Code, subject, file, "F-1") with { Quote = quote, ByAgent = true };

    private static FactChanges Merge(AppSpec? earlier, params IReadOnlyList<SpecFact> found) => Merge(earlier, new OwnerAnswers(), found);

    private static FactChanges Merge(AppSpec? earlier, OwnerAnswers answers, params IReadOnlyList<SpecFact> found) => FactMerger.Merge(earlier, Program, new FoundFacts(found, []), _ => null, answers);

    [Fact]
    public void The_same_finding_keeps_its_id_when_line_hash_and_file_change()
    {
        var first = Merge(null, Fact("a", 1), Fact("b", 2));
        var moved = Fact("a", 40, file: "source/ShopFill/Start.cs") with { Sha256 = new string('f', 64), Quote = "Console.Write(\"a\");", Limitations = ["x"] };

        var second = Merge(first.Spec, Fact("b", 2), moved);

        (first.Added.Count, first.Kept, first.Gone.Count).Should().Be((2, 0, 0));
        (second.Added.Count, second.Kept, second.Gone.Count).Should().Be((0, 2, 0));
        second.Spec.Facts.Should().BeEquivalentTo([Fact("b", 2, id: "F-2"), moved with { Id = "F-1" }], o => o.WithStrictOrdering());
        second.Spec.Retired.Should().BeEmpty();
    }

    [Fact]
    public void A_changed_value_is_a_new_fact_and_the_old_id_is_retired()
    {
        var first = Merge(null, Fact("Report → Close", kind: FactKind.Step), Fact("b", 9));

        var second = Merge(first.Spec, Fact("Close → Report", kind: FactKind.Step), Fact("b", 9));

        (second.Added.Count, second.Kept).Should().Be((1, 1));
        second.Gone.Should().ContainSingle().Which.Id.Should().Be("F-1");
        second.Spec.Facts.Select(f => f.Id).Should().Equal("F-3", "F-2");
        second.Spec.Retired.Should().Equal("F-1");
        second.Spec.LastIds["F"].Should().Be(3);
        // The old value again is not the old fact again.
        Merge(second.Spec, Fact("Report → Close", kind: FactKind.Step), Fact("b", 9)).Spec.Facts[0].Id.Should().Be("F-4");
    }

    [Fact]
    public void Entries_stay_and_ids_that_only_an_answer_names_are_not_used()
    {
        var entry = new SpecEntry { Id = "REQ-1", Kind = EntryKind.Requirement, Title = "t", Text = "t", Certainty = Certainty.FromCode, BasedOn = ["F-1"] };
        var earlier = Merge(null, Fact("a")).Spec with { Entries = [entry], Retired = ["REQ-9"], Notes = ["old"] };
        var answers = new OwnerAnswers { Answers = [new OwnerAnswer("QUE-3", "Yes", DateTimeOffset.UnixEpoch, ["F-7"])] };

        var changes = Merge(earlier, answers, Fact("b"));

        changes.Spec.Entries.Should().Equal(entry);
        changes.Spec.Facts.Should().ContainSingle().Which.Id.Should().Be("F-8");
        changes.Spec.Retired.Should().Equal("REQ-9", "F-1");
        changes.Spec.LastIds.Should().Contain("F", 8).And.Contain("QUE", 3).And.Contain("REQ", 9);
        changes.Spec.Notes.Should().BeEmpty();
    }

    [Fact]
    public void The_same_fact_at_several_places_is_one_that_says_how_many()
    {
        var changes = Merge(null, Fact("a", 30), Fact("a", 4), Fact("a", 4), Fact("a", 2, file: "source/ShopFill/Z.cs"), Fact("b", 5) with { Limitations = ["x"] }, Fact("b", 6));

        changes.Spec.Facts.Select(f => (f.Id, f.Value, f.Line)).Should().Equal(("F-1", "a", 4), ("F-2", "b", 5));
        changes.Spec.Facts[0].Limitations.Should().Equal("This is on 3 lines, and the first one is given.");
        changes.Spec.Facts[1].Limitations.Should().Equal("x", "This is on 2 lines, and the first one is given. " + FactMerger.OtherLimits);
        Merge(changes.Spec, Fact("a"), Fact("b")).Spec.Facts.Select(f => f.Id).Should().Equal("F-1", "F-2");
    }

    [Fact]
    public void Ids_do_not_depend_on_the_order_or_the_language()
    {
        SpecFact[] facts = [Fact("I", 2), Fact("i", 2), Fact("ı", 2), Fact("z", 1, file: "source/a/B.cs"), Fact("ä", 1, file: "source/a/a.cs"), Fact("z", 2, FactKind.Table)];
        var expected = Merge(null, facts).Spec.Facts;
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            Merge(null, [.. facts.Reverse()]).Spec.Facts.Should().BeEquivalentTo(expected, o => o.WithStrictOrdering());
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Theory]
    [InlineData("WriteLine;Write;WriteLine", "2 of the calls that write this text to the console end the line after it, and 1 does not.")]
    [InlineData("Write;WriteLineAsync;WriteAsync", "1 of the calls that write this text to the console ends the line after it, and 2 do not.")]
    [InlineData("Error.Write;WriteLine", "1 of the calls that write this text to the console ends the line after it, and 1 does not.")]
    [InlineData("WriteLine;WriteLine", null)]
    [InlineData("Write;Write", null)]
    [InlineData("Write", null)]
    public void Calls_with_the_same_text_say_how_many_end_the_line(string calls, string? limitation)
    {
        ArgumentNullException.ThrowIfNull(calls);
        foreach (var (between, count) in new[] { ("\n", calls.Split(';').Length), (" ", 1) })
        {
            var code = string.Join(between, calls.Split(';').Select(c => $"Console.{c}(\"Done\");"));
            var found = ProgramFacts.Extract([SourceSamples.Parse($"using System;\nclass Program\n{{\nstatic void Main()\n{{\n{code}\n}}\n}}")], "Program");

            var spec = Merge(null, found.Facts).Spec;

            var fact = spec.Facts.Single(f => f.Kind == FactKind.Message);
            fact.Limitations.Should().Equal([.. limitation is null ? [] : (string[])[limitation], .. count == 1 ? [] : (string[])[$"This is on {count} lines, and the first one is given."]]);
            Merge(spec, found.Facts).Spec.Facts.Should().BeEquivalentTo(spec.Facts);
        }
    }

    [Fact]
    public void An_earlier_message_keeps_its_id_when_the_line_ends_are_counted()
    {
        var earlier = Merge(null, Fact("a", 4), Fact("a", 5)).Spec;

        var changes = Merge(earlier, Fact("a", 4) with { EndsLine = true }, Fact("a", 5) with { EndsLine = false });

        (changes.Added.Count, changes.Kept, changes.Gone.Count).Should().Be((0, 1, 0));
        changes.Spec.Facts.Single().Should().Match<SpecFact>(f => f.Id == "F-1" && f.EndsLine == null && f.Limitations.Count == 2);
    }

    [Fact]
    public void A_fact_that_is_gone_from_the_same_file_is_marked()
    {
        var earlier = Merge(null, Fact("a", 4), Fact("b", 5)).Spec;

        var changes = FactMerger.Merge(earlier, "ShopFill.exe", new FoundFacts([], []), _ => null, new OwnerAnswers(), f => f.Value == "a");

        changes.Gone.Should().HaveCount(2);
        changes.Spec.GoneWithoutChange.Should().Equal(new Dictionary<string, GoneReason> { ["F-1"] = GoneReason.ReadDifferently });
    }

    // ── Facts of an agent ────────────────────────────────────────────────────

    private static readonly string Source = """
        namespace Shop.Orders;

        class Program
        {
            int max = 100;
            Program() { }
            void Load(int n)
            {
                if (n > max)
                    Stop();
            }
            void Other()
            {
                Stop();
            }
        }
        """.ReplaceLineEndings("\n");

    private static SpecFact? FindAgain(SpecFact fact, string text) => FindAgain(fact, text, Source);

    /// <param name="fact">The fact.</param>
    /// <param name="text">The new copy.</param>
    /// <param name="earlier">The copy that the fact was taken from; null when it is missing.</param>
    /// <param name="isSameProgram">Whether the fact comes from the same analyzed program file.</param>
    private static SpecFact? FindAgain(SpecFact fact, string text, string? earlier, bool isSameProgram = false)
    {
        fact = fact with { Sha256 = isSameProgram ? SourceSamples.Sha : "earlier" };
        var file = SourceSamples.Parse(text, "Program.cs");
        var before = new Dictionary<string, string>();
        if (earlier is not null)
            before[file.Evidence.File] = earlier.ReplaceLineEndings("\n");
        return new AgentQuotes([(file.Evidence, text.ReplaceLineEndings("\n"))], [file], before).FindAgain(fact);
    }

    [Fact]
    public void A_fact_of_an_agent_stays_while_its_quote_is_in_the_member()
    {
        var fact = AgentFact("Stop();", 10);
        var earlier = new AppSpec { Program = Program, Facts = [fact], LastIds = new Dictionary<string, int> { ["F"] = 1 } };
        FactChanges Run(string text) => FactMerger.Merge(earlier, Program, new FoundFacts([], []), f => FindAgain(f, text), new OwnerAnswers());

        var kept = Run("// new\n\n" + Source);
        kept.Spec.Facts.Should().ContainSingle().Which.Should().BeEquivalentTo(fact with { Line = 12 });
        (kept.Added.Count, kept.Kept).Should().Be((0, 1));

        // Other() still has the text.
        var gone = Run(Source.Replace("            Stop();\n    }\n    void Other", "            Go();\n    }\n    void Other", StringComparison.Ordinal));
        gone.Spec.Facts.Should().BeEmpty();
        gone.Spec.Retired.Should().Equal("F-1");
    }

    [Theory]
    [InlineData("Program.Load", "if (n > max)", 9)]
    [InlineData("Shop.Orders.Program.Load", "if (n > max)\n        Stop();", 9)]
    [InlineData("Program.Load(int)", "n > max", 9)]
    [InlineData("Program.max", "int max = 100;", 5)]
    [InlineData("Program", "Stop();", 10)]
    [InlineData("Program.Program", "Program() { }", 6)]
    [InlineData("Program.Program", "Stop();", null)]
    [InlineData("Program.Load", "Stop(); // twice", null)]
    [InlineData("Program.Load", "if (n > max)\nGo();", null)]
    [InlineData("Program.Load", " ", null)]
    [InlineData("Program.Gone", "Stop();", null)]
    public void The_member_can_be_named_in_several_ways(string subject, string quote, int? line)
    {
        var again = FindAgain(AgentFact(quote, 1, subject, "source/ShopFill/Old.cs"), Source);

        (again?.Line).Should().Be(line);
        if (line is not null)
            again!.File.Should().Be("source/ShopFill/Program.cs");
    }

    [Fact]
    public void A_file_that_did_not_change_keeps_its_facts_whatever_their_subject_is()
    {
        var fact = AgentFact("Stop();", 14, "how it ends");

        FindAgain(fact, Source).Should().Be(fact);
        FindAgain(fact, Source, "class Old { }").Should().BeNull();
        FindAgain(fact with { File = "source/Else/Program.cs", Subject = "Program.Load" }, Source).Should().BeNull("it is another assembly");
    }

    [Theory]
    [InlineData("if (n > max)", 3, 9)] // Once in the file, at another line.
    [InlineData("Stop();", 3, 3)] // Twice, and the subject names no member: spec check reports the line.
    [InlineData("Go();", 3, null)]
    public void A_wrong_line_in_a_file_that_did_not_change_is_corrected_when_the_quote_is_there_once(string quote, int line, int? expected) =>
        (FindAgain(AgentFact(quote, line, "how it ends"), Source)?.Line).Should().Be(expected);

    [Theory]
    [InlineData("Stop();", 14, 14)]
    [InlineData("if (n > max)", 3, 9)]
    [InlineData("Stop();", 3, null)]
    public void Without_the_earlier_copy_the_quote_decides_when_the_subject_names_no_member(string quote, int line, int? expected) =>
        (FindAgain(AgentFact(quote, line, "how it ends"), Source, null)?.Line).Should().Be(expected);

    [Theory]
    [InlineData("how it ends", "Stop();", 14, 14)]
    [InlineData("how it ends", "Stop();", 3, 3)] // Twice: as in a file that did not change.
    [InlineData("how it ends", "if (n > max)", 3, 9)]
    [InlineData("Program.Other", "Stop();", 3, 14)]
    [InlineData("Program.Other", "if (n > max)", 9, 9)] // The subject is wrong, but that is not new.
    [InlineData("how it ends", "Go();", 3, null)]
    public void Without_the_earlier_copy_a_fact_of_the_same_program_file_stays(string subject, string quote, int line, int? expected) =>
        (FindAgain(AgentFact(quote, line, subject), Source, null, isSameProgram: true)?.Line).Should().Be(expected);

    [Fact]
    public void A_fact_of_the_same_program_file_stays_when_only_its_copy_is_made_in_another_way() =>
        FindAgain(AgentFact("if (n > max)", 9, "the limit"), "// from another version of the decompiler\n" + Source, Source, isSameProgram: true)!.Line.Should().Be(10);

    [Theory]
    [InlineData("how it ends", "Stop();", 14, 15)] // Twice in the file, and the subject names no member.
    [InlineData("how it ends", "Stop();", 9, 11)]
    [InlineData("Program.Other", "if (n > max)", 9, 10)] // Not in the member of the subject.
    [InlineData("Program.Other", "Stop();", 14, 15)]
    [InlineData("Program.Load", "Go();", 10, null)]
    public void A_fact_of_the_same_program_file_moves_to_the_nearest_place_of_its_quote(string subject, string quote, int line, int? expected) =>
        (FindAgain(AgentFact(quote, line, subject), "// from another version of the decompiler\n" + Source, Source, isSameProgram: true)?.Line).Should().Be(expected);

    [Theory]
    [InlineData("int max = 100", "int max = 1000;", false)]
    [InlineData("int max = 100", "int max = 100;", true)]
    [InlineData("max = 100;", "int climax = 100;", false)]
    [InlineData("max = 1", "double max = 1.5;", false)]
    [InlineData("max >", "bool b = max >= 1;", false)]
    [InlineData("max >", "bool b = max > 1;", true)]
    [InlineData("Orders filled", "string s = \"All Orders filled now\";", true)]
    [InlineData("Orders fill", "string s = \"All Orders filled now\";", false)]
    [InlineData("at most 100", "int a; // at most 1000", false)]
    [InlineData("at most 100", "int a; // at most 100.", true)]
    [InlineData("at most 1", "int a; // at most 1.5", false)]
    public void A_quote_is_whole_words(string quote, string line, bool isFound)
    {
        var again = FindAgain(AgentFact(quote, 1, "P"), $"class P\n{{\n    {line}\n}}", "class Old { }");

        (again?.Line).Should().Be(isFound ? 3 : null);
    }

    private static readonly string Members = """
        namespace Shop;
        delegate int Rate(int n);
        class P
        {
            delegate void Done(string s);
            int Size
            {
                get { return A(); }
            }
            int this[int i]
            {
                get { return B(); }
            }
            void G<T>(T item)
            {
                C();
            }
            void G(int item)
            {
                C();
            }
            void M()
            {
                D();
                void Local(ref int n)
                {
                    E();
                }
            }
            P(int a)
            {
                F();
            }
            P(string a)
            {
                F();
            }
        }
        """.ReplaceLineEndings("\n");

    [Theory]
    [InlineData("P.get_Size", "return A();", 8)]
    [InlineData("P.Size.get", "return A();", 8)]
    [InlineData("P.get_Item", "return B();", 12)]
    [InlineData("P.G<T>", "C();", 16)]
    [InlineData("Shop.P.G<T>(T item)", "C();", 16)]
    [InlineData("P.G`1", "C();", 16)]
    [InlineData("P.G(int)", "C();", 20)]
    [InlineData("P.G", "C();", null)] // Both have it.
    [InlineData("P.M.Local", "E();", 27)]
    [InlineData("P.Local(ref int count)", "E();", 27)]
    [InlineData("P.Done", "delegate void Done(string s);", 5)]
    [InlineData("Shop.Rate", "delegate int Rate(int n);", 2)]
    [InlineData("P..ctor(string)", "F();", 36)]
    [InlineData("P.P", "F();", null)]
    public void Members_of_all_kinds_are_found_again(string subject, string quote, int? line) =>
        (FindAgain(AgentFact(quote, 1, subject), Members, "class Old { }")?.Line).Should().Be(line);

    [Fact]
    public void Among_methods_with_one_name_the_same_one_counts()
    {
        var generic = AgentFact("C();", 16, "P.G");
        var other = AgentFact("C();", 20, "P.G");
        var moved = "// new\n" + Members;

        FindAgain(generic, moved, Members)!.Line.Should().Be(17);
        FindAgain(other, moved, Members)!.Line.Should().Be(21);
        // The other one still has the text, but it is not the member of the fact.
        FindAgain(other, moved.Replace("void G(int item)\n    {\n        C();", "void G(int item)\n    {\n        X();", StringComparison.Ordinal), Members).Should().BeNull();
        // With another parameter it cannot be told from the others.
        FindAgain(other, moved.Replace("G(int item)", "G(long item)", StringComparison.Ordinal), Members).Should().BeNull();
    }

    [Theory]
    [InlineData("F-1", "F-1", "id F-1 is used twice")]
    [InlineData("", "F-1", "has an empty id")]
    [InlineData("F-9", "F-1", "id F-9 is in use and also under \"retired\"")]
    [InlineData("REQ-1", "F-1", "id REQ-1 is used twice")]
    public void A_specification_with_damaged_ids_is_refused(string first, string second, string message)
    {
        var entry = new SpecEntry { Id = "REQ-1", Kind = EntryKind.Requirement, Title = "t", Text = "t", Certainty = Certainty.FromCode };
        var spec = new AppSpec { Program = Program, Facts = [Fact("a", id: first), Fact("b", id: second)], Entries = [entry], Retired = ["F-9"] };

        FluentActions.Invoking(() => Merge(spec, Fact("a"))).Should().Throw<InvalidDataException>().WithMessage($"*{message}*kept*");
    }

    [Theory]
    [InlineData("Region", "North,\nSouth", 7)]
    [InlineData("Region.South", "South", 8)]
    [InlineData("Region", "enum Region\n{", 5)]
    [InlineData("Program", "[assembly: Title(\"Shop\")]", 2)] // Outside of all types: the name of the file.
    [InlineData("Program", "class Late { }", null)] // Now twice.
    [InlineData("Region", "class Late { }", null)]
    public void A_fact_about_a_whole_type_or_file_is_found_in_a_new_build(string subject, string quote, int? line)
    {
        const string Earlier = "[assembly: Title(\"Shop\")]\nenum Region\n{\nNorth,\nSouth\n}\nclass Late { }";

        FindAgain(AgentFact(quote, 1, subject), "// new\n" + Earlier.Replace("enum", "// new\n\nenum", StringComparison.Ordinal) + "\nclass Late { }", Earlier).Should().Match<SpecFact?>(f => (f == null ? 0 : f.Line) == (line ?? 0));
    }

    private const string InNamespace = "namespace Shop\n{\nclass Program\n{\nvoid A()\n{\nGo();\n}\n}\nclass Late\n{\n}\n}";

    /// <summary>It is outside of all types, so its subject is the name of the file, which a type has too.</summary>
    [Theory]
    [InlineData("namespace Shop\n{\nclass Program", 3)]
    [InlineData("namespace Shop\n{\nclass Program\n{\nvoid A()", 3)]
    [InlineData("}\n}\nclass Late", 10)] // Two types.
    [InlineData("class Late\n{", null)] // In another type, which has a name of its own.
    [InlineData("namespace Other\n{", null)]
    public void A_quote_with_the_namespace_is_found_again_when_a_type_has_the_name_of_the_file(string quote, int? line)
    {
        foreach (var earlier in new[] { InNamespace, null })
            (FindAgain(AgentFact(quote, 1, "Program"), "// new\n\n" + InNamespace, earlier)?.Line).Should().Be(line);
    }

    [Fact]
    public void A_quote_with_the_namespace_that_is_there_twice_is_not_found_again() =>
        FindAgain(AgentFact("namespace Shop\n{", 1, "Program"), $"// new\n{InNamespace}\nnamespace Shop\n{{\nclass B {{ }}\n}}", InNamespace).Should().BeNull();

    [Fact]
    public void A_quote_from_the_settings_is_looked_for_in_that_file()
    {
        var file = new EvidenceFile("settings/a.config", "ShopFill", "o", "c", SourceSamples.Sha, []);
        var quotes = new AgentQuotes([(file, "<a>\n  <add key=\"Max\" />\n</a>")], [], new Dictionary<string, string>());

        quotes.FindAgain(AgentFact("<add key=\"Max\" />", 1, "Max", file.File))!.Line.Should().Be(2);
        quotes.FindAgain(AgentFact("<add key=\"Min\" />", 1, "Max", file.File)).Should().BeNull();
        quotes.FindAgain(AgentFact("<a>", 1, "Max", "settings/b.config")).Should().BeNull();
    }
}
