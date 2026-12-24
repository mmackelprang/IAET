using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Specification.Facts;
using Prybar.Tests.Probes;

namespace Prybar.Specification.Tests;

public sealed class DataFactsTests
{
    private const string Orders = "Order_ID Int NOT NULL IDENTITY key; Name NVarChar(50); Customer_ID Int; -> dbo.shop_Customers by Customer_ID; ";

    /// <summary>A context with one table and one procedure. The marks are replaced by the tests.</summary>
    private const string Small = """
        using System;
        using System.Data.Linq;
        using System.Data.Linq.Mapping;
        using System.Data.SqlClient;
        using System.Linq;

        [Table(Name = "dbo.shop_Orders")]
        public class Order
        {
            [Column(DbType = "Int NOT NULL", IsPrimaryKey = true)]
            public int Id { get; set; }
            /*member*/
        }

        public class ShopContext : DataContext
        {
            public Table<Order> Orders => GetTable<Order>();

            [Function(Name = "dbo.shop_Close")]
            public int Close() => (int)ExecuteMethodCall(this, null).ReturnValue;
            /*context*/
        }

        public class Work
        {
            private ShopContext _db;

            private static ShopContext Open() => new ShopContext();

            public object Run(ShopContext db, Order order, object any)
            {
                /*code*/
                return null;
            }
            /*work*/
        }
        /*types*/
        """;

    private static FoundFacts Extract(params CSharpFile[] files) => DataFacts.Extract(files);

    private static FoundFacts With(string code = "", string member = "", string context = "", string work = "", string types = "") => Extract(SourceSamples.Parse(Small
        .Replace("/*code*/", code, StringComparison.Ordinal).Replace("/*member*/", member, StringComparison.Ordinal).Replace("/*context*/", context, StringComparison.Ordinal)
        .Replace("/*work*/", work, StringComparison.Ordinal).Replace("/*types*/", types, StringComparison.Ordinal)));

    [Fact]
    public void The_tables_of_ShopFill_are_complete()
    {
        var found = DataFacts.Extract(SourceSamples.ShopFill());

        found.Of(FactKind.Table).Should().BeEquivalentTo([
            ("dbo.shop_Orders", Orders + "read, written"),
            ("dbo.shop_Customers", "Customer_ID Int NOT NULL key; Name NVarChar(80) NOT NULL; read"),
            ("dbo.shop_Items", "Item_ID Int NOT NULL key; Order_ID Int NOT NULL; Price (C# decimal); -> dbo.shop_Orders by Order_ID; written"),
            ("dbo.shop_Audit", "Text NVarChar(200); Audit_ID Int NOT NULL key; only mapped"),
        ]);
        found.Facts.Where(f => f.Kind == FactKind.Table && f.Limitations.Count > 0).Select(f => (f.Subject, string.Join(' ', f.Limitations))).Should().Equal(
            ("dbo.shop_Customers", $"{DataFacts.ReadLimit} {DataFacts.TextLimit}"), ("dbo.shop_Orders", DataFacts.TextLimit));
    }

    [Fact]
    public void The_procedures_and_SQL_texts_of_ShopFill_are_complete()
    {
        var found = DataFacts.Extract(SourceSamples.ShopFill());

        found.Of(FactKind.Procedure).Should().BeEquivalentTo([
            ("dbo.shop_Close", "Order_ID Int in; Result NVarChar(20) in/out; gives back a number (C# int); called"),
            ("dbo.shop_Purge", "before DateTime in; gives back rows with these columns; Item_ID Int NOT NULL key; Order_ID Int NOT NULL; Price (C# decimal); only mapped"),
        ]);
        found.Of(FactKind.SqlText).Should().BeEquivalentTo([
            ("Program.Report", "UPDATE dbo.shop_Counters SET N = {0}"),
            ("Program.Report", "SELECT COUNT(*) FROM dbo.shop_Orders"),
            ("Program.Report", "SELECT Name\nFROM dbo.shop_Customers"),
            ("Program.Report", "DELETE FROM dbo.shop_Log"),
            ("Program.Report", "DELETE FROM {…}"),
            ("Program.Report", "EXEC dbo.shop_Nightly"),
            ("Program.Report", "SELECT 1"),
        ]);
        found.Facts.Should().HaveCount(13);
        found.Notes.Should().Equal(DataFacts.SyntaxNote);
    }

    [Fact]
    public void A_fact_says_where_it_was_found()
    {
        var fact = DataFacts.Extract(SourceSamples.ShopFill()).Facts.Single(f => f.Subject == "dbo.shop_Orders");

        fact.Should().BeEquivalentTo(new SpecFact
        {
            Kind = FactKind.Table, Subject = "dbo.shop_Orders", Value = Orders + "read, written", Quote = "[Table(Name = \"dbo.shop_Orders\")]",
            File = "source/ShopFill/shop_Order.cs", Line = 7, Sha256 = SourceSamples.Sha, Evidence = EvidenceKind.Derivation,
            Limitations = [DataFacts.TextLimit],
        });
    }

