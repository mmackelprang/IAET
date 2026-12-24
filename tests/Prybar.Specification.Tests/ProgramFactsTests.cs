using FluentAssertions;
using Prybar.Specification.Facts;
using Prybar.Tests.Probes;

namespace Prybar.Specification.Tests;

public sealed class ProgramFactsTests
{
    private static FoundFacts Extract(params string[] sources) => ProgramFacts.Extract([.. sources.Select((s, i) => SourceSamples.Parse(s, $"{(char)('A' + i)}.cs"))], null);

    /// <summary>Statements in <c>Main</c> of a program with some methods.</summary>
    private static FoundFacts InMain(string body, string members = "") => Extract($$"""
        using System;
        using System.Collections.Generic;
        using System.Windows.Forms;

        class Program
        {
            static int Main(string[] args)
            {
        {{body}}
            }
            static void One() { }
            static int Two(int n) { return n; }
            static bool Three() { return true; }
            {{members}}
        }
        class Store { public Store Self; public void Open() { } public static Store Make() { return new Store(); } }
        """);

    private static string? Steps(string body, string members = "") => InMain(body, members).Of(FactKind.Step).Select(s => s.Value).SingleOrDefault();

    [Fact]
    public void The_program_facts_of_ShopFill_are_complete()
    {
        var found = ProgramFacts.Extract(SourceSamples.ShopFill(), null);

        found.Of(FactKind.Step).Should().Equal(("Program.Main",
            "ShowUsage (conditional) → CheckFile (conditional) → Load (repeated) → Report (conditional) → Cleanup (repeated) → Finish (conditional)"));
        found.Of(FactKind.Argument).Should().BeEquivalentTo([
            ("Program.Main", "argument 1"), ("Program.Main", "argument 2"), ("Program.Main", "argument 3"), ("Program.Main", "argument 4"), ("Program.Finish", "argument 3"),
        ]);
        found.Of(FactKind.Message).Should().BeEquivalentTo([
            ("Program.Main", "Failed: {…}"),
            ("Program.ShowUsage", "Usage: ShopFill <connection> <file> [max] [mode]"),
            ("Program.ShowUsage", "max is {…} when it is left out"),
            ("Program.Load", "Order {…} exists ({…})"),
            ("Program.Report", "Done.{…}!"),
            ("Program.Finish", "All orders were filled."),
        ]);
        found.Of(FactKind.Failure).Should().BeEquivalentTo([
            ("Program.Main", "exit code 1"),
            ("Program.Main", "catches Exception"),
            ("Program.CheckFile", "throws FileNotFoundException: No such file: {…}"),
            ("Program.CheckFile", "throws ArgumentException: file"),
            ("Program.Load", "throws InvalidOperationException: Unknown customer {…} in {…}"),
            ("Program.Cleanup", "catches IOException"),
            ("Program.Cleanup", "catches every exception"),
            ("Program.Cleanup", "exit code 3"),
            ("generated code", "throws ForeignKeyReferenceAlreadyHasValueException"),
        ]);
        found.Facts.Should().HaveCount(21);
        found.Notes.Should().Equal("source/ShopFill/Program.cs: some messages were not read, because they are made at another place or while the program runs (line 118, 140, 164).");
        found.Facts.Single(f => f.Value == "catches IOException").Limitations.Should().Equal(ProgramFacts.RethrowLimit);
        found.Facts.Single(f => f.Value == "catches Exception").Limitations.Should().BeEmpty("the program goes on");
        var step = found.Facts.Single(f => f.Kind == FactKind.Step);
        (step.File, step.Quote, step.Id).Should().Be(("source/ShopFill/Program.cs", "private static void Main(string[] args)", ""));
        step.Limitations.Should().Equal("This is about the steps that Program.Main calls, not about Program.Main itself. A step with (conditional) is not reached in every run. A step with (repeated) is in a loop, so it can run any number of times or not at all. "
            + "An exception, or a called method that ends the program, can also end the order early.");
    }

    /// <summary>A class that LINQ to SQL maps, as its tool writes it.</summary>
    private static string Mapped(string set, string attribute = "[Column(DbType = \"Int\")]") => $$"""
        using System;
        using System.CodeDom.Compiler;
        using System.Data.Linq;
        using System.Data.Linq.Mapping;
        using System.Runtime.CompilerServices;

        [Table(Name = "dbo.shop_Items")]
        class Item
        {
            private EntityRef<Order> _order;
            {{attribute}}
            public int OrderId { get { return 0; } set { {{set}} } }
        }
        """;

    [Theory]
    [InlineData("if (_order.HasLoadedOrAssignedValue) { throw new ForeignKeyReferenceAlreadyHasValueException(); }", "[Column(DbType = \"Int\")]", true)]
    [InlineData("if (_order.HasLoadedOrAssignedValue) throw new ForeignKeyReferenceAlreadyHasValueException();", "[Column]", true)]
    [InlineData("if (_order.HasLoadedOrAssignedValue || (_other.HasLoadedOrAssignedValue || this._third.HasLoadedOrAssignedValue)) throw new ForeignKeyReferenceAlreadyHasValueException();", "[Column]", true)]
    [InlineData("throw new InvalidOperationException(\"Closed.\");", "[GeneratedCode(\"tool\", \"1.0\")]", true)]
    // Not certain, so each stays a fact of its own
    [InlineData("if (_order.HasLoadedOrAssignedValue) { throw new ForeignKeyReferenceAlreadyHasValueException(); }", "", false)]
    [InlineData("if (_order.HasLoadedOrAssignedValue || value < 0) { throw new ForeignKeyReferenceAlreadyHasValueException(); }", "[Column]", false)]
    [InlineData("if (_order.HasLoadedOrAssignedValue && _other.HasLoadedOrAssignedValue) { throw new ForeignKeyReferenceAlreadyHasValueException(); }", "[Column]", false)]
    [InlineData("if (value < 0) { throw new ForeignKeyReferenceAlreadyHasValueException(); }", "[Column]", false)]
    [InlineData("throw new ForeignKeyReferenceAlreadyHasValueException();", "[Column]", false)]
    [InlineData("if (_order.HasLoadedOrAssignedValue) { throw new InvalidOperationException(); }", "[Column]", false)]
    [InlineData("throw new InvalidOperationException(\"Closed.\");", "[Column]", false)]
    [InlineData("throw new InvalidOperationException(\"Closed.\");", "[CompilerGenerated]", false)] // Also on the body of a lambda that a person wrote.
    public void Only_an_error_that_a_tool_wrote_for_certain_is_of_generated_code(string set, string attribute, bool isGenerated) =>
        Extract(Mapped(set, attribute)).Of(FactKind.Failure).Should().ContainSingle().Which.Subject.Should().Be(isGenerated ? "generated code" : "Item.OrderId");

