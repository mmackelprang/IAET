using FluentAssertions;
using Prybar.Export.Tests;
using Prybar.JsAnalysis;

namespace Prybar.JsAnalysis.Tests;

public sealed class FetchCallExtractorTests
{
    [Fact]
    public void Extract_finds_fetch_calls_with_method()
    {
        var js = """
            fetch("/api/users", { method: "POST", body: JSON.stringify(data) });
            fetch("/api/sessions", { method: "DELETE" });
            """;

        var calls = FetchCallExtractor.Extract(js, "app.js");

        calls.Should().Contain(u => u.Url == "/api/users" && u.HttpMethod == "POST");
        calls.Should().Contain(u => u.Url == "/api/sessions" && u.HttpMethod == "DELETE");
    }

    [Fact]
    public void Extract_defaults_to_GET_when_no_method()
    {
        var js = """fetch("/api/data")""";

        var calls = FetchCallExtractor.Extract(js, "app.js");

        calls.Should().Contain(u => u.Url == "/api/data" && u.HttpMethod == "GET");
    }

    [Fact]
    public void Calls_in_one_minified_line_keep_their_own_method()
    {
        var calls = FetchCallExtractor.Extract("""fetch("/a/1");fetch("/a/2",{method:"POST"}),fetch("/a/3",{headers:h,method:"DELETE"})""", "app.js");

        calls.Select(c => c.HttpMethod + " " + c.Url).Should().Equal("GET /a/1", "POST /a/2", "DELETE /a/3");
    }

    [Theory]
    [InlineData("fetch(\"/a/1\",{method:\"POST\"});")]
    [InlineData("x(\"https://a.test/b\");")]
    [InlineData("fetch(")]
    [InlineData("fetch(\"/a")]
    public void Time_grows_with_the_length_of_a_minified_line(string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        LinearTime.Check(part, text => FetchCallExtractor.Extract(text, "a.js"));
        LinearTime.Check(part, text => UrlExtractor.Extract(text, "a.js"));
        LinearTime.Check(part, text => WebSocketUrlExtractor.Extract(text, "a.js"));
    }

    [Fact]
    public void Extract_finds_xhr_open_calls()
    {
        var js = """xhr.open("PUT", "/api/users/123")""";

        var calls = FetchCallExtractor.Extract(js, "app.js");

        calls.Should().Contain(u => u.Url == "/api/users/123" && u.HttpMethod == "PUT");
    }

    [Fact]
    public void Extract_handles_empty_input()
    {
        FetchCallExtractor.Extract("", "x.js").Should().BeEmpty();
    }
}