    [Theory]
    [InlineData("namespace Shop; [Table(Name = \"dbo.shop_Orders\")] class Order { [Column(DbType = \"Int\")] public int Id; }")]
    [InlineData("using System.ComponentModel.DataAnnotations.Schema; [Table(\"shop_Orders\")] class Order { [Column(\"Id\")] public int Id { get; set; } }")]
    [InlineData("using System.Data.Linq.Mapping; namespace Shop; class TableAttribute : System.Attribute { } [Table(Name = \"dbo.shop_Orders\")] class Order { [Column(DbType = \"Int\")] public int Id; }")]
    public void A_class_with_its_own_Table_attribute_is_not_a_table(string source) =>
        Extract(SourceSamples.Parse(source)).Should().BeEquivalentTo(new FoundFacts([], []));

    [Theory]
    [InlineData("[System.Data.Linq.Mapping.Table(Name = \"dbo.a\")] class A { [global::System.Data.Linq.Mapping.ColumnAttribute(DbType = \"Int\")] public int Id; }")]
    [InlineData("using M = System.Data.Linq.Mapping; [M.Table(Name = \"dbo.a\")] class A { [M.Column(DbType = \"Int\")] public int Id; }")]
    [InlineData("namespace S { using System.Data.Linq.Mapping; [Table(Name = \"dbo.a\")] class A { [Column(DbType = \"Int\")] public int Id; } }")]
    public void The_attribute_is_found_by_each_of_its_names(string source) =>
        Extract(SourceSamples.Parse(source)).Of(FactKind.Table).Should().Equal(("dbo.a", "Id Int; only mapped"));

    [Theory]
    // Written
    [InlineData("db.Orders.InsertOnSubmit(order);", "written")]
    [InlineData("db.Orders.DeleteAllOnSubmit(new[] { order });", "written")]
    [InlineData("_db.Orders.InsertOnSubmit(order);", "written")]
    [InlineData("this._db.Orders.InsertOnSubmit(order);", "written")]
    [InlineData("Open().Orders.InsertOnSubmit(order);", "written")]
    [InlineData("((ShopContext)any).Orders.InsertOnSubmit(order);", "written")]
    [InlineData("db?.Orders.InsertOnSubmit(order);", "written")]
    [InlineData("using var x = new ShopContext(); x.Orders.DeleteOnSubmit(order);", "written")]
    [InlineData("db.GetTable<Order>().InsertOnSubmit(order);", "written")]
    [InlineData("Table<Order> t = db.Orders; t.InsertOnSubmit(order);", "written")]
    [InlineData("var t = db.GetTable<Order>(); t.InsertOnSubmit(order);", "written")]
    // Read
    [InlineData("foreach (Order x in db.Orders) { }", "read")]
    [InlineData("var q = from o in db.Orders select o;", "read")]
    [InlineData("any = db.Orders.Where((Order o) => o.Id == 1).ToList();", "read")]
    [InlineData("any = Enumerable.ToList(db.Orders);", "read")]
    [InlineData("IQueryable<Order> q = db.Orders;", "read")]
    [InlineData("var q = from c in any.List() join o in db.Orders on c equals o.Id select o;", "read")]
    [InlineData("any = db.Orders as IQueryable<Order>;", "read")]
    [InlineData("db.Orders.InsertOnSubmit(order); return db.Orders.Count();", "read, written")]
    // Not a use of the table
    [InlineData("", "only mapped")]
    [InlineData("db.Orders.Context.SubmitChanges();", "only mapped")]
    [InlineData("if (db.Orders != null) { }", "only mapped")]
    [InlineData("Console.WriteLine(\"Orders filled.\");", "only mapped")]
    // Not certain
    [InlineData("db.Orders.Attach(order);", null)]
    [InlineData("any.Find().Orders.InsertOnSubmit(order);", null)]
    [InlineData("ITable t = db.GetTable(typeof(Order));", null)]
    [InlineData("ITable t = db.Orders;", null)]
    // Named in a text, which can be SQL or a message
    [InlineData("new SqlCommand(\"UPDATE dbo.shop_Orders SET Id = 1\");", "mapped, and named in a text")]
    [InlineData("Copy(\"[dbo].[shop_Orders]\");", "mapped, and named in a text")]
    [InlineData("db.Orders.InsertOnSubmit(order); Copy(\"DELETE FROM shop_Orders\");", "written")]
    [InlineData("(any == null ? db.Orders : _db.Orders).InsertOnSubmit(order);", null)]
    [InlineData("var t = Other ?? db.Orders; t.InsertOnSubmit(order);", null)]
    [InlineData("foreach (var t in new[] { db.Orders }) t.InsertOnSubmit(order);", null)]
    [InlineData("var h = new { T = db.Orders }; h.T.InsertOnSubmit(order);", null)]
    [InlineData("var h = (db.Orders, 1); h.Item1.InsertOnSubmit(order);", null)]
    [InlineData("IQueryable<Order> q = db.Orders; ((Table<Order>)q).InsertOnSubmit(order);", null)]
    [InlineData("IQueryable<Order> q = db.Orders; (q as Table<Order>).InsertOnSubmit(order);", null)]
    [InlineData("IQueryable<Order> q = db.Orders; ((ITable)q).InsertOnSubmit(order);", null)]
    [InlineData("((Table<Order>)any).InsertOnSubmit(order);", null)]
    [InlineData("((Table<Order>)db.Orders).InsertOnSubmit(order);", null)]
    [InlineData("object t = db.Orders;", null)]
    [InlineData("dynamic t = db.Orders; t.InsertOnSubmit(order);", null)]
    [InlineData("Action<Table<Order>> f = t => t.InsertOnSubmit(order); f(db.Orders);", null)]
    [InlineData("Outside.Save(db.Orders);", null)]
    [InlineData("new Outside(db.Orders);", null)]
    [InlineData("db.Orders.DeleteEach();", null)]
    [InlineData("db.Orders.GetNewBindingList().Add(order);", null)]
    [InlineData("Func<object> f = () => db.Orders;", null)]
    // The type of a dynamic value is only known when the program runs.
    [InlineData("dynamic d = db; d.Orders.InsertOnSubmit(order);", null)]
    [InlineData("((dynamic)any).Orders.InsertOnSubmit(order);", null)]
    public void What_the_program_does_with_a_table_is_told_or_left_out(string code, string? use)
    {
        var found = With(code);

        found.Of(FactKind.Table).Should().Equal(use is null ? [] : [("dbo.shop_Orders", $"Id Int NOT NULL key; {use}")]);
        found.Notes.Any(n => n.StartsWith("The table dbo.shop_Orders was left out", StringComparison.Ordinal)).Should().Be(use is null);
    }

