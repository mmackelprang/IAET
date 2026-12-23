using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Iaet.Core.Models;

namespace Iaet.Export.Tests;

/// <summary>Every value here is made up. Those that must disappear contain "fake" or "Fake".</summary>
public sealed class TrafficRedactorTests
{
    private readonly TrafficRedactor _redactor = new();

    [Theory]
    [InlineData("""{"password":"fake"}""", """{"password":"[REDACTED]"}""")]
    [InlineData("""{ "user" : "ann",  "db_password2" : "fake \" quote" }""", """{ "user" : "ann",  "db_password2" : "[REDACTED]" }""")]
    [InlineData("""{"pin":1234,"otp":"001122","mfaRequired":true}""", """{"pin":0,"otp":"[REDACTED]","mfaRequired":true}""")]
    [InlineData("""{"password":null,"token":""}""", """{"password":null,"token":""}""")]
    [InlineData("""{"token":{"value":"fake","type":"jwt","expires":3600}}""", """{"token":{"value":"[REDACTED]","type":"jwt","expires":3600}}""")]
    [InlineData("""{"credentials":{"user":"fake","key":"fake"}}""", """{"credentials":{"user":"[REDACTED]","key":"[REDACTED]"}}""")]
    [InlineData("""{"accessTokens":["fake1","fake2"],"n":[1,2]}""", """{"accessTokens":["[REDACTED]","[REDACTED]"],"n":[1,2]}""")]
    [InlineData("""{"name":"password","value":"fake"}""", """{"name":"password","value":"[REDACTED]"}""")]
    [InlineData("""{"value":"fake","name":"password"}""", """{"value":"[REDACTED]","name":"password"}""")]
    [InlineData("""{"cookies":[{"name":"SID","value":"fake","domain":".x.test"}]}""", """{"cookies":[{"name":"SID","value":"[REDACTED]","domain":".x.test"}]}""")]
    [InlineData("""{"cookies":{"SID":"fake"}}""", """{"cookies":{"SID":"[REDACTED]"}}""")]
    [InlineData("""{"body":"{\"password\":\"fake\"}"}""", """{"body":"{\"password\":\"[REDACTED]\"}"}""")]
    [InlineData("""{"next":"https://x.test/a?access_token=fake&page=2"}""", """{"next":"https://x.test/a?access_token=REDACTED_SECRET&page=2"}""")]
    [InlineData(")]}'\n\n[[\"password=fake\"]]", ")]}'\n\n[[\"password=REDACTED_SECRET\"]]")]
    [InlineData("{\"token\":\"fake\"}\n{\"token\":\"fake\"}\n", "{\"token\":\"[REDACTED]\"}\n{\"token\":\"[REDACTED]\"}\n")]
    [InlineData("42[\"auth\",{\"token\":\"fake\"}]", "42[\"auth\",{\"token\":\"[REDACTED]\"}]")]
    [InlineData("{\"token\":\"fake\"}\u001e", "{\"token\":\"[REDACTED]\"}\u001e")]
    public void Json_keeps_everything_but_the_secret(string body, string expected) =>
        _redactor.RedactBody(body).Should().Be(expected);

    [Theory]
    [InlineData("""{"id":1,"access_token":"fake-cut-of""")]
    [InlineData("""{"id":1,"credentials":{"user":"a","x":"fake","y":""")]
    [InlineData("""{"id":1,"csrf":"fake-1" "session_id":"fake-2"}""")]
    [InlineData("""{"id":1,oops,"otp":"fake-1","session_id":"fake-2"}""")]
    [InlineData("""callback({"csrf":"fake-1","pin":"fake"});""")]
    public void Json_with_a_mistake_is_still_searched(string body) =>
        _redactor.RedactBody(body).Should().NotContain("fake").And.Contain("REDACTED");

    [Theory]
    [InlineData("user=ann&password=fake%21&remember=1", "user=ann&password=REDACTED_SECRET&remember=1")]
    [InlineData("grant_type=authorization_code&code=4%2FfakeFake12&client_id=app", "grant_type=authorization_code&code=REDACTED_SECRET&client_id=app")]
    [InlineData("data=%7B%22password%22%3A%22fake%22%7D", "data=%7B%22password%22%3A%22%5BREDACTED%5D%22%7D")]
    [InlineData("<input type=\"hidden\" name=\"csrf_token\" value=\"fake\"><p>Hi</p>", "<input type=\"hidden\" name=\"csrf_token\" value=\"[REDACTED]\"><p>Hi</p>")]
    [InlineData("<meta content='fake' name='csrf-token'>", "<meta content='[REDACTED]' name='csrf-token'>")]
    [InlineData("--b\r\nContent-Disposition: form-data; name=\"password\"\r\n\r\nfake\r\n--b--", "--b\r\nContent-Disposition: form-data; name=\"password\"\r\n\r\n[REDACTED]\r\n--b--")]
    [InlineData("INVITE sip:a@x.test SIP/2.0\r\nAuthorization: Digest response=\"fake\"\r\nTo: b", "INVITE sip:a@x.test SIP/2.0\r\nAuthorization: [REDACTED]\r\nTo: b")]
    [InlineData("a=ice-pwd:fake1234fake\r\na=mid:0", "a=ice-pwd:[REDACTED]\r\na=mid:0")]
    [InlineData("a=crypto:1 AES_CM_128 inline:fakefakefakefakefakefakefake", "a=crypto:1 AES_CM_128 inline:[REDACTED]")]
    public void Forms_and_text_keep_everything_but_the_secret(string body, string expected) =>
        _redactor.RedactBody(body).Should().Be(expected);

