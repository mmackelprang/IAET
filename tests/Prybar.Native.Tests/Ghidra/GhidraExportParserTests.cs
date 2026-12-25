using System.Text.Json;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Native.Ghidra;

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
            { "name": "Total", "fullName": "Shop::Order::Total", "nameSource": "IMPORTED", "entry": "0x00401000", "sourcePath": "/c:/work/shopfill/orders.cpp", "functionId": false,
              "signature": "int Total(Order * this, int count)", "pseudocode": "int Total() {}" },
            { "name": "FUN_00401100", "fullName": "FUN_00401100", "nameSource": "DEFAULT", "entry": "0x00401100", "sourcePath": null, "functionId": false,
              "signature": "undefined FUN_00401100(void)", "pseudocode": null, "decompileError": "" },
            { "name": "_strlen", "fullName": "_strlen", "nameSource": "ANALYSIS", "entry": "0x00401200", "sourcePath": null, "functionId": true, "signature": "" },
            { "name": "FUN_shop", "fullName": "FUN_shop", "nameSource": "IMPORTED", "entry": "0x00401300", "sourcePath": "C:\\Work\\ShopFill\\Names.cpp", "functionId": false }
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
