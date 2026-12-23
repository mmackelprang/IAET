using FluentAssertions;
using Prybar.Schema;

namespace Prybar.Schema.Tests;

public class CSharpRecordGeneratorTests
{
    [Fact]
    public void Generate_BasicObject_ProducesRecord()
    {
        var map = JsonTypeMap.Analyze("""{"name":"Alice","age":30,"active":true}""");

        var code = CSharpRecordGenerator.Generate(map, "MyResponse");

        code.Should().Contain("public sealed record MyResponse");
        code.Should().Contain("string Name");
        code.Should().Contain("double Age");
        code.Should().Contain("bool Active");
    }

    [Fact]
    public void Generate_NullableField_AppendsQuestionMark()
    {
        var map = TypeMerger.Merge(new[]
        {
            JsonTypeMap.Analyze("""{"email":"a@b.com"}"""),
            JsonTypeMap.Analyze("""{"email":null}"""),
        }).MergedMap;

        var code = CSharpRecordGenerator.Generate(map, "MyResponse");

        code.Should().Contain("string? Email");
    }

    [Fact]
    public void Generate_NestedObjectAndPascalCase_ProducesNestedRecord()
    {
        var map = JsonTypeMap.Analyze("""{"user_name":"Alice","address":{"zip_code":"12345"}}""");

        var code = CSharpRecordGenerator.Generate(map, "MyResponse");

        code.Should().Contain("string UserName");
        code.Should().Contain("AddressType Address");
        code.Should().Contain("public sealed record AddressType");
        code.Should().Contain("string ZipCode");
    }

    [Fact]
    public void Generate_RepeatedNestedNames_GetsUniqueTypes()
    {
        var map = JsonTypeMap.Analyze("""{"meta":{"a":1},"child":{"meta":{"b":2}}}""");

        var code = CSharpRecordGenerator.Generate(map, "MyResponse");

        code.Should().Contain("record MetaType(double A)").And.Contain("record MetaType2(double B)");
        code.Should().Contain("record ChildType(MetaType2 Meta)");
    }

    [Fact]
    public void Generate_NamesCSharpDoesNotAllow_BecomeValidUniqueIdentifiers()
    {
        var map = JsonTypeMap.Analyze(
            """{"@type":"a","1st":"b","user_id":1,"userId":2,"to_string":"c","MyResponse":"d","%":"e"}""");

        var code = CSharpRecordGenerator.Generate(map, "MyResponse");

        code.Trim().Should().Be(
            "public sealed record MyResponse(string Type, string _1st, double UserId, double UserId2, "
            + "string ToStringValue, string MyResponse2, string Field);");
    }

    [Fact]
    public void Generate_NestedAndNullableArrayItems_KeepTheirTypes()
    {
        var map = JsonTypeMap.Analyze("""{"grid":[[1,2],[3]],"names":["a",null],"none":[]}""");

        var code = CSharpRecordGenerator.Generate(map, "MyResponse");

        code.Should().Contain("IReadOnlyList<IReadOnlyList<double>> Grid");
        code.Should().Contain("IReadOnlyList<string?> Names");
        code.Should().Contain("IReadOnlyList<object> None");
    }
}