    [Fact]
    public void A_class_that_a_tool_made_can_have_parts_that_a_person_wrote()
    {
        var found = Extract("using System; using System.CodeDom.Compiler; [GeneratedCode(\"tool\", \"1.0\")] class Orders { void Check() { throw new ArgumentException(\"No file.\"); } [GeneratedCode(\"tool\", \"1.0\")] void Read() { try { throw new ArgumentException(\"a\"); } catch (FormatException) { } Environment.Exit(4); } }");

        found.Of(FactKind.Failure).Should().Equal(("Orders.Check", "throws ArgumentException: No file."), ("generated code", "throws ArgumentException"), ("generated code", "catches FormatException"), ("Orders.Read", "exit code 4"));
        found.Facts.Where(f => f.Subject == "generated code").Should().OnlyContain(f => f.Limitations.Single() == ProgramFacts.GeneratedLimit);
        // A class of the program with the name of the attribute says nothing.
        Extract("class GeneratedCodeAttribute : System.Attribute { } class Orders { [GeneratedCode] void Read() { throw new System.ArgumentException(\"a\"); } }").Of(FactKind.Failure).Should().Equal(("Orders.Read", "throws ArgumentException: a"));
    }

    [Theory]
    [InlineData("One(); Two(1); return 0;", "One → Two")]
    [InlineData("Two(Two(Three() ? 1 : 2)); return 0;", "Three → Two → Two")]
    [InlineData("if (Three()) { One(); } else Two(1); One(); return 0;", "Three → One (conditional) → Two (conditional) → One")]
    [InlineData("if (args.Length == 0) return 1; One(); return 0;", "One (conditional)")]
    [InlineData("if (args.Length == 0) { Environment.Exit(1); } One(); return 0;", "One (conditional)")]
    [InlineData("return Two(1);", "Two")]
    [InlineData("for (int i = Two(0); Three(); Two(i)) { One(); } return 0;", "Two → Three (repeated) → One (repeated) → Two (repeated)")]
    [InlineData("foreach (char c in Two(1).ToString()) if (c == 'a') One(); return 0;", "Two → One (repeated)")]
    [InlineData("do { One(); } while (Three()); return 0;", "One (repeated) → Three (repeated)")]
    [InlineData("bool a = Three() && Three(); One(); return 0;", "Three → Three (conditional) → One")]
    [InlineData("switch (Two(1)) { case 1: One(); break; default: Three(); break; } One(); return 0;", "Two → One (conditional) → Three (conditional) → One")]
    [InlineData("int a = Two(1) switch { 1 => Two(2), _ => 3 }; return a;", "Two → Two (conditional)")]
    [InlineData("try { One(); } catch (Exception) { Two(1); } finally { Three(); } One(); return 0;", "One → Two (conditional) → Three → One")]
    [InlineData("try { if (args.Length == 0) return 1; One(); } finally { Three(); } Two(1); return 0;", "One (conditional) → Three → Two (conditional)")]
    [InlineData("try { if (args.Length == 0) Environment.Exit(1); } finally { Three(); } return 0;", "Three (conditional)")]
    [InlineData("try { if (args.Length == 0) throw new Exception(\"a\"); One(); } catch { } Two(1); return 0;", "One (conditional) → Two")]
    [InlineData("using (Store s = new Store()) { s.Open(); } Store.Make().Self.Open(); return 0;", "Store.Open → Store.Make → Store.Open")]
    [InlineData("Store s = null; s?.Open(); return 0;", "Store.Open (conditional)")]
    [InlineData("void Inner() { One(); } Inner(); return 0;", "Inner")]
    [InlineData("new List<string>().Open(); Console.Out.One(); return 0;", null)]
    [InlineData("args.Show(); Program.One(); return 0;", "One")]
    [InlineData("again: One(); if (Three()) goto again; return 0;", null)]
    // After an exit that is always reached, nothing runs
    [InlineData("One(); return 0; Two(1);", "One")]
    [InlineData("One(); Environment.Exit(0); Two(1); return 0;", "One")]
    [InlineData("One(); { return Two(1); } Three(); return 0;", "One → Two")]
    [InlineData("try { One(); return 0; } finally { Three(); } Two(1);", "One → Three")]
    [InlineData("try { One(); Environment.Exit(0); } finally { Three(); } return 0;", "One")]
    [InlineData("try { One(); return 0; Two(1); } catch { Three(); } Two(2); return 0;", "One → Three (conditional) → Two (conditional)")]
    [InlineData("try { return 0; } finally { Three(); Environment.Exit(1); Two(1); }", "Three")]
    [InlineData("while (true) { One(); return 0; } Two(1);", "One (repeated) → Two (conditional)")]
    public void Steps_are_in_the_order_of_work(string body, string? steps) => Steps(body).Should().Be(steps);

    [Fact]
    public void Calls_that_run_at_another_time_or_are_not_certain_have_a_note()
    {
        var found = InMain("Action a = () => One(); Two(1); args.Get().Open(); return 0;");

        found.Of(FactKind.Step).Should().Equal(("Program.Main", "Two"));
        found.Notes.Should().BeEquivalentTo(
            "Program.Main also has calls that the syntax does not connect to a method for certain, so they are not in its steps: Open.",
            "Program.Main has functions inside it that call methods of the program. When they run is not known, so these calls are not in its steps.",
            "source/ShopFill/A.cs: the arguments are also used in a way that was not followed (line 9).");
    }

