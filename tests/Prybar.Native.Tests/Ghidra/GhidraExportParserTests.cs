using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Native.Ghidra;
using Prybar.Tests.Probes;

namespace Prybar.Native.Tests.Ghidra;

public sealed class GhidraExportParserTests
{
    private const string Sample = """
        {
          "scriptVersion": "1",
          "program": { "name": "libbridge.so", "executableFormat": "Executable and Linking Format (ELF)", "languageId": "AARCH64:LE:64:v8A", "compilerSpecId": "default", "imageBase": "0x100000", "sha256": "abc" },
          "memoryBlocks": [ { "name": ".text", "start": "0x101000", "size": 4096, "read": true, "write": false, "execute": true, "initialized": true } ],
          "strings": [ { "address": "0x10a000", "value": "https://api.vendor.com/v2", "charset": "US-ASCII" } ],
          "externals": [ { "name": "SSL_CTX_new", "library": "libssl.so", "type": "function" } ],
          "functions": [
            { "name": "Java_com_app_Bridge_send", "entry": "0x101000", "size": 240, "isThunk": false, "isExternal": false, "signature": "int Java_com_app_Bridge_send(void)",
              "callers": [], "callees": ["encode_frame", "SSL_write"], "strings": ["CMD:%02x"], "pseudocode": "int Java_com_app_Bridge_send(void)\n{\n  return 0;\n}\n" },
            { "name": "encode_frame", "entry": "0x101100", "size": 80, "isThunk": false, "isExternal": false, "signature": "void encode_frame(void)",
              "callers": ["Java_com_app_Bridge_send"], "callees": [], "strings": [], "pseudocode": null, "decompileError": "timeout" }
          ],
          "functionCount": 2,
          "functionsExported": 2,
          "truncated": false
        }
        """;

    [Fact]
    public void Parse_reads_program_metadata_and_functions()
    {
        var export = GhidraExportParser.Parse(Sample);

        export.ProgramName.Should().Be("libbridge.so");
        export.LanguageId.Should().Be("AARCH64:LE:64:v8A");
        export.ImageBase.Should().Be("0x100000");
        export.FunctionCount.Should().Be(2);
        export.Truncated.Should().BeFalse();
        export.Functions.Should().HaveCount(2);

        var send = export.Functions.Single(f => f.Name == "Java_com_app_Bridge_send");
        send.EntryAddress.Should().Be("0x101000");
        send.Size.Should().Be(240);
        send.Callees.Should().Equal("encode_frame", "SSL_write");
        send.ReferencedStrings.Should().Equal("CMD:%02x");
        send.Pseudocode.Should().Contain("return 0;");

        export.Functions.Single(f => f.Name == "encode_frame").Pseudocode.Should().BeNull();
        export.Strings.Should().ContainSingle().Which.Value.Should().Be("https://api.vendor.com/v2");
        export.Externals.Should().ContainSingle().Which.Type.Should().Be("function");
    }

    [Fact]
    public void Parse_tolerates_missing_sections()
    {
        var export = GhidraExportParser.Parse("""{ "scriptVersion": "1" }""");

        export.Functions.Should().BeEmpty();
        export.Strings.Should().BeEmpty();
        export.FunctionCount.Should().Be(0);
    }

    private const string WithDebugFile = """
        {
          "scriptVersion": "3",
          "program": { "name": "program.bin", "pdbLoaded": true },
          "starts": [ "0x00401000", "0x00401100", "0x00401200", "0x00401300", "0x00401400", "broken" ],
          "functions": [
            { "name": "Total", "fullName": "Shop::Order::Total", "nameSource": "IMPORTED", "entry": "0x00401000", "sourcePaths": ["/c:/work/shopfill/orders.cpp"], "functionId": false,
              "signature": "int Total(Order * this, int count)", "pseudocode": "int Total() {}" },
            { "name": "FUN_00401100", "fullName": "FUN_00401100", "nameSource": "DEFAULT", "entry": "0x00401100", "sourcePaths": [], "functionId": false,
              "signature": "undefined FUN_00401100(void)", "pseudocode": null, "decompileError": "" },
            { "name": "_strlen", "fullName": "_strlen", "nameSource": "ANALYSIS", "entry": "0x00401200", "sourcePaths": [], "functionId": true, "signature": "" },
            { "name": "FUN_shop", "fullName": "FUN_shop", "nameSource": "IMPORTED", "entry": "0x00401300", "sourcePaths": ["C:\\Work\\ShopFill\\Names.cpp"], "functionId": false }
          ],
          "functionCount": 5,
          "truncated": true
        }
        """;