    [Theory]
    [InlineData("https://ann:fake@x.test/a", "https://REDACTED_SECRET@x.test/a")]
    [InlineData("https://x.test/a?api_key=fake&q=1#top", "https://x.test/a?api_key=REDACTED_SECRET&q=1#top")]
    [InlineData("https://x.test/cb#access_token=fake&token_type=bearer", "https://x.test/cb#access_token=REDACTED_SECRET&token_type=bearer")]
    [InlineData("https://x.test/#/open?token=fake", "https://x.test/#/open?token=REDACTED_SECRET")]
    [InlineData("wss://x.test/ws?token=fake", "wss://x.test/ws?token=REDACTED_SECRET")]
    [InlineData("https://x.test/f?X-Amz-Date=20250101T000000Z&X-Amz-Signature=fake0123456789", "https://x.test/f?X-Amz-Date=20250101T000000Z&X-Amz-Signature=REDACTED_SECRET")]
    [InlineData("https://x.test/go?to=https%3A%2F%2Fy.test%2F%3Ftoken%3Dfake", "https://x.test/go?to=https%3A%2F%2Fy.test%2F%3Ftoken%3DREDACTED_SECRET")]
    [InlineData("https://x.test/reset-password/fakefake0123456789xyz/edit", "https://x.test/reset-password/REDACTED_SECRET/edit")]
    [InlineData("https://x.test/verify/0a1b2c3d4e5f0a1b2c3d", "https://x.test/verify/00000000000000000000")]
    [InlineData("/relative?token=fake", "/relative?token=REDACTED_SECRET")]
    [InlineData("not a url", "not a url")]
    public void Urls_keep_everything_but_the_secret(string address, string expected) =>
        _redactor.RedactUrl(address).Should().Be(expected);

    [Theory]
    [InlineData("https://x.test/users/123/files/3f2504e0-4f89-41d3-9a0c-0305e82c3301?page=2&sort=name&code=404&key=home")]
    [InlineData("https://x.test/static/app.4f9aB2c1D3e4F5a6B7c8D9e0F1a2B3c4.js?v=1.2.3")]
    [InlineData("https://x.test/commit/da39a3ee5e6b4b0d3255bfef95601890afd80709")]
    [InlineData("https://x.test/list?page_token=CAUQAA12&cursor=eyIxMjM0NQ&maxTokens=5")]
    public void Harmless_urls_survive(string address) => _redactor.RedactUrl(address).Should().Be(address);

    [Theory]
    [InlineData("""{"token_type":"Bearer","expires_in":3600,"scope":"a b","tokenId":7}""")]
    [InlineData("""{"id":"3f2504e0-4f89-41d3-9a0c-0305e82c3301","sha256":"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"}""")]
    [InlineData("""{"nextPageToken":"CAUQAA12","next_token":"abc123","syncToken":"CPDAlvWDx70CEP","cursor":"MTIzNDU2Nzg5MA=="}""")]
    [InlineData("""{"usage":{"tokens":512,"total_tokens":9},"code":"NOT_FOUND","key":"title","auth":"cookie","status":404}""")]
    [InlineData("""{"passwordPolicy":{"minLength":8},"password_reset_required":false,"passwordLength":12}""")]
    [InlineData("""{"type":"object","properties":{"password":{"type":"string","description":"the password"}}}""")]
    [InlineData("""{"authCookies":["SID","HSID"],"provides":"access_token","from":"POST /login"}""")]
    [InlineData("""["a","b",[1,null,"2024-01-01T00:00:00Z"],"PublicKeyToken=b77a5c561934e089"]""")]
    [InlineData("[info] nothing to see: 3 tokens left")]
    [InlineData("a=b&page=2")]
    [InlineData("<p class=\"x\">Forgot your password? <a href=\"/help\">Help</a></p>")]
    public void Harmless_bodies_survive(string body) => _redactor.RedactBody(body).Should().Be(body);