    [Theory]
    [InlineData("new Thread(Work).Start(); One(); return 0;", "One", "source/ShopFill/A.cs: Program.Main gives methods of the program to other code. When they run is not known, so they are not in its steps: Work (line 9).")]
    [InlineData("Task.Run(Work);\nConsole.CancelKeyPress += Program.OnCancel; return 0;", null, "source/ShopFill/A.cs: Program.Main gives methods of the program to other code. When they run is not known, so they are not in its steps: Work, OnCancel (line 9, 10).")]
    [InlineData("Importer i = new Importer(); return 0;", null, "source/ShopFill/A.cs: Program.Main makes objects of the program whose constructors do work, which is not in its steps: Importer (line 9).")]
    [InlineData("new Listener(); return 0;", null, "source/ShopFill/A.cs: Program.Main makes objects of the program whose constructors do work, which is not in its steps: Listener (line 9).")]
    [InlineData("Inner(); return 0; void Inner() { One(); }", "Inner", "Program.Main has functions inside it that call methods of the program. When they run is not known, so these calls are not in its steps.")]
    [InlineData("new Holder(); One(); return 0;", "One", null)]
    [InlineData("return 0;", null, "source/ShopFill/A.cs: no steps of Program.Main were found, because it calls no method of the program directly (line 7).")]
    [InlineData("return 0; Task.Run(Work); new Importer();", null, "source/ShopFill/A.cs: no steps of Program.Main were found, because it calls no method of the program directly (line 7).")]
    public void Work_that_is_started_in_another_way_has_a_note(string body, string? steps, string? note)
    {
        const string Members = "static void Work() { } static void OnCancel(object s, ConsoleCancelEventArgs e) { } class Importer { public Importer() { Work(); } } class Holder { int _n; public Holder() { _n = 1; } } class Listener { public Listener() { Console.CancelKeyPress += OnCancel; } }";
        var found = InMain(body, Members);

        found.Of(FactKind.Step).Select(s => s.Value).SingleOrDefault().Should().Be(steps);
        if (note is not null)
            found.Notes.Should().Contain(note);
        else
            found.Notes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("return 2;", "exit code 2", false)]
    [InlineData("return -1;", "exit code -1", false)]
    [InlineData("return Failed;", "exit code 4", false)]
    [InlineData("return 0;", null, false)]
    [InlineData("Environment.ExitCode = 0; return 0;", null, false)]
    [InlineData("Func<int> f = () => 5; int Inner() { return 6; } return 0;", null, false)]
    [InlineData("return args.Length == 0 ? 1 : 0;", null, true)]
    [InlineData("return Two(1);", null, true)]
    [InlineData("Environment.Exit((int)DayOfWeek.Friday); return 0;", null, true)]
    [InlineData("Environment.Exit(args.Length); return 0;", null, true)]
    public void An_exit_code_is_read_or_has_a_note(string body, string? value, bool hasNote)
    {
        var found = InMain(body, "const int Failed = 4; static int Else() { return 7; }");

        found.Of(FactKind.Failure).Should().Equal(value is null ? [] : [("Program.Main", value)]);
        found.Notes.Contains("source/ShopFill/A.cs: some exit codes were not read, because they are only known when the program runs (line 9).").Should().Be(hasNote);
    }

    [Theory]
    [InlineData("class A { static void Main() { Environment.ExitCode = 3; } }", "exit code 3", null)]
    [InlineData("class A { static async Task Main() { Environment.ExitCode = 3; } }", "exit code 3", null)]
    [InlineData("Environment.ExitCode = 3;", "exit code 3", null)]
    [InlineData("Environment.ExitCode = 3; int Else() { return 4; }", "exit code 3", null)]
    [InlineData("class A { static void Main() { Environment.ExitCode = DateTime.Now.Day; } }", null, "some exit codes were not read, because they are only known when the program runs")]
    [InlineData("class A { static void Main() { Environment.ExitCode |= 1; } }", null, "some exit codes were not read, because they are only known when the program runs")]
    // The number that the entry point returns replaces the other one
    [InlineData("class A { static int Main() { Environment.ExitCode = 3; return 0; } }", null, ProgramFacts.ReplacedNote)]
    [InlineData("class A { static int Main() { B.Go(); return 0; } } class B { public static void Go() { Environment.ExitCode = 3; } }", null, ProgramFacts.ReplacedNote)]
    [InlineData("class A { static int Main() { Environment.ExitCode = DateTime.Now.Day; return 0; } }", null, ProgramFacts.ReplacedNote)]
    [InlineData("class A { static async Task<int> Main() { Environment.ExitCode = 3; return 0; } }", null, ProgramFacts.ReplacedNote)]
    [InlineData("Environment.ExitCode = 3; return 0;", null, ProgramFacts.ReplacedNote)]
    [InlineData("class B { void Go() { Environment.ExitCode = 3; } }", null, ProgramFacts.ReplacedNote)]
    [InlineData("class A { static int Main() { Environment.ExitCode = 0; return 0; } }", null, null)]
    public void An_exit_code_that_is_set_counts_only_when_the_entry_point_returns_none(string source, string? value, string? note)
    {
        var found = Extract("using System; using System.Threading.Tasks;\n" + source);

        found.Of(FactKind.Failure).Select(f => f.Value).Should().Equal(value is null ? [] : [value]);
        found.Notes.Where(n => n.Contains("exit code", StringComparison.OrdinalIgnoreCase)).Should().Equal(note is null ? [] : [$"source/ShopFill/A.cs: {note} (line 2)."]);
    }