    [Fact]
    public void Parser_reads_names_origin_and_signature()
    {
        var export = GhidraExportParser.Parse(WithDebugFile);

        export.DebugFileLoaded.Should().BeTrue();
        export.Starts.Should().BeEquivalentTo([0x401000UL, 0x401100UL, 0x401200UL, 0x401300UL, 0x401400UL], "functions past the limit count too");
        var (total, unnamed, library, odd) = (export.Functions[0], export.Functions[1], export.Functions[2], export.Functions[3]);
        total.FullName.Should().Be("Shop::Order::Total");
        total.Signature.Should().Be("int Total(Order * this, int count)");
        total.Origin.Should().Be(CodeOrigin.Own);
        total.IsGeneratedName.Should().BeFalse();
        total.Status.Should().BeNull("it has code");

        unnamed.FullName.Should().BeNull("it does not differ from the name");
        unnamed.IsGeneratedName.Should().BeTrue();
        unnamed.Origin.Should().Be(CodeOrigin.Unknown);
        unnamed.SourceFile.Should().BeNull();
        unnamed.Status.Should().Be("failed", "Ghidra gives no reason for some failures");

        library.Origin.Should().Be(CodeOrigin.Library);
        library.IsGeneratedName.Should().BeFalse();
        library.Signature.Should().BeNull();
        library.Status.Should().BeNull("nobody asked for its code");
        odd.IsGeneratedName.Should().BeFalse("the script says where a name is from, not its text");
    }

    [Fact]
    public void Source_file_is_stored_without_its_folder()
    {
        var export = GhidraExportParser.Parse(WithDebugFile);

        export.Functions.Select(f => f.SourceFile).Should().Equal("orders.cpp", null, null, "Names.cpp");
        JsonSerializer.Serialize(export.Functions, NativeBinaryAnalyzer.JsonOptions).Should().NotContainEquivalentOf("work");
    }

    [Theory]
    [InlineData(CodeOrigin.Own, "orders.cpp", "/c:/tools/vc/include/vector", "/c:/work/shopfill/orders.cpp", "/c:/work/shopfill/stock.cpp")]
    [InlineData(CodeOrigin.Own, "orders.cpp", "", "/c:/work/shopfill/orders.cpp")]
    [InlineData(CodeOrigin.Library, "vector", "/c:/tools/vc/include/vector", "/c:/tools/vc/include/memory")]
    public void Own_source_file_wins_over_a_header_that_stands_first(CodeOrigin origin, string file, params string[] paths)
    {
        var json = JsonSerializer.Serialize(new { functions = new[] { new { name = "Fill", entry = "0x1000", sourcePaths = paths } } });

        var function = GhidraExportParser.Parse(json).Functions.Should().ContainSingle().Subject;

        function.Origin.Should().Be(origin);
        function.SourceFile.Should().Be(file);
    }