    [Theory]
    [InlineData("Console.WriteLine(\"Member \" + order.Id);")]
    [InlineData("Console.WriteLine(\"Member\");")]
    [InlineData("throw new Exception(\"Select a member first.\");")]
    [InlineData("Console.WriteLine($\"Member {order.Id} was not found.\");")]
    public void A_message_with_the_name_of_a_table_does_not_take_the_table_away(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var source = Small.Replace("dbo.shop_Orders", "dbo.Member", StringComparison.Ordinal).Replace("dbo.shop_Close", "dbo.Exception", StringComparison.Ordinal);

        foreach (var (code, use) in new[] { ("db.Orders.InsertOnSubmit(order); db.Close();", "written"), ("", "mapped") })
        {
            var found = Extract(SourceSamples.Parse(source.Replace("/*code*/", code + message, StringComparison.Ordinal)));

            found.Of(FactKind.Table).Should().ContainSingle().Which.Value.Should().Contain(use);
            found.Of(FactKind.Procedure).Should().ContainSingle();
            found.Notes.Should().NotContain(n => n.Contains("left out", StringComparison.Ordinal));
        }
    }

    // ── Code that the program may not get to ─────────────────────────────────

    /// <summary>Uses in the methods of a class Old, and what Main does.</summary>
    private static IReadOnlyList<string> Limits(string main, string old = "public void Save(ShopContext db, Order o) { db.Orders.InsertOnSubmit(o); }", string types = "") =>
        With(types: $"class Program {{ static ShopContext db; static Order order; static void Main() {{ {main} }} }} class Old {{ {old} }} {types}").Facts.Single(f => f.Kind == FactKind.Table).Limitations;

    [Theory]
    [InlineData("new Old().Save(db, order);")]
    [InlineData("var old = new Old(); old.Save(db, order);")]
    [InlineData("dynamic old = new Old(); old.Save(db, order);")]
    [InlineData("Unknown().Save(db, order);")]
    [InlineData("new[] { 1 }.ToList().ForEach(i => new Old().Save(db, order));")]
    [InlineData("Step();", "public void Save(ShopContext db, Order o) { db.Orders.InsertOnSubmit(o); }", "static class Steps { } partial class Program { static void Step() { new Old().Save(db, order); } }")]
    [InlineData("var o = new Old();", "public Old() { Program.db.Orders.InsertOnSubmit(null); }")]
    [InlineData("var o = new Old().Rows;", "public object Rows { get { Program.db.Orders.InsertOnSubmit(null); return null; } }")]
    [InlineData("using (new Old()) { }", "public void Dispose() { Program.db.Orders.InsertOnSubmit(null); }")]
    [InlineData("IJob job = null; job.Run();", "public void Run() { Program.db.Orders.InsertOnSubmit(null); }", "interface IJob { void Run(); }")]
    [InlineData("Old.Start();", "static int x = Fill(); static int Fill() { Program.db.Orders.InsertOnSubmit(null); return 1; } public static void Start() { }")]
    public void A_use_that_the_program_gets_to_has_no_limit(string main, string old = "public void Save(ShopContext db, Order o) { db.Orders.InsertOnSubmit(o); }", string types = "") =>
        Limits(main, old, types).Should().BeEmpty();

    [Fact]
    public void A_table_that_only_unreached_code_uses_says_which()
    {
        Limits("Console.WriteLine(1);").Should().Equal("Nothing was found that leads from Program.Main to the code that uses it: Old.Save.");
        Limits("foreach (var o in db.Orders) { }").Should().Equal("Nothing was found that leads from Program.Main to the code that changes it: Old.Save.");
        // The same name in another class is not this one.
        Limits("new Other().Save();", types: "class Other { public void Save() { } }").Should().Equal("Nothing was found that leads from Program.Main to the code that uses it: Old.Save.");
    }