    [Theory]
    [InlineData("class A { static int Main() => 2; }", "exit code 2")]
    [InlineData("using System.Threading.Tasks; class A { static async Task<int> Main() { return 2; } }", "exit code 2")]
    [InlineData("return 2;", "exit code 2")]
    public void Each_form_of_the_entry_point_can_give_an_exit_code(string source, string value) =>
        Extract(source).Of(FactKind.Failure).Select(f => f.Value).Should().Equal(value);

    [Theory]
    [InlineData("using System; One(args[0]); static void One(string a) { Console.WriteLine(\"Hi \" + a); }")]
    [InlineData("using System; public class Program { private static void _003CMain_003E_0024(string[] args) { One(args[0]); static void One(string a) { Console.WriteLine(\"Hi \" + a); } } }")]
    public void Statements_outside_of_a_type_are_the_entry_point(string source)
    {
        var found = Extract(source);

        found.Facts.Select(f => (f.Kind, f.Subject, f.Value)).Should().BeEquivalentTo([
            (FactKind.Step, "Program.Main", "One"), (FactKind.Argument, "Program.Main", "argument 1"), (FactKind.Message, "Program.Main", "Hi {…}")]);
    }

    [Fact]
    public void Two_entry_points_give_no_steps_and_arguments()
    {
        const string First = "class A { static void Main(string[] args) { Run(args[0]); } static void Run(string a) { } }";
        const string Second = "namespace Shop; class B { static async Task<int> Main(string[] args) { Run(args[1]); return 0; } static void Run(string a) { } }";

        var both = Extract(First, Second);
        both.Facts.Should().BeEmpty();
        both.Notes.Should().ContainSingle().Which.Should().StartWith("There are 2 possible entry points (A.Main in source/ShopFill/A.cs, B.Main in source/ShopFill/B.cs)");

        foreach (var name in (string[])["B", "Shop.B"])
            ProgramFacts.Extract([SourceSamples.Parse(First), SourceSamples.Parse(Second, "B.cs")], name).Of(FactKind.Argument).Should().Equal(("B.Main", "argument 2"));
        Extract("class A { void Main() { } static void Main(int a) { } }").Notes.Should().ContainSingle().Which.Should().StartWith("No entry point was found");
    }

    [Theory]
    [InlineData("Go(args);", "static void Go(string[] a) { var x = a[1]; }", "Program.Go argument 2")]
    [InlineData("Go(args);", "static void Go(string[] a) { Deep(a); } static void Deep(string[] b) { var x = b[0]; }", "Program.Deep argument 1")]
    [InlineData("var x = (args[0]); var y = int.Parse(args[2]);", "", "Program.Main argument 1", "Program.Main argument 3")]
    [InlineData("Func<string> f = () => args[0];", "", "Program.Main argument 1")]
    // Not the arguments, or not certain
    [InlineData("Go(args);", "static void Go(string[] a) { a = new string[2]; var x = a[1]; }")]
    [InlineData("Go(args); Go(new string[3]);", "static void Go(string[] a) { var x = a[1]; }")]
    [InlineData("Go(args); Action<string[]> f = Go;", "static void Go(string[] a) { var x = a[1]; }")]
    [InlineData("Go(args);", "static void Go(string[] a) { Deep(a); } static void Deep(string[] b) { var x = b[0]; } static void Other() { Deep(null); }")]
    [InlineData("args = new string[3]; var x = args[0];", "")]
    [InlineData("args[1] = \"a\"; var x = args[0];", "")]
    [InlineData("Array.Reverse(args); var x = args[0];", "")]
    [InlineData("Fix(ref args); var x = args[0];", "static void Fix(ref string[] a) { }")]
    [InlineData("var x = args[Two(1)]; foreach (string a in args) { }", "")]
    [InlineData("Go(\"a,b\".Split(','));", "static void Go(string[] args) { var x = args[1]; }")]
    [InlineData("if (args.Length > 2) { }", "")]
    // Changed through another name
    [InlineData("string[] a = args; a[0] = \"x\"; var y = args[0];", "")]
    [InlineData("string[] a = args; string[] b = a; Array.Sort(b); var y = args[0];", "")]
    [InlineData("string[] a; a = args; a[0] = \"x\"; var y = args[0];", "")]
    [InlineData("IList<string> a = (IList<string>)args; a[0] = \"x\"; var y = args[0];", "")]
    [InlineData("string[] a = args ?? new string[1]; a[0] = \"x\"; var y = args[0];", "")]
    [InlineData("_all = args; Go(); var y = args[0];", "static string[] _all; static void Go() { _all[0] = \"x\"; }")]
    [InlineData("Program._all = args; Go(); var y = args[0];", "static string[] _all; static void Go() { Program._all[0] = \"x\"; }")]
    [InlineData("string[] a = args; Go(a); var y = args[0];", "static void Go(string[] b) { b[0] = \"x\"; }")]
    [InlineData("new Fixer(args); var y = args[0];", "class Fixer { public Fixer(string[] b) { b[0] = \"x\"; } }")]
    [InlineData("IFix f = null; f.Fix(args); var y = args[0];", "interface IFix { void Fix(string[] b); } class Fixer : IFix { public void Fix(string[] b) { b[0] = \"x\"; } }")]
    [InlineData("string[] a = args; var y = args[0]; var z = a[1];", "", "Program.Main argument 1")]
    // Only the target of a copy changes
    [InlineData("string[] rest = new string[3]; Array.Copy(args, 1, rest, 0, 2); var x = args[0];", "", "Program.Main argument 1")]
    [InlineData("string[] rest = new string[3]; Array.Copy(args, rest, 2); var x = args[0];", "", "Program.Main argument 1")]
    [InlineData("string[] rest = new string[3]; args.CopyTo(rest, 0); rest[0] = \"x\"; var x = args[0];", "", "Program.Main argument 1")]
    [InlineData("string[] rest = new string[3]; Array.Copy(rest, 0, args, 0, 2); var x = args[0];", "")]
    [InlineData("string[] rest = new string[3]; Array.Copy(rest, args, 2); var x = args[0];", "")]
    [InlineData("Array.Copy(args, 1, args, 0, 2); var x = args[0];", "")]
    [InlineData("string[] rest = new string[3]; Array.Copy(length: 2, destinationArray: args, sourceArray: rest); var x = args[0];", "")]
    [InlineData("string[] rest = new string[3]; rest.CopyTo(args, 0); var x = args[0];", "")]
    // A static or private method has the name of one that can be replaced
    [InlineData("Go(args); IGo b = null; b.Go(new string[9]);", "interface IGo { void Go(string[] a); } static void Go(string[] a) { var x = a[1]; }", "Program.Go argument 2")]
    [InlineData("new Inner().Start(args); IGo b = null; b.Go(new string[9]);", "interface IGo { void Go(string[] a); } class Inner { public void Start(string[] a) { Go(a); } private void Go(string[] a) { var x = a[1]; } }", "Program.Inner.Go argument 2")]
    [InlineData("new Inner().Start(args); IGo b = null; b.Go(new string[9]);", "interface IGo { void Go(string[] a); } class Inner : IGo { public void Start(string[] a) { Go(a); } public void Go(string[] a) { var x = a[1]; } }")]
    // Another method can run instead
    [InlineData("Base b = new Real(); b.Go(args);", "class Base { public virtual void Go(string[] a) { var x = a[3]; } } class Real : Base { public override void Go(string[] a) { var x = a[4]; } }")]
    [InlineData("Real r = new Real(); r.Go(args); Base b = r; b.Go(new string[9]);", "class Base { public virtual void Go(string[] a) { } } class Real : Base { public override void Go(string[] a) { var x = a[4]; } }")]
    [InlineData("Real r = new Real(); r.Go(args); IGo b = r; b.Go(new string[9]);", "interface IGo { void Go(string[] a); } class Real : IGo { public void Go(string[] a) { var x = a[4]; } }")]
    [InlineData("Base b = new Base(); b.Go(args);", "class Base { public virtual void Go(string[] a) { var x = a[3]; } }", "Program.Base.Go argument 4")]
    public void An_argument_is_only_named_when_it_is_that_of_the_program(string body, string members, params string[] expected) =>
        InMain(body + " return 0;", members).Of(FactKind.Argument).Select(a => $"{a.Subject} {a.Value}").Should().Equal(expected);

