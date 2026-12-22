using System.Text.Json;
using FluentAssertions;
using Iaet.Schema;

namespace Iaet.Schema.Tests;

public class JsonSchemaInferrerTests
{
    [Fact]
    public async Task InferAsync_MultipleBodies_ProducesAllOutputs()
    {
        var inferrer = new JsonSchemaInferrer();
        var bodies = new[]
        {
            """{"name":"Alice","age":30}""",
            """{"name":"Bob","age":25}""",
        };

        var result = await inferrer.InferAsync(bodies);

        result.JsonSchema.Should().Contain("\"$schema\"");
        result.JsonSchema.Should().Contain("\"properties\"");
        result.CSharpRecord.Should().Contain("public sealed record InferredResponse");
        result.OpenApiFragment.Should().Contain("type: object");
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task InferAsync_TypeConflict_ReportsWarning()
    {
        var inferrer = new JsonSchemaInferrer();
        var bodies = new[]
        {
            """{"value":"hello"}""",
            """{"value":42}""",
        };

        var result = await inferrer.InferAsync(bodies);

        result.Warnings.Should().ContainSingle()
            .Which.Should().Contain("value");
    }

    [Fact]
    public async Task InferAsync_EmptyInput_ReturnsEmptySchema()
    {
        var inferrer = new JsonSchemaInferrer();
        var bodies = Array.Empty<string>();

        var result = await inferrer.InferAsync(bodies);

        result.JsonSchema.Should().Be("{}");
        result.CSharpRecord.Should().BeEmpty();
        result.OpenApiFragment.Should().BeEmpty();
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task InferAsync_AllNonJsonBodies_ReturnsWarning()
    {
        var inferrer = new JsonSchemaInferrer();
        var bodies = new[]
        {
            "<html>Not JSON</html>",
            "for(;;);{\"key\":1}",
        };

        var result = await inferrer.InferAsync(bodies);

        result.JsonSchema.Should().Be("{}");
        result.CSharpRecord.Should().BeEmpty();
        result.OpenApiFragment.Should().BeEmpty();
        result.Warnings.Should().ContainSingle()
            .Which.Should().Contain("non-parseable");
    }

    [Fact]
    public async Task InferAsync_MixedJsonAndNonJson_InfersFromValidBodiesOnly()
    {
        var inferrer = new JsonSchemaInferrer();
        var bodies = new[]
        {
            "<html>Not JSON</html>",
            """{"name":"Alice","age":30}""",
        };

        var result = await inferrer.InferAsync(bodies);

        result.JsonSchema.Should().Contain("\"name\"");
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task InferAsync_ListOfObjects_InfersArrayOfThatObject()
    {
        var result = await new JsonSchemaInferrer().InferAsync(
            ["""[{"sku":"A","qty":1},{"sku":"B","qty":null,"note":"x"}]""", "[]"]);

        using var schema = JsonDocument.Parse(result.JsonSchema);
        schema.RootElement.GetProperty("type").GetString().Should().Be("array");
        var properties = schema.RootElement.GetProperty("items").GetProperty("properties");
        properties.GetProperty("sku").GetProperty("type").GetString().Should().Be("string");
        properties.GetProperty("qty").GetProperty("type").EnumerateArray().Select(t => t.GetString())
            .Should().Equal("number", "null");
        result.JsonSchema.Should().NotContain("minItems").And.NotContain("maxItems");

        result.CSharpRecord.Should().Contain("IReadOnlyList<InferredResponseItem>");
        result.CSharpRecord.Should().Contain("record InferredResponseItem(string Sku, double? Qty, string? Note);");
        result.OpenApiFragment.Should().StartWith("type: array").And.Contain("    sku:");
        result.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""["a","b","c"]""", "string", "IReadOnlyList<string>")]
    [InlineData("""["a",null]""", "string", "IReadOnlyList<string?>")]
    [InlineData("[1,2.5]", "number", "IReadOnlyList<double>")]
    [InlineData("[true,false]", "boolean", "IReadOnlyList<bool>")]
    [InlineData("[[1,2],[3,4]]", "array", "IReadOnlyList<IReadOnlyList<double>>")]
    public async Task InferAsync_ListOfScalars_InfersArrayOfThatType(string body, string itemType, string csharp)
    {
        var result = await new JsonSchemaInferrer().InferAsync([body]);

        using var schema = JsonDocument.Parse(result.JsonSchema);
        schema.RootElement.GetProperty("items").GetProperty("type").ToString().Should().Contain(itemType);
        result.CSharpRecord.Should().Contain(csharp).And.NotContain("record");
    }

    [Fact]
    public async Task InferAsync_OnlyEmptyLists_MakesNoClaimAboutItems()
    {
        var result = await new JsonSchemaInferrer().InferAsync(["[]"]);

        using var schema = JsonDocument.Parse(result.JsonSchema);
        schema.RootElement.GetProperty("type").GetString().Should().Be("array");
        schema.RootElement.TryGetProperty("items", out _).Should().BeFalse();
    }

    [Fact]
    public async Task InferAsync_ListItemTypeConflict_ReportsWarning()
    {
        var result = await new JsonSchemaInferrer().InferAsync(["""[{"v":1},{"v":"x"}]"""]);

        result.Warnings.Should().ContainSingle().Which.Should().Contain("'v'");
    }

    [Theory]
    [InlineData("""["id-1",1767225600000,true,null]""")]
    [InlineData("""[[["user-1",42],["user-2",43]],null,"token"]""")]
    [InlineData("""[null,"set"]""")]
    [InlineData("""[[null,"cursor"]]""")]
    [InlineData("""[[["+15550100",1],["+15550101",2]]]""")]
    public async Task InferAsync_PositionalArray_StaysProtojsonWithValidSchema(string body)
    {
        var result = await new JsonSchemaInferrer().InferAsync([body]);

        result.Warnings.Should().ContainSingle().Which.Should().Contain("protojson");
        using var schema = JsonDocument.Parse(result.JsonSchema);
        schema.RootElement.GetProperty("items").GetProperty("anyOf").GetArrayLength().Should().BePositive();
        result.CSharpRecord.Should().Contain("record InferredResponse(");
    }

    [Fact]
    public async Task InferAsync_PositionalSamplesOfDifferentLength_BoundsAndTypesCoverAllSamples()
    {
        var result = await new JsonSchemaInferrer().InferAsync(["""["a",1]""", """["b","x",true]"""]);

        using var schema = JsonDocument.Parse(result.JsonSchema);
        schema.RootElement.GetProperty("minItems").GetInt32().Should().Be(2);
        schema.RootElement.GetProperty("maxItems").GetInt32().Should().Be(3);
        schema.RootElement.GetProperty("items").GetProperty("anyOf").EnumerateArray()
            .Select(t => t.GetProperty("type").GetString()).Should().Equal("boolean", "integer", "null", "string");
    }

    [Fact]
    public async Task InferAsync_PositionalSampleWithLineBreak_KeepsItInsideTheComment()
    {
        var result = await new JsonSchemaInferrer().InferAsync(["""["https://example.com/\r\nint injected;",1]"""]);

        result.CSharpRecord.Split('\n').Should().NotContain(l => l.StartsWith("int injected", StringComparison.Ordinal));
    }
}