    [Theory]
    [InlineData("var t = new Timer(); t.Elapsed += (s, e) => new Old().Save(db, order);")]
    [InlineData("var t = new Timer(); t.Elapsed += new Old().Tick;", "public void Tick(object s, EventArgs e) { Program.db.Orders.InsertOnSubmit(null); }")]
    [InlineData("Service.Run(new Old());", "protected override void OnStart() { Program.db.Orders.InsertOnSubmit(null); }", "partial class Old : ServiceBase { }")]
    public void A_use_that_something_else_starts_says_so(string main, string old = "public void Save(ShopContext db, Order o) { db.Orders.InsertOnSubmit(o); }", string types = "") =>
        Limits(main, old, types).Should().ContainSingle().Which.Should().Match("Only code that something else starts, such as an event, a timer or a library, uses it: Old.*. Whether that happens was not established.");

    [Fact]
    public void With_reflection_or_without_an_entry_point_nobody_says_that_code_is_not_reached()
    {
        Limits("typeof(Old).GetMethod(\"Save\").Invoke(null, null);").Should().Equal("Whether the program gets to the code that uses it was not established, because the program can also call code by a name that is a value (reflection): Old.Save.");
        var found = With("db.Orders.InsertOnSubmit(order);");
        found.Facts.Single(f => f.Kind == FactKind.Table).Limitations.Should().BeEmpty();
        found.Notes.Should().Contain(n => n.Contains("has no single entry point", StringComparison.Ordinal));
    }

    [Fact]
    public void A_table_that_is_passed_on_is_followed()
    {
        const string Fill = "void Fill(Table<Order> t, Order o) { t.InsertOnSubmit(o); }";
        With("Fill(db.Orders, order);", work: Fill).Of(FactKind.Table).Should().Equal(("dbo.shop_Orders", "Id Int NOT NULL key; written"));
        With("Fill(db.Orders, order);", work: "void Fill(ITable t, Order o) { t.InsertOnSubmit(o); }").Of(FactKind.Table).Should().BeEmpty();
        With("any = Rows.Count();", work: "Table<Order> Rows => _db.Orders;").Of(FactKind.Table).Should().Equal(("dbo.shop_Orders", "Id Int NOT NULL key; read"));
        // Which table this is depends on the caller.
        With(work: "void Fill<T>(ShopContext db, T o) where T : class { db.GetTable<T>().InsertOnSubmit(o); }").Of(FactKind.Table).Should().BeEmpty();
        With(types: "static class More { public static void Put(this Table<Order> t, Order o) { t.InsertOnSubmit(o); } }", code: "db.Orders.Put(order);").Of(FactKind.Table).Should().BeEmpty("the method can do both");
    }

    [Fact]
    public void A_type_of_the_program_named_dynamic_is_known() =>
        With("new Holder().Get().Orders.InsertOnSubmit(order);", types: "class @dynamic { public ShopContext Self; public Table<Order> Orders; } class Holder { public @dynamic Get() => null; }")
            .Of(FactKind.Table).Should().Equal(("dbo.shop_Orders", "Id Int NOT NULL key; written"));

    [Fact]
    public void Another_class_with_the_same_names_is_not_the_context()
    {
        const string Else = "class Journal { public List<string> Orders; public void Close() { } public void Add() { Orders.InsertOnSubmit(\"a\"); } }";
        var found = With("new Journal().Orders.InsertOnSubmit(\"x\"); new Journal().Close();", types: Else);

        found.Of(FactKind.Table).Should().Equal(("dbo.shop_Orders", "Id Int NOT NULL key; only mapped"));
        found.Of(FactKind.Procedure).Should().Equal(("dbo.shop_Close", "no parameters; gives back a number (C# int); only mapped"));
    }

    [Theory]
    [InlineData("db.Close();", "called")]
    [InlineData("Open().Close();", "called")]
    [InlineData("any.Get().Close();", null)]
    [InlineData("dynamic d = db; d.Close();", null)]
    [InlineData("Func<int> f = db.Close;", null)]
    [InlineData("new SqlCommand(\"dbo.shop_Close\");", "mapped, and named in a text")]
    [InlineData("new SqlConnection().Close();", "only mapped")]
    public void Whether_a_procedure_is_called_is_told_or_left_out(string code, string? use) =>
        With(code).Of(FactKind.Procedure).Should().Equal(use is null ? [] : [("dbo.shop_Close", $"no parameters; gives back a number (C# int); {use}")]);

    private const string Row = "public class Row { [Column(Name = \"Order ID\", Storage = \"_a\", DbType = \"Int\")] public int? A { get; set; } [Column(CanBeNull = false)] public string Name { get; set; } public int Other { get; set; } }";
    private const string Total = "public class Total { [Column(DbType = \"Money\")] public decimal? Sum { get; set; } }";