    [Theory]
    [InlineData("if (args.Count() < 2 || args.Length == 0) { }", "", false)]
    [InlineData("if (args.Count(a => a == \"x\") < 2) { }", "", true)]
    [InlineData("string a = args.ElementAt(1);", "", true)]
    [InlineData("IGo g = null; g.Go(args);", "interface IGo { void Go(string[] a); }", true)]
    [InlineData("Base b = null; b.Go(args);", "abstract class Base { public abstract void Go(string[] a); }", true)]
    [InlineData("Base b = null; b.Go(args);", "class Base { public virtual void Go(string[] a) { } } class Real : Base { public override void Go(string[] a) { } }", true)]
    public void Arguments_that_are_not_followed_have_a_note(string body, string members, bool hasNote) =>
        InMain(body + " return 0;", members).Notes.Contains("source/ShopFill/A.cs: the arguments are also used in a way that was not followed (line 9).").Should().Be(hasNote);

    [Fact]
    public void Arguments_that_can_be_null_are_found() =>
        Extract("class A { public static int Main(string[]? args) { return int.Parse(args![0]); } }").Of(FactKind.Argument).Should().Equal(("A.Main", "argument 1"));

    [Fact]
    public void Types_that_the_compiler_adds_are_not_read() =>
        Extract("internal sealed class _003C_003Ez__ReadOnlyArray { void Add() { throw new System.NotSupportedException(); } } class A { void B() { throw new System.NotSupportedException(); } }")
            .Of(FactKind.Failure).Should().Equal(("A.B", "throws NotSupportedException"));

    [Fact]
    public void An_overload_is_not_the_method_that_gets_the_arguments() =>
        InMain("Go(args); Go(null, 1); return 0;", "static void Go(string[] a) { var x = a[1]; } static void Go(string[] a, int n) { var x = a[2]; }")
            .Of(FactKind.Argument).Should().Equal(("Program.Go", "argument 2"));

    [Theory]
    [InlineData("Console.WriteLine(\"{0} of {1}\");", "{0} of {1}")]
    [InlineData("Console.WriteLine(\"{0,5:N2} of {{x}}\", 1);", "{…} of {x}")]
    [InlineData("Console.Error.Write($\"{{a}} {args[0]}\");", "{a} {…}")]
    [InlineData("Console.Out.WriteLine(args.Length + 1 + \" rows\" + '!' + (1 + 2) + (\"a\" + args));", "{…} rows!{…}a{…}")]
    [InlineData("Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, \"Total {0}\", 1));", "Total {…}")]
    [InlineData("System.Console.WriteLine(\"a\");", "a")]
    [InlineData("MessageBox.Show(\"Done\", \"Shop\");", "Done")]
    [InlineData("MessageBox.Show(this, \"Done\", \"Shop\");", "Done")]
    [InlineData("MessageBox.Show(args[0], \"Shop\");", null)]
    [InlineData("Console.WriteLine(args[0]);", null)]
    [InlineData("Console.WriteLine();", null)]
    [InlineData("Console.WriteLine(\"{0\", 1);", null)]
    [InlineData("Console.WriteLine('a' + 1);", null)]
    [InlineData("Console.WriteLine(args.Length > 1 ? \"Yes\" : \"No\");", null)]
    [InlineData("Log.WriteLine(\"a\");", null)]
    [InlineData("Console.WriteLine(Hello);", "Hello there")]
    [InlineData("Console.WriteLine(Texts.Hello + 1);", "Hello you{…}")]
    [InlineData("Console.WriteLine(Loop);", null)]
    [InlineData("Console.WriteLine(\"a\" + (args == null ? \" exists\" : \" is missing\"));", null)]
    [InlineData("Console.WriteLine(\"a\" + (args[0] ?? \"none\"));", null)]
    [InlineData("Console.WriteLine($\"Is {(args == null ? \"on\" : \"off\")}\");", null)]
    [InlineData("Console.WriteLine(\"Is {0}\", args == null ? \"on\" : \"off\");", null)]
    [InlineData("Console.WriteLine(\"a\" + (args == null ? 1 : 2));", "a{…}")]
    public void A_message_is_read_when_all_of_it_is_understood(string code, string? text) =>
        InMain(code + " return 0;", "const string Hello = \"Hello \" + \"there\"; const string Loop = Loop + Loop; class Texts { public const string Hello = \"Hello you\"; }").Of(FactKind.Message).Should().Equal(text is null ? [] : [("Program.Main", text)]);

