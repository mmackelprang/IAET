using System.Text.Json;
using FluentAssertions;
using Prybar.Schema;

namespace Prybar.Schema.Tests;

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
    [InlineData("""["a",null]""")]
    [InlineData("""["+15550100",null,null,"tok",null,"bob"]""")]
    [InlineData(")]}'\n[\"a\",1,[2]]")]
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
            .Select(t => t.GetProperty("type").GetString()).Should().Equal("boolean", "integer", "string");
    }

    [Fact]
    public async Task InferAsync_PositionalSampleWithLineBreak_KeepsItInsideTheComment()
    {
        var result = await new JsonSchemaInferrer().InferAsync(["""["https://example.com/\r\nint injected;",1]"""]);

        result.CSharpRecord.Split('\n').Should().NotContain(l => l.StartsWith("int injected", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""["+15550100","tok1","Bob"]""", """["+15550101","tok2","Al"]""")]
    [InlineData("""["a","b","c"]""", null)]
    [InlineData("""[["t.1","hi"],["t.2","yo"]]""", null)]
    // Protojson leaves out unset fields at the end, so different lengths prove nothing
    [InlineData("""["a","b","c"]""", """["d"]""")]
    [InlineData("""["+15550100","tok","Bob"]""", """["+15550101","tok2"]""")]
    [InlineData("""["+15550100","tok","Bob","a","b","c","d","e","f"]""", """["+15550101","tok","Al"]""")]
    [InlineData("""[["t.1","hi","x"],["t.2","yo"]]""", """[["t.3","a"]]""")]
    public async Task InferAsync_ArrayThatFitsBothReadings_SaysSo(string first, string? second)
    {
        var result = await new JsonSchemaInferrer().InferAsync(second is null ? [first] : [first, second]);

        result.Warnings.Should().ContainSingle().Which.Should().Contain("list").And.Contain("position");
        result.JsonSchema.Should().NotContain("minItems").And.NotContain("maxItems");
        result.CSharpRecord.Should().Contain("but also fields identified by position").And.NotContain("Deserialize");
    }

    [Theory]
    [InlineData("""["a","b","c"]""", true)]
    [InlineData("[[1,2],[3,4]]", false)]
    public async Task InferAsync_AmbiguousTable_GetsNoAdviceToCompareSamples(string body, bool expected)
    {
        var result = await new JsonSchemaInferrer().InferAsync([body]);

        result.Warnings.Should().ContainSingle().Which.Contains("Compare the samples", StringComparison.Ordinal).Should().Be(expected);
    }

    [Fact]
    public async Task InferAsync_LongArraysOfDifferentLengthAndOneType_AreAListWithoutWarning()
    {
        var result = await new JsonSchemaInferrer().InferAsync(["""["a","b2","c","d","e","f","g","h","i","j"]""", """["d"]"""]);

        result.CSharpRecord.Should().Contain("IReadOnlyList<string>");
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task InferAsync_TableWithMixedColumns_ClaimsNoRowCountAndNoCellType()
    {
        var result = await new JsonSchemaInferrer().InferAsync(["""[[1700000000,"1.5"],[1700000060,"1.6"],[1700000120,"1.7"]]"""]);

        using var schema = JsonDocument.Parse(result.JsonSchema);
        schema.RootElement.TryGetProperty("minItems", out _).Should().BeFalse();
        schema.RootElement.TryGetProperty("maxItems", out _).Should().BeFalse();
        schema.RootElement.GetProperty("items").GetProperty("type").GetString().Should().Be("array");
        schema.RootElement.GetProperty("items").TryGetProperty("items", out _).Should().BeFalse();
        result.Warnings.Should().Contain(w => w.Contains("number, string")).And.Contain(w => w.Contains("position"));
    }

    [Fact]
    public async Task InferAsync_EmptyAndPositionalSamples_DoNotListNullAsObserved()
    {
        var result = await new JsonSchemaInferrer().InferAsync(["[]", """["a",1]"""]);

        using var schema = JsonDocument.Parse(result.JsonSchema);
        schema.RootElement.GetProperty("items").GetProperty("anyOf").EnumerateArray()
            .Select(t => t.GetProperty("type").GetString()).Should().Equal("integer", "string");
    }

    [Fact]
    public async Task InferAsync_PrefixedPositionalBody_QuotesNoCapturedValues()
    {
        const string Body = """["https://example.com/SECRETVALUE",1]""";

        (await new JsonSchemaInferrer().InferAsync([Body])).CSharpRecord.Should().Contain("SECRETVALUE", "the test needs a value that is quoted");
        (await new JsonSchemaInferrer().InferAsync([")]}'\n" + Body])).CSharpRecord.Should().NotContain("SECRETVALUE").And.Contain("record");
    }

    [Theory]
    [InlineData("true", "boolean", "bool")]
    [InlineData("42", "number", "double")]
    [InlineData("\"s\"", "string", "string")]
    [InlineData("null", "null", "object?")]
    public async Task InferAsync_SingleValue_InfersItsType(string body, string type, string csharp)
    {
        var result = await new JsonSchemaInferrer().InferAsync([body]);

        using var schema = JsonDocument.Parse(result.JsonSchema);
        schema.RootElement.GetProperty("type").GetString().Should().Be(type);
        result.OpenApiFragment.Trim().Replace("'", "", StringComparison.Ordinal).Should().Be($"type: {type}");
        result.CSharpRecord.Should().Contain($"as {csharp}.");
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task InferAsync_SingleValuesOfDifferentTypes_ListsThem()
    {
        var result = await new JsonSchemaInferrer().InferAsync(["true", "42"]);

        result.OpenApiFragment.Trim().Should().Be("type: ['boolean', 'number']");
        result.Warnings.Should().ContainSingle().Which.Should().Contain("boolean, number");
    }

    [Theory]
    [InlineData("+15550100")]
    [InlineData("(555) 010-0100")]
    [InlineData("bob@example.com")]
    [InlineData("42")]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("2026-12-20")]
    [InlineData("user_1234567")]
    [InlineData("mailto:bob@example.com")]
    [InlineData("Bob <bob@mail.example.co.uk>")]
    [InlineData("bob@example.com/phone")]
    [InlineData("bob@microsoft.com")]
    [InlineData("bob%40example.com")]
    [InlineData("tel:+15550100")]
    [InlineData("tel:(555) 010-0100")]
    [InlineData("tel:555.010.0100")]
    [InlineData("https://example.com/a?t=x")]
    [InlineData("https://bob:x@example.com/")]
    [InlineData("https://example.com/items/a1Bc2De3FgHiJkLm")]
    [InlineData("https://example.com/items/0f8fad5b-d9cb-469f-a165-70867728950e/x")]
    public async Task InferAsync_KeysThatAreData_BecomeAdditionalProperties(string key)
    {
        var result = await new JsonSchemaInferrer().InferAsync(
            [$$$"""{"contacts":{"{{{key}}}":{"n":"x"}},"next":1}""", """{"contacts":{},"next":2}"""]);

        using var schema = JsonDocument.Parse(result.JsonSchema);
        schema.RootElement.GetProperty("properties").GetProperty("contacts").GetProperty("additionalProperties")
            .GetProperty("properties").GetProperty("n").GetProperty("type").GetString().Should().Be("string");
        result.OpenApiFragment.Should().Contain("    additionalProperties:");
        result.CSharpRecord.Should().Contain("IReadOnlyDictionary<string, ContactsItem> Contacts");
        result.Warnings.Should().ContainSingle().Which.Should().StartWith("1 object key looks like captured data");
        (result.JsonSchema + result.OpenApiFragment + result.CSharpRecord + string.Concat(result.Warnings))
            .Should().NotContain(key + "\"").And.NotContain(key + ":").And.NotContain("example.c").And.NotContain("5550100");
    }

    [Theory]
    [InlineData("""{"m":{"a1Bc2De3FgHiJkLm":1,"x9Yz8Wv7UtSrQpOn":2},"ok":1}""", null)]
    [InlineData("""{"m":{"a1Bc2De3FgHiJkLm":1},"ok":1}""", """{"m":{"x9Yz8Wv7UtSrQpOn":2},"ok":1}""")]
    public async Task InferAsync_SeveralKeysLikeGeneratedIds_AreData(string first, string? second)
    {
        var result = await new JsonSchemaInferrer().InferAsync(second is null ? [first] : [first, second]);

        result.CSharpRecord.Should().Contain("IReadOnlyDictionary<string, double> M, double Ok", "no sample had null");
        result.Warnings.Should().ContainSingle().Which.Should().StartWith("2 object keys look");
    }

    [Fact]
    public async Task InferAsync_GeneratedIdsWithATypeConflict_AreNotInTheWarnings()
    {
        var result = await new JsonSchemaInferrer().InferAsync(
            ["""{"a1Bc2De3FgHiJkLm":1,"x9Yz8Wv7UtSrQpOn":2}""", """{"a1Bc2De3FgHiJkLm":"s"}"""]);

        result.Warnings.Should().HaveCount(2).And.NotContain(w => w.Contains("a1Bc2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"m":{"1001":"a","1002":5}}""", null)]
    [InlineData("""{"m":{"1001":"a"}}""", """{"m":{"1002":5}}""")]
    public async Task InferAsync_DataKeysWithValuesOfDifferentTypes_NameNoType(string first, string? second)
    {
        var result = await new JsonSchemaInferrer().InferAsync(second is null ? [first] : [first, second]);

        using var schema = JsonDocument.Parse(result.JsonSchema);
        schema.RootElement.GetProperty("properties").GetProperty("m").GetProperty("additionalProperties").GetRawText().Should().Be("{}");
        result.OpenApiFragment.ReplaceLineEndings("\n").Should().Contain("    additionalProperties:\n      {}\n");
        result.CSharpRecord.Should().Contain("IReadOnlyDictionary<string, object?> M");
        result.Warnings.Should().Contain(w => w.Contains("'m.*'", StringComparison.Ordinal)).And.Contain(w => w.StartsWith("2 object keys", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InferAsync_DataKeysWithOneTypeAndNull_KeepTheType()
    {
        var result = await new JsonSchemaInferrer().InferAsync(["""{"1001":null,"1002":5}"""]);

        result.CSharpRecord.Should().Contain("IReadOnlyDictionary<string, double?>");
        result.Warnings.Should().ContainSingle();
    }

    [Theory]
    [InlineData("sha256")]
    [InlineData("address_line_2")]
    [InlineData("oauth2ClientId")]
    [InlineData("@type")]
    [InlineData("iso8601DateFormatted")]
    [InlineData("deadline")]
    [InlineData("@odata.context")]
    [InlineData("@odata.nextLink")]
    [InlineData("@odata.type")]
    [InlineData("manager@odata.bind")]
    [InlineData("status@OData.Community.Display.V1.FormattedValue")]
    [InlineData("_owner_value@Microsoft.Dynamics.CRM.lookuplogicalname")]
    [InlineData("@microsoft.graph.downloadUrl")]
    [InlineData("file@microsoft.graph.downloadUrl")]
    [InlineData("h264_1080p_60fps")]
    [InlineData("sha256_v1_base64")]
    [InlineData("a1Bc2De3FgHiJkLm")]
    [InlineData("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name")]
    [InlineData("http://schemas.microsoft.com/identity/claims/objectidentifier")]
    [InlineData("http://schemas.example.org/2009-09-01/name")]
    [InlineData("urn:oid:1.3.6.1.4.1.5923.1.1.1.7")]
    public async Task InferAsync_KeysThatAreNames_StayProperties(string key)
    {
        var result = await new JsonSchemaInferrer().InferAsync([$$"""{"{{key}}":1}"""]);

        using var schema = JsonDocument.Parse(result.JsonSchema);
        schema.RootElement.GetProperty("properties").TryGetProperty(key, out _).Should().BeTrue();
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task InferAsync_SimilarNamesOfSeveralParts_StayProperties()
    {
        var result = await new JsonSchemaInferrer().InferAsync(["""{"h264_1080p_60fps":1,"h265_2160p_30fps":2,"vp9_1440p_60fps_v2":3}"""]);

        result.JsonSchema.Should().Contain("h264_1080p_60fps").And.Contain("h265_2160p_30fps").And.NotContain("additionalProperties");
    }

    [Fact]
    public async Task InferAsync_BodyWithOnlyDataKeys_IsADictionary()
    {
        var result = await new JsonSchemaInferrer().InferAsync(["""{"+15550100":1}""", """{"+15550101":2}"""]);

        result.CSharpRecord.Should().Contain("IReadOnlyDictionary<string, double>").And.NotContain("record").And.NotContain("1555010");
    }
}