    [Theory]
    // A number or another value
    [InlineData("[Function(Name = \"dbo.p\")] public int P() => 0;", "gives back a number (C# int)")]
    [InlineData("[Function(Name = \"dbo.p\")] [return: Parameter(DbType = \"Int\")] public int P() => 0;", "gives back a number (Int)")]
    [InlineData("[Function(Name = \"dbo.p\")] [return: Parameter(DbType = Names.Type)] public int P() => 0;", "gives back a number (C# int)")]
    [InlineData("[Function(Name = \"dbo.p\", IsComposable = true)] [return: Parameter(DbType = \"Decimal(9,2)\")] public decimal? P() => 0;", "gives back a number (Decimal(9,2))")]
    [InlineData("[Function(Name = \"dbo.p\", IsComposable = true)] public string P() => null;", "gives back a value (C# string)")]
    [InlineData("[Function(Name = \"dbo.p\", IsComposable = true)] public DateTime? P() => null;", "gives back a value (C# DateTime?)")]
    // Rows
    [InlineData("[Function(Name = \"dbo.p\")] public ISingleResult<Row> P() => null;", "gives back rows with these columns; Order ID Int; Name (C# string) (CanBeNull = false)")]
    [InlineData("[Function(Name = \"dbo.p\", IsComposable = true)] public IQueryable<Row> P() => null;", "gives back rows with these columns; Order ID Int; Name (C# string) (CanBeNull = false)")]
    [InlineData("[Function(Name = \"dbo.p\")] public ISingleResult<Order> P() => null;", "gives back rows with these columns; Id Int NOT NULL key")]
    [InlineData("[Function(Name = \"dbo.p\")] [ResultType(typeof(Row))] [ResultType(typeof(Total))] [ResultType(typeof(int))] public IMultipleResults P() => null;",
        "gives back one or more of 3 results; result 1 of 3: rows with these columns; Order ID Int; Name (C# string) (CanBeNull = false); result 2 of 3: rows with these columns; Sum Money; result 3 of 3: a number (C# int)")]
    [InlineData("[Function(Name = \"dbo.p\")] [ResultType(typeof(Total))] public IMultipleResults P() => null;", "gives back rows with these columns; Sum Money")]
    [InlineData("[Function(Name = \"dbo.p\")] [ResultType(typeof(int))] public IMultipleResults P() => null;", "gives back a number (C# int)")]
    // Not described
    [InlineData("[Function(Name = \"dbo.p\")] public ISingleResult<Work> P() => null;", "gives back rows, and the code does not describe their columns")]
    [InlineData("[Function(Name = \"dbo.p\")] public ISingleResult<Gone> P() => null;", "gives back rows, and the code does not describe their columns")]
    [InlineData("[Function(Name = \"dbo.p\")] public IMultipleResults P() => null;", "gives back something that the code does not describe (C# IMultipleResults)")]
    [InlineData("[Function(Name = \"dbo.p\")] public object P() => null;", "gives back something that the code does not describe (C# object)")]
    [InlineData("[Function(Name = \"dbo.p\")] public Work P() => null;", "gives back something that the code does not describe (C# Work)")]
    [InlineData("[Function(Name = \"dbo.p\")] public void P() { }", "gives back nothing that the code describes")]
    // Not read, which does not lose what is known about the procedure
    [InlineData("[Function(Name = \"dbo.p\")] public ISingleResult<Late> P() => null;", "gives back rows, and their columns were not read: its class derives from another one, which can have columns too")]
    [InlineData("[Function(Name = \"dbo.p\")] public ISingleResult<Odd> P() => null;", "gives back rows, and their columns were not read: Name in one of its attributes is not a plain text")]
    public void A_procedure_says_what_it_gives_back(string method, string result)
    {
        const string Others = "public class Late : Row { [Column(DbType = \"Int\")] public int Z { get; set; } } public class Odd { [Column(Name = Names.Odd)] public int Z { get; set; } }";

        With(context: method, types: $"{Row} {Total} {Others}").Of(FactKind.Procedure).Should().Contain(("dbo.p", $"no parameters; {result}; only mapped"));
    }

    [Fact]
    public void A_result_column_without_a_name_does_not_get_that_of_its_member()
    {
        const string Types = """
            public class Count { [Column(Name = "", DbType = "Int NOT NULL")] public int Column1 { get; set; } [Column(Name = "", CanBeNull = false)] public string Column2 { get; set; } [Column(DbType = "Int")] public int Sum { get; set; } }
            [Table(Name = "dbo.shop_Odd")] public class Odd { [Column(Name = "", DbType = "Int")] public int Id { get; set; } }
            """;

        var found = With(context: "[Function(Name = \"dbo.p\")] public ISingleResult<Count> P() => null;", types: Types);

        found.Of(FactKind.Procedure).Should().Contain(("dbo.p", "no parameters; gives back rows with these columns; without a name (Column1 in the code) Int NOT NULL; without a name (Column2 in the code) (C# string) (CanBeNull = false); Sum Int; only mapped"));
        found.Of(FactKind.Table).Should().Contain(t => t.Item1 == "dbo.shop_Odd" && t.Item2.StartsWith("Id Int;"), "every column of a table has a name");
    }