    [Fact]
    public void Two_names_that_are_secrets_can_become_one()
    {
        var headers = new Dictionary<string, string> { ["eyJmYWtlIjoxfQ.eyJmYWtlIjoxfQ.x"] = "1", ["eyJmYWtlIjoyfQ.eyJmYWtlIjoyfQ.x"] = "2" };

        _redactor.Redact(Request("https://x.test/a", headers)).RequestHeaders.Keys.Should().Equal("REDACTED_SECRET");
    }

    [Fact]
    public void Content_that_is_not_text_is_replaced_and_the_replacement_says_so()
    {
        _redactor.RedactBody("\u0000\u0012\u0005fake").Should().Be("REDACTED: binary content, 7 characters, not searched for credentials");
        _redactor.RedactBody("abc fake", "application/x-protobuf").Should().StartWith("REDACTED: binary content");
        _redactor.RedactBody("""[1,"a"]""", "application/json+protobuf").Should().Be("""[1,"a"]""");
    }

    [Theory]
    [InlineData("X-Auth-Token", "fake", "<REDACTED>")]
    [InlineData("x-goog-api-key", "fake", "<REDACTED>")]
    [InlineData("X-XSRF-TOKEN", "fake", "<REDACTED>")]
    [InlineData("Set-Cookie", "a=fake; Path=/", "<REDACTED>")]
    [InlineData("Location", "https://x.test/cb?code=fakeFake1234", "https://x.test/cb?code=REDACTED_SECRET")]
    [InlineData("Sec-WebSocket-Protocol", "graphql-ws, fakeFake0123456789", "graphql-ws, <REDACTED>")]
    [InlineData("WWW-Authenticate", "Bearer realm=\"x\"", "Bearer realm=\"x\"")]
    [InlineData("Access-Control-Allow-Credentials", "true", "true")]
    [InlineData("X-RateLimit-Remaining-Tokens", "149984", "149984")]
    [InlineData("anthropic-ratelimit-tokens-remaining", "100", "100")]
    [InlineData("ETag", "\"33a64df551425fcc55e4d42a148795d9f25f89d4\"", "\"33a64df551425fcc55e4d42a148795d9f25f89d4\"")]
    [InlineData("X-Request-Id", "3f2504e0-4f89-41d3-9a0c-0305e82c3301", "3f2504e0-4f89-41d3-9a0c-0305e82c3301")]
    public void Headers_are_hidden_by_name_or_by_what_they_hold(string name, string value, string expected) =>
        _redactor.Redact(Request("https://x.test/a", headers: new() { [name] = value })).RequestHeaders[name].Should().Be(expected);

    [Fact]
    public void A_secret_of_the_session_is_hidden_where_nothing_tells_what_it_is()
    {
        const string token = "fakeOpaque0123456789";
        CapturedRequest[] requests =
        [
            Request("https://x.test/login", response: $$"""{"access_token":"{{token}}"}"""),
            Request($"https://x.test/u/{token}/inbox", response: $"""[["{token}",7]]"""),
        ];

        var redactor = _redactor.WithSecretsOf(requests, []);
        var second = redactor.Redact(requests[1]);

        second.Url.Should().Be("https://x.test/u/REDACTED_SECRET/inbox");
        second.ResponseBody.Should().Be("""[["[REDACTED]",7]]""");
    }

    [Fact]
    public void A_password_that_is_a_common_word_is_not_removed_from_other_texts()
    {
        var redactor = _redactor.WithSecretsOf([Request("https://x.test/login", response: """{"password":"password"}""")], []);

        redactor.RedactText("Forgot your password?").Should().Be("Forgot your password?");
    }

