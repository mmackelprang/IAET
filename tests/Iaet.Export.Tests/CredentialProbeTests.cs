#pragma warning disable CA5394 // Random gives the same test data in every run.

using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Iaet.Core.Models;
using Iaet.Core.Utilities;
using Iaet.Tests.Probes;

namespace Iaet.Export.Tests;

public sealed class CredentialProbeTests
{
    public static TheoryData<int, string> Probes
    {
        get
        {
            var data = new TheoryData<int, string>();
            for (var i = 0; i < CredentialProbes.All.Count; i++)
                data.Add(i, CredentialProbes.All[i].Place);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Probes))]
    public void A_credential_is_hidden(int index, string place)
    {
        var (_, secret, request) = CredentialProbes.All[index];

        var redacted = new TrafficRedactor().WithSecretsOf([request], []).Redact(request);

        string[] parts = [redacted.Url, redacted.RequestBody ?? "", redacted.ResponseBody ?? "", .. redacted.RequestHeaders.Values, .. redacted.ResponseHeaders.Values];
        string.Join('\n', parts).Should().NotContain(secret, because: place).And.MatchRegex("REDACTED|:0}|= 0;|/0{6,}", because: "the place still shows that there is a value");
    }

    [Theory]
    // Ordinary cookies are not looked for elsewhere
    [InlineData("/home", """{"build":"release-2024.12.1","created":"2025-01-01T00:00:00Z","device":"3f2504e0-4f89-41d3-9a0c-0305e82c3301"}""")]
    [InlineData("/products/1234/reviews", """{"photo":"photo-2024.jpg","next":"https://api2.shop.test/items/7"}""")]
    // Words in other words
    [InlineData("/hockey/nhl-2024-season-schedule", """{"secretary":"Jane","compass":"N","hockey":"x1"}""")]
    [InlineData("/keyboards/logitech-mx-keys-2024", """{"tokenSymbol":"ETH","tokenDecimals":18,"boarding_pass":"yes"}""")]
    [InlineData("/wiki/List_of_Marvel_Cinematic_Universe_films_2008_2024", """{"pin":{"lat":51.5,"lng":-0.12},"pass":12,"fail":3}""")]
    [InlineData("/keys/3f2504e0-4f89-41d3-9a0c-0305e82c3301", """{"assertions":[{"id":5,"text":"ok"}],"session":"spring-2025"}""")]
    [InlineData("/z1?page_token=CAUQAA12&state=ACTIVE&key=home", """{"tokens":512,"max_tokens":100,"state":"ACTIVE","etag":"abc123"}""")]
    [InlineData("/z2", """[["name","value"],["token","id"]]""")]
    [InlineData("/z3", "<html><body><label for=\"password\">Password</label><a name=\"token\">Tokens</a><p>a &lt; b &amp; c</p></body></html>")]
    [InlineData("/z4", "const a = getToken(b); if (password === c) { token: e.token }")]
    [InlineData("/z5", "id: 7\nevent: message\ndata: {\"a\": 1}\n\ndata: [DONE]\n\n")]
    public void Ordinary_content_survives(string path, string response)
    {
        var request = CredentialProbes.All[0].Request with
        {
            Url = "https://api.shop.test" + path,
            RequestHeaders = new() { ["Cookie"] = "last_page=/products/1234; build=release-2024.12.1; seen=2025-01-01T00:00:00Z; origin=https://api.shop.test:443; ref=https://api2.shop.test; key=photo-2024.jpg; device=3f2504e0-4f89-41d3-9a0c-0305e82c3301" },
            ResponseHeaders = [],
            ResponseBody = response,
        };

        var redacted = new TrafficRedactor([new("BASE", "https://api.shop.test")]).WithSecretsOf([request], []).Redact(request);

        redacted.Url.Should().Be(request.Url);
        redacted.ResponseBody.Should().Be(response);
    }

    [Fact]
    public void Endpoints_that_differ_in_an_ordinary_part_stay_apart()
    {
        string[] paths = ["/hockey/nhl-2024-season-schedule", "/hockey/ahl-2024-season-schedule", "/wiki/List_of_Marvel_Cinematic_Universe_films_2008_2024", "/wiki/Timeline_of_World_War_II_battles_1939_1945"];
        var requests = paths.Select(p => CredentialProbes.All[0].Request with { Url = "https://x.test" + p }).ToList();
        var groups = paths.Select(p => new EndpointGroup(EndpointSignature.FromRequest("GET", p), 1, default, default));

        new TrafficRedactor().RedactEndpoints(groups, requests).Select(e => e.Signature).Should().Equal(paths.Select(p => "GET " + p));
    }

    [Theory]
    [InlineData("json", """{"type":"json","n":"json"}""", """{"type":"[REDACTED:PW]","n":"[REDACTED:PW]"}""")]
    [InlineData("user", """{"username":"superuser","who":"the user"}""", """{"username":"superuser","who":"the [REDACTED:PW]"}""")]
    [InlineData("1234", """{"id":512345,"n":1234}""", """{"id":512345,"n":0}""")]
    public void A_short_stored_value_is_hidden_only_as_a_whole_word(string stored, string body, string expected) =>
        new TrafficRedactor([new("PW", stored)]).RedactBody(body).Should().Be(expected);

    [Fact]
    public void Names_and_types_keep_common_words_and_get_a_mark_without_brackets()
    {
        var redactor = new TrafficRedactor([new("A", "string"), new("B", "fakeStoredName99")]);
        var schema = new SchemaResult("""{"user":{"type":"string"},"fakeStoredName99":{"type":"string"}}""", "record R(string User)", "fakeStoredName99:\n  type: string", []);

        var redacted = redactor.Redact(schema);

        redacted.JsonSchema.Should().Be("""{"user":{"type":"string"},"REDACTED_SECRET":{"type":"string"}}""");
        redacted.CSharpRecord.Should().Be("record R(string User)");
        redacted.OpenApiFragment.Should().Be("REDACTED_SECRET:\n  type: string");
    }

    [Fact]
    public void Short_values_in_base64_are_not_looked_for_but_html_escapes_are()
    {
        var redactor = new TrafficRedactor([new("PW", "fake'quote!9")]);

        redactor.RedactBody("""{"a":"fake&#x27;quote!9 fake%27quote%219 fake\\u0027quote!9"}""").Should().Be("""{"a":"[REDACTED:PW] [REDACTED:PW] [REDACTED:PW]"}""");
    }

    [Fact]
    public void Known_values_are_found_like_a_simple_search_finds_them()
    {
        var random = new Random(7);
        string Next(int length) => new([.. Enumerable.Range(0, length).Select(_ => "ab"[random.Next(2)])]);
        for (var round = 0; round < 300; round++)
        {
            var values = Enumerable.Range(0, random.Next(1, 12)).Select(_ => "x1" + Next(random.Next(10, 16))).Distinct().ToList();
            var text = string.Concat(Enumerable.Range(0, 20).Select(_ => "x1" + Next(random.Next(8, 18))));

            var expected = "";
            for (var i = 0; i < text.Length;)
            {
                var longest = values.Where(v => string.CompareOrdinal(text, i, v, 0, v.Length) == 0).MaxBy(v => v.Length);
                expected += longest is null ? text[i] : "#";
                i += longest?.Length ?? 1;
            }

            new KnownSecrets([], values).Replace(text, _ => "#").Should().Be(expected);
        }
    }

    [Theory]
    [InlineData("urls")]
    [InlineData("url")]
    [InlineData("mixed")]
    [InlineData("strings")]
    [InlineData("markup")]
    public void Nested_documents_are_bounded_in_depth_and_time(string kind)
    {
        var redactor = new TrafficRedactor();
        var urls = string.Concat(Enumerable.Repeat("https://x.test/?u=", 20_000)) + "token=fakeDeep1";
        var text = kind switch
        {
            "urls" => "see " + urls,
            "url" => urls,
            "mixed" or "strings" => """{"token":"fakeDeep2"}""",
            _ => "<a b='" + string.Concat(Enumerable.Repeat("<a b=\"", 100_000)) + "token=fakeDeep4",
        };
        for (var i = 0; i < 9 && kind == "mixed"; i++)
            text = """{"a":"http://x.test/?u=""" + Uri.EscapeDataString(text) + "\"} z";
        for (var i = 0; i < 12 && kind == "strings"; i++)
            text = JsonSerializer.Serialize(new { a = "x " + text, b = text.Length });
        var watch = Stopwatch.StartNew();

        redactor.RedactBody(text).Should().NotContain("fakeDeep").And.Contain("REDACTED");

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
    }

    [Theory]
    [InlineData("<")]
    [InlineData("<a ")]
    [InlineData("<a b='")]
    [InlineData("<!--")]
    [InlineData("<![CDATA[")]
    [InlineData("<script>")]
    [InlineData("<password>")]
    [InlineData("&amp;")]
    [InlineData("%25")]
    [InlineData("\\\"")]
    [InlineData("|a ")]
    [InlineData("| token |")]
    [InlineData("'a','")]
    [InlineData("data: {\n")]
    [InlineData("--b\nContent-A: b\n\n")]
    [InlineData("GET / HTTP/1.1\n")]
    [InlineData("{\"name\":\"token\",\"value\":\"a\"}")]
    [InlineData("[\"a\",")]
    [InlineData("a;b=")]
    [InlineData("password: ")]
    [InlineData("password is ")]
    [InlineData("aB1")]
    [InlineData("`a=`")]
    [InlineData("https://a/[REDACTED")]
    public void Repeated_parts_take_linear_time(string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        var text = string.Concat(Enumerable.Repeat(part, 200_000 / part.Length));
        var redactor = new TrafficRedactor([new("A", "aB1aB1aB1aB1aB1aB1x"), new("B", "password: x")]);
        var watch = Stopwatch.StartNew();

        redactor.RedactBody(text);
        redactor.RedactBody("<a b=\"" + text + "\">", "text/html");

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public void Many_long_secrets_need_little_memory()
    {
        var random = new Random(1);
        string Token() => new([.. Enumerable.Range(0, 1500).Select(_ => "abcdefABCDEF0123456789"[random.Next(22)])]);
        var requests = Enumerable.Range(0, 3000).Select(i => CredentialProbes.All[0].Request with
        {
            ResponseHeaders = new() { ["Set-Cookie"] = $"A={Token()}; Path=/" },
            ResponseBody = $$"""{"id":{{i}}}""",
        }).ToList();
        var before = GC.GetTotalMemory(forceFullCollection: true);

        var redactor = new TrafficRedactor().WithSecretsOf(requests, []);
        redactor.Redact(requests[0]).ResponseHeaders["Set-Cookie"].Should().Be("<REDACTED>");

        (GC.GetTotalMemory(forceFullCollection: true) - before).Should().BeLessThan(100_000_000);
        GC.KeepAlive(redactor);
    }
}