    [Fact]
    public void A_name_with_the_separator_stays_one_part()
    {
        const string Types = "public class Odd { [Column(Name = \"A; B\", DbType = \"Int\")] public int A { get; set; } [Column(DbType = \"Int\")] public int C { get; set; } }";

        var procedure = With(context: "[Function(Name = \"dbo.p\")] public ISingleResult<Odd> P([Parameter(Name = \"X; gives back Y\", DbType = \"Int\")] int x) => null;", types: Types).Facts.Single(f => f.Kind == FactKind.Procedure && f.Subject == "dbo.p");

        var parts = FactParts.Split(procedure.Value);
        parts.Should().Equal("X; gives back Y Int in", "gives back rows with these columns", "A; B Int", "C Int", "only mapped");
    }

    [Theory]
    [InlineData("a; b", "a", "b")]
    [InlineData("a\\; b", "a; b")]
    [InlineData("a\\\\; b", "a\\", "b")]
    [InlineData("a\\\\\\; b\\\\", "a\\; b\\")]
    [InlineData("a;; ;b\\c;d", "a;", ";b\\c;d")]
    public void Parts_are_joined_and_split_without_a_loss(string joined, params string[] parts)
    {
        FactParts.Join(parts).Should().Be(joined);
        FactParts.Split(joined).Should().Equal(parts);
    }

    [Fact]
    public void What_the_result_does_not_say_is_a_limitation()
    {
        const string Methods = """
            [Function(Name = "dbo.a")] public int A() => 0;
            [Function(Name = "dbo.b", IsComposable = true)] public int B() => 0;
            [Function(Name = "dbo.c")] public ISingleResult<Row> C() => null;
            [Function(Name = "dbo.d")] [ResultType(typeof(Row))] [ResultType(typeof(Total))] public IMultipleResults D() => null;
            [Function(Name = "dbo.e")] [ResultType(typeof(Row))] public IMultipleResults E() => null;
            """;

        var limits = With(context: Methods, types: Row + Total).Facts.Where(f => f.Kind == FactKind.Procedure).ToDictionary(f => f.Subject, f => f.Limitations);

        limits["dbo.a"].Should().Equal(DataFacts.NumberLimit);
        limits["dbo.b"].Should().Equal(DataFacts.FunctionLimit);
        limits["dbo.c"].Should().BeEmpty();
        limits["dbo.d"].Should().Equal(DataFacts.ResultsLimit);
        limits["dbo.e"].Should().Equal("The code names only this result, but not whether it always comes, or how often.");
    }

    [Theory]
    [InlineData("public int? A", "gives back rows, and their columns were not read: a value in its lines is hidden")]
    [InlineData("public class Row", "gives back rows, and their columns were not read: a value in its lines is hidden")]
    [InlineData("public int Unrelated", "gives back rows with these columns; A Int")]
    public void A_hidden_column_is_told_and_the_procedure_stays(string changed, string result)
    {
        const string Source = """
            using System.Data.Linq;
            using System.Data.Linq.Mapping;
            public class ShopContext : DataContext
            {
                [Function(Name = "dbo.p")]
                public ISingleResult<Row> P() => null;
                public int Unrelated;
            }
            public class Row
            {
                [Column(DbType = "Int")]
                public int? A { get; set; }
            }
            """;

        var found = Extract(SourceSamples.Parse(Source, changed: [SourceSamples.LineWith(Source, changed)]));

        found.Of(FactKind.Procedure).Select(f => f.Value).Should().ContainSingle().Which.Should().StartWith($"no parameters; {result}");
    }

    [Fact]
    public void Another_table_that_is_reached_through_an_association_is_not_called_unused()
    {
        const string Item = """
            [Table(Name = "dbo.shop_Items")]
            public class Item
            {
                private EntityRef<Order> _order;
                [Column(Name = "Order", DbType = "Int")]
                public int OrderId { get; set; }
                [Association(Name = "a", Storage = "_order", ThisKey = "OrderId", OtherKey = "Id", IsForeignKey = true)]
                public Order Parent { get { return _order.Entity; } set { _order.Entity = value; value.Items.Add(this); } }
            }
            """;
        const string Back = "[Association(Name = \"a\", OtherKey = \"OrderId\")] public EntitySet<Item> Items { get; set; }";

        With(member: Back, types: Item).Of(FactKind.Table).Should().BeEquivalentTo([("dbo.shop_Orders", "Id Int NOT NULL key; only mapped"), ("dbo.shop_Items", "Order Int; -> dbo.shop_Orders by Order; only mapped")]);
        foreach (var code in (string[])["order.Items.Add(null);", "any = order.Items.Count;", "any = db.Orders.Select((Order o) => o.Items);"])
            With(code, member: Back, types: Item).Of(FactKind.Table).Select(t => t.Subject).Should().NotContain("dbo.shop_Items", code);
    }

    [Theory]
    [InlineData("[Column(Name = Names.Total)] public int Total;", "is not a plain text")]
    [InlineData("[Column(DbType = \"Int\", IsPrimaryKey = Flags.On)] public int Total;", "is not true or false")]
    [InlineData("[Association(ThisKey = \"Id\", IsForeignKey = true)] public Unknown Other { get; set; }", "foreign keys cannot be followed")]
    [InlineData("[Association(IsForeignKey = true)] public Order Other { get; set; }", "foreign keys cannot be followed")]
    [InlineData("[Association(ThisKey = \"Gone\", IsForeignKey = true)] public Order Other { get; set; }", "names a member that is not a column")]
    public void A_table_that_cannot_be_read_in_full_is_left_out_with_a_note(string member, string reason)
    {
        var found = With(member: member);

        found.Of(FactKind.Table).Should().BeEmpty();
        found.Notes.Should().ContainSingle(n => n.StartsWith("The table dbo.shop_Orders was left out", StringComparison.Ordinal)).Which.Should().Contain(reason);
    }