    [Theory]
    [InlineData("string text = args[0]; Console.WriteLine(text);", true)]
    [InlineData("Console.WriteLine(Resources.Usage);", true)]
    [InlineData("Console.WriteLine(\"a\" + (args == null ? \" exists\" : \" is missing\"));", true)]
    [InlineData("Console.WriteLine(\"{0}\", args[0]);", true)]
    [InlineData("MessageBox.Show(owner, \"Lost\");", true)]
    [InlineData("throw new Exception(args[0]);", true)]
    [InlineData("Console.WriteLine(); Console.Write(' '); Console.Write(\" \"); Console.Write(1); Console.Write(\"a\");", false)]
    [InlineData("throw new Exception(\"a\");", false)]
    [InlineData("throw new ArgumentException(\"Too long\", \"path\");", false)]
    [InlineData("throw new ArgumentNullException(\"path\");", false)]
    [InlineData("throw new System.ComponentModel.InvalidEnumArgumentException(\"value\", 1, typeof(int));", false)]
    [InlineData("throw new InvalidOperationException();", false)]
    [InlineData("throw new Exception(message: \"a\");", true)]
    [InlineData("throw new Library.FieldException(\"Field\", \"text\");", true)]
    [InlineData("throw new Library.FieldException($\"Field {args}\");", true)]
    [InlineData("throw new MissingMethodException(\"Store\", \"Open\");", true)]
    [InlineData("throw new Two(\"text\");", true)]
    [InlineData("throw new Two(\"text\", \"code\");", true)]
    [InlineData("throw new Two(\"text\", 1);", false)]
    public void A_message_that_is_not_read_has_a_note(string code, bool hasNote) =>
        InMain(code + " return 0;", "class Two : Exception { public Two(string s) : base(\"Shop \" + s) { } public Two(string s, string code) : base(s) { } public Two(string s, int n) : base(s) { } }").Notes.Contains("source/ShopFill/A.cs: some messages were not read, because they are made at another place or while the program runs (line 9).").Should().Be(hasNote);

    [Fact]
    public void The_known_exceptions_have_their_message_where_the_list_says()
    {
        var assemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(p => Path.GetFileNameWithoutExtension(p))
            .Where(n => n.StartsWith("System.", StringComparison.Ordinal)).Select(System.Reflection.Assembly.Load).ToList();
        var found = 0;
        foreach (var (name, space) in ExceptionTexts.MessageFirst.Concat(ExceptionTexts.MessageAlone).Concat(ExceptionTexts.MessageIsText))
        {
            // Some are only in the .NET Framework.
            if (assemblies.Select(a => a.GetType($"{space}.{name}")).FirstOrDefault(t => t is not null) is not { } type || type.GetConstructor([typeof(string)]) is not { } constructor)
                continue;
            object made;
            try
            {
                made = constructor.Invoke(["Closed"]);
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is PlatformNotSupportedException && !OperatingSystem.IsWindows())
            {
                continue;
            }
            ((Exception)made).Message.Should().StartWith("Closed", name);
            found++;
        }
        found.Should().BeGreaterThan(50);
    }

    [Fact]
    public void A_hidden_constant_is_not_read()
    {
        const string Source = "using System;\nclass A {\nconst string Hello = \"Hello you\";\nvoid B() { Console.WriteLine(Hello); } }";

        ProgramFacts.Extract([SourceSamples.Parse(Source, changed: [3])], null).Of(FactKind.Message).Should().BeEmpty();
    }

    [Fact]
    public void A_class_of_the_program_named_Console_or_Environment_is_not_that_of_the_system() =>
        Extract("using System; namespace Shop; class Console { public static void WriteLine(string a) { } } class Environment { public static void Exit(int n) { } } class A { void B() { Console.WriteLine(\"a\"); Environment.Exit(1); } }")
            .Facts.Should().BeEmpty();

