using FluentAssertions;
using Prybar.JsAnalysis;
using Prybar.Tests.Probes;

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
    [InlineData("""fetch("/a/1"),axios({method:"POST"})""", "GET /a/1")]
    [InlineData("""fetch("/a/1",t)""", " /a/1")]
    [InlineData("""fetch("/a/1",{...t})""", " /a/1")]
    [InlineData("""fetch("/a/1",{method:t})""", " /a/1")]
    [InlineData("""fetch("/a/1",{method})""", " /a/1")]
    [InlineData("""fetch("/a/1",{method:"POST"}.x)""", " /a/1")]
    [InlineData("""fetch("/a/1",{method:"SING"})""", " /a/1")]
    [InlineData("""fetch("/a/1",{headers:{method:"PUT"},body:"} method:'PUT'"})""", "GET /a/1")]
    [InlineData("""fetch("/a/1",{headers:h({a:1}),"method":'delete'})""", "DELETE /a/1")]
    [InlineData("fetch(\"/a/1\", {\n  // method: \"PUT\"\n  method: \"POST\",\n})", "POST /a/1")]
    [InlineData("""fetch("/a/"+id+"/b",{method:"PUT"})""", "PUT /a/{…}/b")]
    [InlineData("""fetch("/a/"+(b+"/no")+c+'/d?e='+f(1,2),{method:"PUT"})""", "PUT /a/{…}/d?e={…}")]
    [InlineData("""fetch("/a/"+"b\"c"+`/${d}`)""", "GET /a/{…}")]
    [InlineData("""fetch("/a/".concat(b),{method:"PUT"})""", "PUT /a/{…end-not-read}")]
    [InlineData("""fetch("/a/"+b""", " /a/{…}{…end-not-read}")]
    [InlineData("""window.fetch("/a/1")""", "GET /a/1")]
    [InlineData("""prefetch("/a/1");store.fetch("/a/2")""", null)]
    [InlineData("""indexedDB.open("a","/b/c")""", null)]
    [InlineData("""x.open("post","/b/"+c)""", "POST /b/{…}")]
    public void The_method_comes_from_the_call_itself_or_is_unknown(string js, string? expected) =>
        FetchCallExtractor.Extract(js, "a.js").Select(c => $"{c.HttpMethod} {c.Url}").Should().Equal(expected is null ? [] : [expected]);

    [Fact]
    public void Context_is_not_cut_inside_a_credential()
    {
        const string Key = "AKIAIOSFODNN7EXAMPLE";
        for (var before = 60; before < 120; before++)
            UrlExtractor.Extract($"{new string('x', before)}(\"{Key}\",\"https://a.test/b\")", "a.js").Single().Context.Should().Match(c => c.Contains(Key) || !c.Contains("AKIA"));
    }

    [Theory]
    [InlineData("fetch(\"/a/1\",{a:\"")]
    [InlineData("fetch(\"/a/1\",{a:(")]
    [InlineData("fetch(\"/a/1\"/*")]
    [InlineData("fetch(\"/a/1\",{method:\"POST\"});")]
    [InlineData("x(\"https://a.test/b\");")]
    [InlineData("fetch(")]
    [InlineData("fetch(\"/a")]
    [InlineData("fetch(\"/a\"+")]
    public void Time_grows_with_the_length_of_a_minified_line(string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        LinearTime.Check(part, text => FetchCallExtractor.Extract(text, "a.js"));
        LinearTime.Check(part, text => UrlExtractor.Extract(text, "a.js"));
        LinearTime.Check(part, text => WebSocketUrlExtractor.Extract(text, "a.js"));
    }

    /// <summary>30 MB took 16 seconds, because each call reads the ones inside it.</summary>
    [Fact]
    public void A_script_with_endless_calls_is_read_up_to_a_limit()
    {
        var calls = FetchCallExtractor.Extract(string.Concat(Enumerable.Repeat("fetch(\"/a\"+", FetchCallExtractor.MaxCalls + 5)), "a.js");

        calls.Should().HaveCount(FetchCallExtractor.MaxCalls);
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