    [Theory]
    [InlineData("""{"a":"p/w +fake\"x"}""")]
    [InlineData("""{"a":"p\/w +fake\u0022x"}""")]
    [InlineData("a=p%2Fw+%2Bfake%22x")]
    [InlineData("a=p%2fw%20%2bfake%22x")]
    [InlineData("say p/w +fake\"x now")]
    public void A_stored_secret_is_removed_in_every_form(string body)
    {
        var redactor = new TrafficRedactor([new("PW", "p/w +fake\"x")]);

        redactor.RedactBody(body).Should().NotContain("fake").And.Contain("REDACTED");
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("ab")]
    [InlineData("user:")]
    public void A_stored_secret_is_removed_from_base64_at_any_position(string before)
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(before + "fake-stored-secret" + "!"));
        var redactor = new TrafficRedactor([new("PW", "fake-stored-secret")]);

        redactor.RedactBody($$"""{"blob":"{{encoded}}"}""").Should().Contain("[REDACTED:PW]").And.NotContain(encoded[4..^6]);
    }

    [Fact]
    public void Requests_and_endpoints_still_match_after_redaction()
    {
        string[] paths = ["/reset/fakefake0123456789xyz/a", "/reset/otherfake0123456789/a", "/verify/0a1b2c3d4e5f0a1b2c3d", "/users/7", "/a%2Fb/c",
            "/login?token=fakeLearned123", "/u/fakeLearned123", "/hook/T0STORED9/B0STORED9/fakeslash99/run"];
        var requests = paths.Select(p => Request("https://x.test" + p)).ToList();
        var redactor = new TrafficRedactor([new("HOOK", "T0STORED9/B0STORED9/fakeslash99")]).WithSecretsOf(requests, []);

        var endpoints = redactor.RedactEndpoints(Groups(requests), requests);
        var observed = EndpointShape.GroupBySignature([.. requests.Select(redactor.Redact)]);

        endpoints.Select(e => e.Signature).Should().BeEquivalentTo(
            "GET /reset/REDACTED_SECRET/a", "GET /verify/{id}", "GET /users/{id}", "GET /a%2Fb/c", "GET /login", "GET /u/REDACTED_SECRET", "GET /hook/REDACTED_SECRET/run");
        endpoints.Should().AllSatisfy(e => observed[e.Signature].Should().HaveCount(e.Group.ObservationCount));
    }

    [Fact]
    public void Samples_in_the_comments_of_a_record_are_redacted_even_when_they_were_cut()
    {
        var record = "record R(\n    string? F1, // string (low confidence) \u2014 sample: \"token=fake1\"\n    string? F2, // string (low confidence) \u2014 values: ok, eyJfake...\n    int F3)";

        var redacted = _redactor.Redact(new SchemaResult("""{"properties":{"password":{"type":"string"}}}""", record, "password:\n  type: string", []));

        redacted.CSharpRecord.Should().NotContain("fake").And.Contain("values: ok, [REDACTED]...").And.Contain("int F3)");
        redacted.JsonSchema.Should().Be("""{"properties":{"password":{"type":"string"}}}""");
        redacted.OpenApiFragment.Should().Be("password:\n  type: string");
    }

    [Fact]
    public void Redacting_twice_changes_nothing_more()
    {
        var once = _redactor.RedactText("password=fake1 see https://x.test/?token=fake\nCookie: a=fake\n{\"pin\": 12}");

        _redactor.RedactText(once).Should().Be(once).And.NotContain("fake");
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("a=")]
    [InlineData("name=\"a\"\n")]
    [InlineData("<input ")]
    [InlineData("x://")]
    [InlineData("a-")]
    [InlineData("{\"a\":[")]
    [InlineData("token:")]
    public void Hostile_text_takes_linear_time(string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        var text = string.Concat(Enumerable.Repeat(part, 200_000 / part.Length));
        var watch = Stopwatch.StartNew();

        _redactor.RedactBody(text);

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public void Json_stays_json_with_the_same_types()
    {
        const string body = """{"password":"fake\n","pin":5,"list":[{"secret":["fake",2,null]}],"é":"ü","eyJmYWtlIjoxfQ.eyJmYWtlIjoxfQ.x":1}""";

        using var redacted = JsonDocument.Parse(_redactor.RedactBody(body)!);

        redacted.RootElement.GetProperty("pin").ValueKind.Should().Be(JsonValueKind.Number);
        redacted.RootElement.GetProperty("list")[0].GetProperty("secret").EnumerateArray().Select(e => e.ValueKind)
            .Should().Equal(JsonValueKind.String, JsonValueKind.Number, JsonValueKind.Null);
        redacted.RootElement.GetProperty("é").GetString().Should().Be("ü");
        redacted.RootElement.EnumerateObject().Last().Name.Should().Be("REDACTED_SECRET");
    }

    private static IEnumerable<EndpointGroup> Groups(IEnumerable<CapturedRequest> requests) => requests
        .GroupBy(r => EndpointSignature.FromRequest("GET", new Uri(r.Url).AbsolutePath))
        .Select(g => new EndpointGroup(g.Key, g.Count(), g.First().Timestamp, g.First().Timestamp));

    private static CapturedRequest Request(string url, Dictionary<string, string>? headers = null, string? response = null) => new()
    {
        Id = Guid.NewGuid(),
        SessionId = Guid.Empty,
        Timestamp = DateTimeOffset.Parse("2025-01-01T00:00:00Z", CultureInfo.InvariantCulture),
        HttpMethod = "GET",
        Url = url,
        RequestHeaders = headers ?? [],
        ResponseStatus = 200,
        ResponseHeaders = [],
        ResponseBody = response,
        DurationMs = 1,
    };
}