    [Theory]
    [InlineData("throw new System.Configuration.ConfigurationErrorsException(\"No key\");", "ConfigurationErrorsException: No key")]
    [InlineData("throw new System.Text.Json.JsonException(\"No list\");", "JsonException: No list")]
    [InlineData("throw new System.Xml.XmlException(\"No node\", ex);", "XmlException: No node")]
    [InlineData("throw new AggregateException(\"Two errors\", ex);", "AggregateException: Two errors")]
    [InlineData("throw new System.ComponentModel.Win32Exception(5, \"No access\");", "Win32Exception: No access")]
    [InlineData("throw new System.ComponentModel.Win32Exception(\"No access\");", "Win32Exception: No access")]
    [InlineData("throw new System.Security.Cryptography.CryptographicException(\"No key\");", "CryptographicException: No key")]
    [InlineData("throw new System.Security.Cryptography.CryptographicException(\"No {0}\", \"key\");", "CryptographicException")]
    [InlineData("throw new MissingMethodException(\"Store\", \"Open\");", "MissingMethodException")]
    [InlineData("throw new Usual(\"Closed\", ex);", "Usual: Closed")]
    [InlineData("throw new Usual(\"Closed \" + args[0], new Exception());", "Usual: Closed {…}")]
    [InlineData("string text = \"a\"; throw new Usual(text, ex);", "Usual")]
    [InlineData("throw new DeepUsual(\"Closed\", ex);", "DeepUsual: Closed")]
    [InlineData("throw new Usual(\"Closed\", args.Find());", "Usual: Closed")]
    [InlineData("throw new Coded(\"Closed\", 5);", "Coded: Closed")]
    [InlineData("throw new Coded(\"file\", \"Closed\");", "Coded: Closed")]
    [InlineData("throw new Coded(\"Closed\", args.Find());", "Coded")]
    [InlineData("throw new System.ComponentModel.InvalidEnumArgumentException(\"value\", 1, typeof(int));", "InvalidEnumArgumentException")]
    [InlineData("throw new Library.FieldException(\"fieldName\", \"text\");", "FieldException")]
    [InlineData("throw new Library.InvalidOperationException(\"text\");", "InvalidOperationException")]
    [InlineData("throw new ObjectDisposedException(\"store\", \"Closed\");", "ObjectDisposedException: Closed")]
    [InlineData("throw new Plain(\"Closed\");", "Plain: Closed")]
    [InlineData("throw new Plain(\"Closed\", 1);", "Plain: Closed")]
    [InlineData("throw new Deep(\"Closed\");", "Deep: Closed")]
    [InlineData("throw new Adds(\"Closed\");", "Adds")]
    [InlineData("throw new DeepAdds(\"Closed\");", "DeepAdds")]
    [InlineData("throw new Named(\"path\");", "Named")]
    [InlineData("throw new Replaced(\"Closed\");", "Replaced")]
    [InlineData("throw new DeepReplaced(\"Closed\");", "DeepReplaced")]
    [InlineData("throw new Outside(\"Closed\");", "Outside")]
    [InlineData("throw new Circle(\"Closed\");", "Circle")]
    public void The_text_of_an_exception_is_only_read_when_it_is_its_message(string code, string value)
    {
        const string Types = """
            class Plain : Exception { public Plain(string s) : base(s) { } public Plain(string s, int n) : this(s) { } }
            class Usual : Exception { public Usual() { } public Usual(string s) : base(s) { } public Usual(string s, Exception e) : base(s, e) { } protected Usual(SerializationInfo i, StreamingContext c) : base(i, c) { } }
            class DeepUsual : Usual { public DeepUsual(string s, Exception e) : base(s, e) { } protected DeepUsual(SerializationInfo i, StreamingContext c) : base(i, c) { } }
            class Coded : Exception { public Coded(string s, int n) : base(s) { } public Coded(string file, string s) : base(s) { } }
            class Deep : Plain { public Deep(string s) : base(s) { } }
            class Adds : Exception { public Adds(string s) : base("Shop " + s) { } }
            class DeepAdds : Adds { public DeepAdds(string s) : base(s) { } }
            class Named : ArgumentNullException { public Named(string s) : base(s) { } }
            class Replaced : Exception { public Replaced(string s) : base(s) { } public override string Message { get { return "Else"; } } }
            class DeepReplaced : Replaced { public DeepReplaced(string s) : base(s) { } }
            class Outside : Library.FieldException { public Outside(string s) : base(s) { } }
            class Circle : Exception { public Circle(string s) : this(s) { } }
            """;
        InMain("Exception ex = null; " + code + " return 0;", Types).Of(FactKind.Failure).Should().Equal(("Program.Main", $"throws {value}"));
    }

    [Theory]
    [InlineData("throw new ArgumentNullException(\"path\");", "throws ArgumentNullException")]
    [InlineData("throw new ArgumentOutOfRangeException(\"n\", 1, \"Too large\");", "throws ArgumentOutOfRangeException: Too large")]
    [InlineData("var x = args ?? throw new System.IO.IOException(\"No \" + args);", "throws IOException: No {…}")]
    [InlineData("throw new ShopException(7, \"Closed\");", "throws ShopException: Closed")]
    [InlineData("throw new ShopException(\"code\");", "throws ShopException")]
    [InlineData("throw Make();", null)]
    [InlineData("Environment.Exit(-2);", "exit code -2")]
    [InlineData("Environment.Exit(args.Length);", null)]
    public void Failures_are_read(string code, string? value) =>
        InMain(code + " return 0;", "class ShopException : Exception { public ShopException(int n, string text) : base(text) { } public ShopException(string code) : base(\"Shop \" + code) { } }")
            .Of(FactKind.Failure).Should().Equal(value is null ? [] : [("Program.Main", value)]);

    [Fact]
    public void A_catch_with_a_condition_says_so() =>
        InMain("try { } catch (Exception ex) when (ex.Message == \"a\") { } return 0;").Facts.Single(f => f.Kind == FactKind.Failure)
            .Should().BeEquivalentTo(new { Value = "catches Exception", Limitations = new[] { ProgramFacts.FilterLimit } });

    [Fact]
    public void A_member_has_the_names_of_the_types_around_it() =>
        Extract("using System; namespace S.T { class A { class B { B() { Console.Write(\"a\"); } string C { get { Console.Write(\"b\"); return null; } } Action d = () => Console.Write(\"c\"); } } }")
            .Of(FactKind.Message).Should().Equal(("A.B.B", "a"), ("A.B.C", "b"), ("A.B.d", "c"));

    [Fact]
    public void A_hidden_number_is_not_a_fact()
    {
        var found = ProgramFacts.Extract(SourceSamples.ShopFill(changed: (n, text) => n == "Program.cs"
            ? [SourceSamples.LineWith(text, "Environment.Exit(1)"), SourceSamples.LineWith(text, "= args[1]"), SourceSamples.LineWith(text, "program.CheckFile(")] : []), null);

        found.Of(FactKind.Failure).Should().NotContain(("Program.Main", "exit code 1"));
        found.Of(FactKind.Argument).Should().NotContain(("Program.Main", "argument 2")).And.Contain(("Program.Main", "argument 1"));
        found.Of(FactKind.Step).Should().BeEmpty();
        found.Notes.Should().BeEquivalentTo(
            "The steps of Program.Main were left out: a value in its lines is hidden.",
            "source/ShopFill/Program.cs: some messages were not read, because they are made at another place or while the program runs (line 118, 140, 164).",
            "source/ShopFill/Program.cs: 2 facts were left out, because a value in their lines is hidden.");
    }