    [Theory]
    [InlineData("[Table(Name = \"dbo.a\")] class A : Base { [Column(DbType = \"Int\")] public int Id; }")]
    [InlineData("[Table(Name = \"dbo.a\")] [InheritanceMapping(Code = \"b\", Type = typeof(B))] class A { [Column(DbType = \"Int\")] public int Id; }")]
    [InlineData("[Table(Name = \"dbo.a\")] class A { }")]
    [InlineData("[Table(Name = Names.A)] class A { [Column(DbType = \"Int\")] public int Id; }")]
    public void A_table_with_columns_at_another_place_is_left_out(string source)
    {
        var found = Extract(SourceSamples.Parse("using System.Data.Linq.Mapping; " + source));
        found.Facts.Should().BeEmpty();
        found.Notes.Should().Contain(n => n.Contains("was left out", StringComparison.Ordinal));
    }

    [Fact]
    public void A_partial_class_is_one_table() => Extract(
        SourceSamples.Parse("using System.Data.Linq.Mapping; [Table] partial class A { [Column(DbType = \"Int\")] public int Id; }"),
        SourceSamples.Parse("using System.Data.Linq.Mapping; partial class A { [Column(CanBeNull = false)] public string Name { get; set; } }", "B.cs"))
        .Of(FactKind.Table).Should().Equal(("A", "Id Int; Name (C# string) (CanBeNull = false); only mapped"));

    [Theory]
    [InlineData("shop_Order.cs", "NVarChar(50)", "dbo.shop_Orders", "table")]
    [InlineData("shop_Order.cs", "[Table(", "dbo.shop_Orders", "table")]
    [InlineData("shop_Order.cs", "public string Name", "dbo.shop_Orders", "table")]
    [InlineData("shop_Customer.cs", "[Table(", "dbo.shop_Customers", "table")]
    [InlineData("shop_Customer.cs", "[Table(", "dbo.shop_Orders", "table")]
    [InlineData("ShopDataContext.cs", "Name = \"Order_ID\"", "dbo.shop_Close", "procedure")]
    public void A_hidden_number_is_not_a_fact(string file, string part, string name, string what)
    {
        var found = DataFacts.Extract(SourceSamples.ShopFill(changed: (n, text) => n == file ? [SourceSamples.LineWith(text, part)] : []));

        found.Facts.Should().NotContain(f => f.Subject == name);
        found.Notes.Should().Contain($"The {what} {name} was left out: a value in its lines is hidden.");
    }

    [Fact]
    public void A_use_in_a_changed_line_is_not_certain()
    {
        var found = DataFacts.Extract(SourceSamples.ShopFill(changed: (n, text) => n == "Program.cs" ? [SourceSamples.LineWith(text, "shop_Items.InsertAllOnSubmit"), SourceSamples.LineWith(text, ".shop_Close(")] : []));

        found.Facts.Select(f => f.Subject).Should().NotContain(["dbo.shop_Items", "dbo.shop_Close"]);
        found.Notes.Should().Contain("The table dbo.shop_Items was left out: the syntax does not show for certain whether the program uses it, or how.");
    }

    [Fact]
    public void A_changed_line_in_a_method_of_the_class_does_not_matter()
    {
        var found = DataFacts.Extract(SourceSamples.ShopFill(changed: (n, text) => n == "shop_Order.cs" ? [SourceSamples.LineWith(text, "SendPropertyChanged(\"Name\")")] : []));
        found.Of(FactKind.Table).Should().HaveCount(4);
    }

    [Fact]
    public void A_table_with_hidden_lines_is_left_out_because_a_column_can_be_missing()
    {
        // The mark is valid C# here: an attribute of the next member.
        const string Column = "\t[Column(Storage = \"_Name\", DbType = \"NVarChar(80) NOT NULL\", CanBeNull = false)]";
        var found = DataFacts.Extract(SourceSamples.ShopFill((_, text) => text.Replace(Column, "[REDACTED]", StringComparison.Ordinal), (_, text) => SourceSamples.LineWith(text, "[REDACTED]") is > 0 and var line ? [line] : []));

        found.Of(FactKind.Table).Select(t => t.Subject).Should().BeEquivalentTo("dbo.shop_Orders", "dbo.shop_Items");
        found.Notes.Should().Contain("The table dbo.shop_Audit was left out: no use was found, but a part of the source is hidden or cannot be parsed.");
        found.Facts.Where(f => f.Kind == FactKind.Table).Should().OnlyContain(f => f.Limitations.Contains(DataFacts.GapLimit));
    }