    [Theory]
    [InlineData("apply<`lambda_at_", @"C:\Work\someone\shop.fill\", "orders.cpp:7:42'>")]
    [InlineData("apply<`lambda_at_", @"\\server\someone\O'Neil-x\", "orders.cpp:7:42'>")]
    [InlineData("apply<(lambda_at_", "/home/someone/shop_fill/", "orders.cpp:7:42)>")]
    [InlineData("apply<(lambda_at_", "C:/Work/someone/shop_(old)/", "orders.cpp:7:42)>")]
    [InlineData("size<Shop::(unnamed_struct_at_", "/home/someone/", "orders.cpp:7:42)>")]
    [InlineData("size<(anonymous_union_at_", "/home/someone/", "orders.cpp:7:42)>")]
    [InlineData("size<(unnamed_enum_at_", "/home/someone/", "orders.cpp:7:42)>")]
    [InlineData("size<(unnamed_class_at_", "/home/someone/", "orders.cpp:7:42)>")]
    [InlineData("apply<(lambda_at_", @"shop\someone\", "orders.cpp:7:42)>")]
    [InlineData("apply<(lambda_at_", "/home/a:b/someone/", "orders.cpp:7:42)>")]
    [InlineData("apply<(lambda_at_", "/home/someone/", "_orders.cpp:7:42)>")]
    public void Path_in_a_name_is_cut_to_the_file_name(string start, string folder, string end)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(end);
        var (name, cut) = (start + folder + end, start + end);
        // As the decompiler prints them: other characters become an underscore, and comments keep the spaces and are wrapped.
        var inCode = Regex.Replace(name, "[^A-Za-z0-9_:<>]", "_");
        var inComment = name.Replace("_at_", " at\n   ", StringComparison.Ordinal).Replace("shop_", "shop\n   ", StringComparison.Ordinal);
        const string text = "puts(\"see lambda at /home/someone/notes.cpp:1:2\");";
        var code = $"/* DWARF original name: {inComment} */\n\nint {inCode}(int n)\n{{\n  {text}\n  n = '\"'; {inCode}(n);\n}}\n";
        object Function(string shown, string caller) => new { name = shown, fullName = "Shop::" + shown, signature = $"int {shown}(int n)", callers = new[] { caller }, callees = new[] { caller }, pseudocode = code };

        var functions = GhidraExportParser.Parse(JsonSerializer.Serialize(new { functions = new[] { Function(name, "main"), Function("main", name) } })).Functions;

        functions[0].Name.Should().Be(cut);
        functions[0].FullName.Should().Be("Shop::" + cut);
        functions[0].Signature.Should().Be($"int {cut}(int n)");
        functions[1].Callers.Should().Equal(cut);
        functions[1].Callees.Should().Equal(cut);
        var cutInCode = Regex.Replace(cut, "[^A-Za-z0-9_:<>]", "_");
        var shownCode = functions[1].Pseudocode!;
        shownCode.Should().Contain($"int {cutInCode}(int n)").And.Contain($"; {cutInCode}(n);").And.Contain(text, "a text of the program stays");
        shownCode.Replace(text, string.Empty, StringComparison.Ordinal).Should().NotContain("someone");
    }

    [Theory]
    [InlineData("int apply<(lambda_at_C:_Work_someone_orders_cpp:7:42)>(int n)", "int apply<(lambda_at_path:7:42)>(int n)")]
    [InlineData("int apply<(lambda_at__home_someone_orders_cpp:7:42)>(int n)", "int apply<(lambda_at_path:7:42)>(int n)")]
    [InlineData("int apply<(lambda_at_C:_Work_some_(old)_one&two,_orders_cpp:7:42)>(int n)", "int apply<(lambda_at_path:7:42)>(int n)")]
    public void Path_in_code_goes_when_no_name_tells_where_its_file_name_starts(string code, string expected) =>
        CutCode(code).Should().Be(expected);

    [Theory]
    [InlineData("/* lambda at rest; ratio a/b, c/d */")]
    [InlineData("x = total_at_noon / 2; y = lambda_at_noon; /* look at a/b */")]
    [InlineData("lambda_at__init(n); lambda_at__init = 1;")]
    [InlineData("n = m ? lambda_at__init : 1:2;")]
    [InlineData("x = lambda_at / total / 2;")]
    [InlineData("x = (lambda_at / (y + 1));")]
    [InlineData("x = lambda_at /2;")]
    [InlineData("x = unnamed_struct_at / total / 2;")]
    [InlineData("x = (unnamed_struct_at / (y + 1));")]
    [InlineData("x = unnamed_struct_at /2;")]
    [InlineData("x = lambda_at_ / total;")]
    [InlineData("x = lambda_at\n    / total;")]
    [InlineData("x = 1; // lambda at /2 speed")]
    [InlineData("/* lambda at /2 speed */")]
    [InlineData("puts(\"see lambda_at__home_notes_cpp:1:2 and\n/* ... truncated */")]
    [InlineData("puts(\"see lambda at /home/someone/notes.cpp:1:2 and\n/* ... truncated */")]
    public void Code_without_a_path_in_a_name_stays(string code) => CutCode(code).Should().Be(code);

    [Theory]
    [InlineData("Shop::lambda_at_home::operator/")]
    [InlineData("lambda_at_home::operator/=")]
    [InlineData("lambda_at__init")]
    [InlineData("apply<(lambda_at_orders.cpp:7:42)>::operator/")]
    public void Name_without_a_folder_stays(string name)
    {
        var function = GhidraExportParser.Parse(JsonSerializer.Serialize(new { functions = new[] { new { name, callers = new[] { name } } } })).Functions[0];

        function.Name.Should().Be(name);
        function.Callers.Should().Equal(name);
    }

    [Theory]
    [InlineData(@"C:\Users\someone\shopfill\", true)]
    [InlineData(@"C:\Users\someone\shopfill\", false)]
    [InlineData("C:/Users/someone/shopfill/", false)]
    [InlineData("C://Users/someone/shopfill/", false)]
    [InlineData(@"\\server\someone\shopfill\", false)]
    [InlineData("//server/someone/shopfill/", false)]
    [InlineData("/home/someone/shopfill/", true)]
    [InlineData("/home/someone/shopfill/", false)]
    [InlineData(@"C:\Users\someone\O'Neil\", true)]
    [InlineData(@"C:\Users\someone\O'Neil\", false)]
    [InlineData("/home/someone/O'N/", false)]
    public void Path_that_the_decompiler_leaves_as_it_is_in_the_class_of_a_function_is_cut(string folder, bool known)
    {
        // Ghidra changes the characters of the function's own name only.
        string Class(string path) => $"Pair<`lambda_at_{path}deep.cpp:10:11',`lambda_at_{path}deep.cpp:10:55'>";
        string Code(string path) => $"\r\nint __thiscall\r\n{Class(path)}::run\r\n          ({Class(path)} *this,char c)\r\n{{\r\n  if ((c == '\\'') || (c == '\"')) return {Class(path)}::run(this,'a');\r\n  puts(\"/home/x\"); // {Class(path)}\r\n}}\r\n";

        var function = GhidraExportParser.Parse(JsonSerializer.Serialize(new { functions = new[] { new { name = "run", fullName = known ? Class(folder) + "::run" : "run", pseudocode = Code(folder) } } })).Functions[0];

        function.FullName.Should().Be(known ? Class(string.Empty) + "::run" : null);
        function.Pseudocode.Should().Be(Code(string.Empty));
    }

    [Theory]
    [InlineData("/home/some")]
    [InlineData("//server/some")]
    [InlineData("C:/Users/some...$1f2e3d$")]
    [InlineData(@"C:\Users\some")]
    [InlineData(@"\\server\some")]
    [InlineData("C:/Users/someone/orders.cpp:7")]
    public void Path_that_lost_its_line_with_the_end_of_a_long_name_goes(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var (name, cut) = ("apply<(lambda_at_orders.cpp:1:2),(lambda_at_" + path, "apply<(lambda_at_orders.cpp:1:2),(lambda_at_path");
        var inCode = Regex.Replace(name, "[^A-Za-z0-9_:<>(),]", "_");

        var function = GhidraExportParser.Parse(JsonSerializer.Serialize(new
        {
            functions = new[] { new { name, signature = $"int {name}(Box<int> * box)", callees = new[] { name }, pseudocode = $"int {inCode}(Box<int> *box)\n{{\n  {inCode}\n    (box);\n}}" } },
        })).Functions[0];

        function.Name.Should().Be(cut);
        function.Signature.Should().Be($"int {cut}(Box<int> * box)");
        function.Callees.Should().Equal(cut);
        function.Pseudocode.Should().NotContain("some").And.Contain("lambda_at_path(Box<int> *box)").And.Contain("lambda_at_path\n    (box);");
    }

    [Fact]
    public void Every_path_in_a_name_is_cut()
    {
        const string name = "apply<(lambda_at_/home/someone/orders.cpp:7:42),(lambda_at_/home/someone/stock.cpp:1:2)>::operator/";

        GhidraExportParser.Parse(JsonSerializer.Serialize(new { functions = new[] { new { name } } })).Functions[0].Name
            .Should().Be("apply<(lambda_at_orders.cpp:7:42),(lambda_at_stock.cpp:1:2)>::operator/");
    }

    [Theory]
    [InlineData("")]
    [InlineData(":1:2")]
    public void Names_that_repeat_the_mark_take_linear_time(string end) => LinearTime.Check(
        count => Export(count, i => string.Create(CultureInfo.InvariantCulture, $"f_{Repeat("lambda_at_", 190)}/a{i}{end}"), _ => $"/* {Repeat("lambda at ", 500)} */ {Repeat("lambda_at_", 1000)}"),
        64, json => GhidraExportParser.Parse(json));

    [Fact]
    public void Many_ordinary_paths_take_linear_time() => LinearTime.Check(
        count => Export(count, i => string.Create(CultureInfo.InvariantCulture, $"apply<(lambda_at_/home/someone/shopfill/orders{i}.cpp:7:42)>"),
            i => string.Create(CultureInfo.InvariantCulture, $"apply<(lambda_at__home_someone_shopfill_orders{i}_cpp:7:42)>(n);")),
        16_000, json => GhidraExportParser.Parse(json));

    private static string Export(int count, Func<int, string> name, Func<int, string> code) =>
        JsonSerializer.Serialize(new { functions = Enumerable.Range(0, count).Select(i => new { name = name(i), pseudocode = code(i) }) });

    private static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    private static string? CutCode(string code) =>
        GhidraExportParser.Parse(JsonSerializer.Serialize(new { functions = new[] { new { name = "f", pseudocode = code } } })).Functions[0].Pseudocode;

    [Fact]
    public void Old_export_without_the_new_fields_still_parses()
    {
        var export = GhidraExportParser.Parse(Sample);

        export.DebugFileLoaded.Should().BeFalse();
        export.Starts.Should().BeEquivalentTo([0x101000UL, 0x101100UL], "without a list, the stored functions are all there is");
        export.Functions.Should().OnlyContain(f => f.FullName == null && !f.IsGeneratedName && f.Origin == CodeOrigin.Unknown && f.SourceFile == null);
        export.Functions[1].Status.Should().Be("failed");
    }

    [Fact]
    public void Knowledge_written_before_loads_with_Origin_Unknown()
    {
        const string stored = """{"path":"native/binaries/a.exe","sha256":"abc","format":"pe","functions":[{"name":"FUN_1","entryAddress":"0x1000","isThunk":false}]}""";

        var binary = JsonSerializer.Deserialize<NativeBinaryInfo>(stored, NativeBinaryAnalyzer.JsonOptions)!;

        var function = binary.Functions.Should().ContainSingle().Subject;
        function.Origin.Should().Be(CodeOrigin.Unknown);
        function.IsGeneratedName.Should().BeFalse();
        (function.FullName ?? function.Signature ?? function.SourceFile).Should().BeNull();
    }
}