    [Fact]
    public void A_hidden_text_is_not_a_fact()
    {
        // Also when the list of changed lines does not have it.
        var found = Extract("using System; class A { void B() { Console.Write(\"key [REDACTED:SHOP_KEY]\"); Console.Write(\"https://a.test/?token=REDACTED_SECRET\"); throw new Exception(\"<REDACTED>\"); } }");

        found.Facts.Should().BeEmpty();
        found.Notes.Should().Contain("source/ShopFill/A.cs: 3 facts were left out, because a value in their lines is hidden.");
    }

    [Fact]
    public void Damaged_source_gives_what_can_be_read()
    {
        var found = ProgramFacts.Extract(SourceSamples.ShopFill((name, text) => name == "Program.cs" ? text[..text.IndexOf("Finish(args)", StringComparison.Ordinal)] : text), null);

        found.Of(FactKind.Message).Should().Equal(("Program.Main", "Failed: {…}"));
        found.Of(FactKind.Argument).Should().HaveCount(4);
        found.Of(FactKind.Step).Should().BeEmpty();
        found.Notes.Should().Contain("The steps of Program.Main were left out: a part of it is hidden or cannot be parsed.");

        var program = SourceSamples.ShopFill().Single(f => f.Evidence.File.EndsWith("Program.cs", StringComparison.Ordinal)).Tree.ToString();
        for (var length = 0; length < program.Length; length += 41)
        {
            FluentActions.Invoking(() => Extract(program[..length])).Should().NotThrow();
            FluentActions.Invoking(() => Extract(program[length..])).Should().NotThrow();
        }
    }

    [Theory]
    [InlineData("(", ")")]
    [InlineData("a.b().", "c()")]
    [InlineData("{", "}")]
    [InlineData("A<", ">")]
    [InlineData("a < ", "b")]
    [InlineData("!", "a")]
    [InlineData("(a)", "b")]
    [InlineData("x => ", "b")]
    [InlineData("a ? b : ", "c")]
    [InlineData("a ?? ", "c")]
    [InlineData("$\"{", "}\"")]
    [InlineData("a[", "]")]
    [InlineData("new { A = ", "}")]
    [InlineData("while (a) ", ";")]
    [InlineData("class A { ", "}")]
    [InlineData("x is A and ", "B")]
    [InlineData("if (x) { One(); } else ", ";")]
    [InlineData("$\"{')'+", "1}\"")]
    [InlineData("$\"{\")\"+", "1}\"")]
    [InlineData("$\"{/*)*/", "1}\"")]
    [InlineData("$@\"{\")\"+", "1}\"")]
    [InlineData("$\"\"\"{')'+", "1}\"\"\"")]
    [InlineData("a = $\"{(true ? \")\" : ", "\"\")}\"")]
    [InlineData("x?.", "")]
    [InlineData("x?.x()", "")]
    [InlineData("a + ", "b")]
    [InlineData("a = ", "b")]
    [InlineData("- ", "a")]
    [InlineData("(int)", "a")]
    [InlineData("await ", "a")]
    [InlineData("if (x) ", ";")]
    [InlineData("a: ", ";")]
    [InlineData("a switch { _ => 1 } ", "")]
    [InlineData("from a in ", "b select a")]
    [InlineData("x is not ", "b")]
    public void Deeply_nested_source_does_not_end_Prybar(string open, string close)
    {
        foreach (var depth in (int[])[390, 700, 5_000, 50_000])
        {
            // Such an error is no exception that a test can catch: it ends the test run.
            var thread = new Thread(() => InMain(string.Concat(Enumerable.Repeat(open, depth)) + string.Concat(Enumerable.Repeat(close, depth)) + ";"), 1024 * 1024);
            thread.Start();
            thread.Join();
        }
    }

    [Theory]
    [InlineData("string a{0} = \") ( {{ [ < \";\n")]
    [InlineData("string a{0} = $\"{{{{ ( {{(1 + 2):h'('}} [ \";\n")]
    [InlineData("string a{0} = @\"\\\"; string b{0} = \"\\\"(\";\n")]
    [InlineData("char a{0} = '('; char b{0} = '\\''; char c{0} = '\"'; // ( \"\n")]
    [InlineData("/* ( \" */ string a{0} = \"\"\"( \" { \"\"\";\n")]
    [InlineData("if (args.Length < {0}) {{ }}\n")]
    [InlineData("#region it's (\n#endregion\nint a{0} = 1;\n")]
    public void Brackets_in_texts_do_not_make_a_source_too_deep(string part)
    {
        var code = string.Concat(Enumerable.Range(0, 1_000).Select(i => part.Contains("{0}", StringComparison.Ordinal) && !part.Contains("\"\"\"", StringComparison.Ordinal)
            ? string.Format(System.Globalization.CultureInfo.InvariantCulture, part, i) : part.Replace("{0}", $"{i}", StringComparison.Ordinal)));

        Steps(code + "One(); return 0;").Should().Be("One");
    }

    [Theory]
    [InlineData("if (args.Length > 1) { Two(int.Parse(args[1])); return 1; }\n")]
    [InlineData("string[] a = args; Console.WriteLine(a[0]);\n")]
    [InlineData("Task.Run(One); Console.WriteLine(Else); Environment.ExitCode = 2;\n")]
    [InlineData("Console.WriteLine(\"a\" + args[0] + \"b\"); Go(args);\n")]
    [InlineData("try { throw new Exception(\"a\"); } catch (Exception ex) { One(); }\n")]
    public void Large_source_is_read_in_linear_time(string part) =>
        LinearTime.Check(count => string.Concat(Enumerable.Repeat(part, count)), 1_500, body => InMain(body, "static void Go(string[] a) { var x = a[1]; }"));
}