    [Fact]
    public void A_hidden_SQL_text_is_not_a_fact()
    {
        const string Source = "using System.Data.SqlClient;\nclass A { void B() {\nnew SqlCommand(\"EXEC login 'a', '[REDACTED]'\");\nnew SqlCommand(\"SELECT 0\");\nnew SqlCommand(\"SELECT 2\"); } }";
        var found = Extract(SourceSamples.Parse(Source, changed: [4]));

        found.Of(FactKind.SqlText).Should().Equal(("A.B", "SELECT 2"));
        found.Notes.Should().Equal("source/ShopFill/A.cs: 2 facts were left out, because a value in their lines is hidden.");
    }

    [Theory]
    [InlineData("new SqlCommand(\"SELECT 1\");", "SELECT 1")]
    [InlineData("SqlCommand c = new(\"dbo.shop_Nightly\");", "dbo.shop_Nightly")]
    [InlineData("new SqlCommand { CommandText = \"SELECT 1\" };", "SELECT 1")]
    [InlineData("new SqlDataAdapter(\"SELECT * FROM a WHERE b = '\" + any + \"'\", c);", "SELECT * FROM a WHERE b = '{…}'")]
    [InlineData("new SqlCommand($\"SELECT {any:N}\");", "SELECT {…}")]
    [InlineData("new SqlCommand(@\"SELECT \"\"a\"\"\");", "SELECT \"a\"")]
    [InlineData("a.b.CommandText = \"SELECT a FROM b\";", "SELECT a FROM b")]
    [InlineData("db.ExecuteQuery(typeof(int), \"SELECT 1\");", "SELECT 1")]
    [InlineData("new SqlCommand(Sql);", "SELECT Id FROM dbo.a")]
    // Not SQL, or not certain
    [InlineData("new RootCommand(\"Fills the orders of a shop\");", null)]
    [InlineData("new Command(\"insert\", \"Adds an order\");", null)]
    [InlineData("a.b.CommandText = \"Fill\";", null)]
    [InlineData("x.ExecuteCommand(\"import\");", null)]
    [InlineData("new SqlDataAdapter(command);", null)]
    [InlineData("new PrintCommand(\"SELECT a FROM b\");", null)]
    public void SQL_is_only_read_from_a_database_command(string code, string? sql) =>
        With(code, work: "private const string Sql = \"SELECT Id FROM \" + Name; private const string Name = \"dbo.a\";", types: "class PrintCommand { }").Of(FactKind.SqlText).Should().Equal(sql is null ? [] : [("Work.Run", sql)]);

    [Theory]
    [InlineData("new SqlCommand(sql, null);", true)]
    [InlineData("new SqlDataAdapter(sql, c);", true)]
    [InlineData("a.b.CommandText = sql;", true)]
    [InlineData("new SqlCommand(\"SELECT a FROM b\" + (sql == null ? \"\" : \" WHERE c = 1\"));", true)]
    [InlineData("new SqlDataAdapter(command);", false)]
    [InlineData("new RootCommand(sql);", false)]
    public void SQL_that_is_made_elsewhere_has_a_note(string code, bool hasNote)
    {
        const string Note = "source/ShopFill/A.cs: the SQL text of a command is made at another place and was not read (line 32).";
        var found = With("string sql = Make(); " + code);

        found.Of(FactKind.SqlText).Should().BeEmpty();
        found.Notes.Contains(Note).Should().Be(hasNote);
    }

    [Fact]
    public void Damaged_source_gives_what_can_be_read()
    {
        // Cut in the middle of the second table.
        var found = DataFacts.Extract(SourceSamples.ShopFill((name, text) => name == "shop_Item.cs" ? text[..(text.Length / 2)] : text));

        found.Of(FactKind.Table).Select(t => t.Subject).Should().BeEquivalentTo("dbo.shop_Orders", "dbo.shop_Customers");
        found.Notes.Should().Contain("The table dbo.shop_Items was left out: a part of it cannot be parsed.");

        var program = SourceSamples.ShopFill().Single(f => f.Evidence.File.EndsWith("Program.cs", StringComparison.Ordinal)).Tree.ToString() + Small;
        for (var length = 0; length < program.Length; length += 97)
            FluentActions.Invoking(() => Extract(SourceSamples.Parse(program[..length]))).Should().NotThrow();
    }

    [Theory]
    [InlineData("db.Orders.InsertOnSubmit(order); Table<Order> t = db.Orders;\n")]
    [InlineData("order.Id = db.Close(); { Order order = db.Orders.First(o => o.Id == 1); }\n")]
    [InlineData("new SqlCommand(\"SELECT a FROM dbo.shop_Orders\" + a.b.c + 'x');\n")]
    public void Large_source_is_read_in_linear_time(string part) => LinearTime.Check(
        count => Small.Replace("/*code*/", string.Concat(Enumerable.Repeat(part, count)), StringComparison.Ordinal), 2_000, text => Extract(SourceSamples.Parse(text)));

    [Fact]
    public void A_very_long_text_is_read_in_linear_time() => LinearTime.Check(
        count => Small.Replace("/*code*/", $"new SqlCommand(\"SELECT \"{string.Concat(Enumerable.Repeat(" + order.Id + \", \"", count))});", StringComparison.Ordinal), 4_000, text => Extract(SourceSamples.Parse(text)));
}
