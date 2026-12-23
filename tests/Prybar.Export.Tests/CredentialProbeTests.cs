#pragma warning disable CA5394 // Random gives the same test data in every run.

using System.Text.Json;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Native;
using Prybar.Tests.Probes;

namespace Prybar.Export.Tests;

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
    // Words that are only near a secret
    [InlineData("/invite/friends", """{"input_tokens":512,"max_tokens":"auto","csrfHeader":"X-CSRF-Token","csrf_param":"authenticity_token","passwordInput":true,"access":"public","refresh":30}""")]
    [InlineData("/verify/email-address", """{"pin":12,"mode":"OUTPUT","sessions":[{"id":"intro-to-rust"}],"passwordReset":"by mail","input":"abcd1234","form":"f1234567"}""")]
    [InlineData("/reset/confirmMyEmailAddress", "id: 7\nretry: often\nname: x")]
    [InlineData("/e", ": ping\r\n\r\nid: 1\r\ndata:{\"a\": 1}\r\ndata: 2\r\n\r\ndata: end")]
    [InlineData("/x1", "<xs:schema><xs:element name=\"password\"><xs:annotation>The word</xs:annotation></xs:element></xs:schema>")]
    [InlineData("/x2", "<list><item><name>Pin</name><price>12</price></item><tokens>512</tokens><pin>5</pin><setting name=\"passwordLength\"><value>12</value></setting></list>")]
    [InlineData("/x3", "<dict><key>user</key><string>ann</string><key>password</key><true/><key>tokens</key><integer>512</integer></dict>")]
    [InlineData("/confirm/2026-12-22", """{"u":"https://{host}:{port}/a@b.test/"}""")]
    [InlineData("/x4", "--name\nx: y\n--other")]
    [InlineData("/a@b", """{"u":"https://api3.shop.test:8080/@scope/pkg@1.2.test/","v":"redis://h.test:6379/a@b"}""")]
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
    public void A_secret_key_is_hidden_in_the_names_of_a_record()
    {
        var redactor = new TrafficRedactor([new("A", "fkLongStored8877"), new("B", "fake-stored_key42"), new("C", new string('k', 200) + "9")]);
        var schema = new SchemaResult("{}", $"record R(FkLongStored8877Type FkLongStored8877, string UserFakeStoredKey42, int {new string('K', 1) + new string('k', 119)}); // int sample: 1", "", []);

        redactor.Redact(schema).CSharpRecord.Should().Be("record R(REDACTED_SECRETType REDACTED_SECRET, string UserREDACTED_SECRET, int REDACTED_SECRET); // int sample: 1");
    }

    [Theory]
    [InlineData("https://fkhost7tok9.hooks.test/run", "https://redacted-secret.hooks.test/run")]
    [InlineData("https://eu-FKHOST7TOK9.hooks.test:8443/run", "https://eu-redacted-secret.hooks.test:8443/run")]
    [InlineData("https://ann:x@fkhost7tok9.hooks.test", "https://REDACTED_SECRET@redacted-secret.hooks.test")]
    [InlineData("https://a.shop.test/?u=https%3A%2F%2Ffkhost7tok9.hooks.test%2F", "https://a.shop.test/?u=https%3A%2F%2Fredacted-secret.hooks.test%2F")]
    [InlineData("https://shop.test/shop", "https://shop.test/REDACTED_SECRET")] // A common word stays in the name of a server
    public void A_stored_secret_is_hidden_in_the_name_of_a_server(string address, string expected)
    {
        var redactor = new TrafficRedactor([new("A", "fkHost7tok9"), new("B", "shop")]);

        redactor.RedactUrl(address).Should().Be(expected);
        Uri.IsWellFormedUriString(expected, UriKind.Absolute).Should().BeTrue();
        redactor.RedactBody("see " + address).Should().NotContainEquivalentOf("fkhost7tok9");
        var binary = new NativeBinaryInfo { Path = "a", Sha256 = "", Format = BinaryFormat.Elf, Urls = [new ExtractedUrl { Url = address }] };
        redactor.Redact(new NativeKnowledge { Binaries = [binary] }).Binaries[0].Urls[0].Url.Should().NotContainEquivalentOf("fkhost7tok9");
    }

    [Theory]
    [InlineData("https://fkhost7tok9.fkkey55abc.hooks.test/", "https://redacted-secret.redacted-secret.hooks.test/")]
    [InlineData("https://fkhost7tok9.FKKEY55ABC.hooks.test/", "https://redacted-secret.redacted-secret.hooks.test/")]
    [InlineData("https://FkHost7tok9.fkKey55Abc.Hooks.test/", "https://redacted-secret.redacted-secret.hooks.test/")]
    [InlineData("https://Api.Hooks.test/", "https://Api.Hooks.test/")]
    public void Every_stored_secret_in_the_name_of_a_server_is_hidden(string address, string expected) =>
        new TrafficRedactor([new("A", "fkHost7tok9"), new("B", "fkKey55Abc")]).RedactUrl(address).Should().Be(expected);

    [Theory]
    [InlineData("Server=db.test;Password={fk a;b}}c99};Database=shopdb", "fk a;b}c99")]
    [InlineData("sqlserver://db.test;user=sa;password={fk;pw77x};encrypt=true", "fk;pw77x")]
    [InlineData("jdbc:oracle:thin:ann/fkOraPw77@db.test:1521:shop", "fkOraPw77")]
    [InlineData("jdbc:oracle:thin:ann/fkOraPw77@//db.test:1521/shop", "fkOraPw77")]
    [InlineData("jdbc:oracle:thin:ann/\"fk@Ora77\"@db.test:1521:shop", "fk@Ora77")]
    public void The_password_of_a_rare_connection_string_is_hidden_alone(string stored, string password)
    {
        var redactor = new TrafficRedactor([new("DSN", stored)]);

        redactor.RedactText($"it is {password} here").Should().Be("it is [REDACTED:DSN] here");
        redactor.RedactText($"it is {stored} here").Should().NotContain(password);
        redactor.RedactText("host db.test and shopdb").Should().Be("host db.test and shopdb");
    }

    [Theory]
    [InlineData("postgres://ann:S3cretPw99@db.test/shopdb")]
    [InlineData("postgres://ann:S3cretPw99@db.test")]
    [InlineData("postgresql+asyncpg://ann:S3cretPw99@db.test/shopdb")]
    [InlineData("jdbc:sqlserver://db.test;user=sa;password=S3cretPw99")]
    [InlineData("Server=db.test;User Id=sa;Password='S3cretPw99';Database=shopdb")]
    [InlineData("amqp://ann:S3cret%50w99@db.test/shopdb")]
    public void A_stored_connection_string_and_its_password_are_hidden(string stored)
    {
        var redactor = new TrafficRedactor([new("DSN", stored)]);
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(stored));

        redactor.IgnoredSecrets.Should().Be(0);
        redactor.RedactBody($"it is {stored} here").Should().NotContain("cret");
        redactor.RedactBody("the word S3cretPw99 and shopdb").Should().Be("the word [REDACTED:DSN] and shopdb");
        redactor.RedactBody($$"""{"b":"{{encoded}}"}""").Should().Contain("REDACTED").And.NotContain(encoded[8..40]);
    }

    [Fact]
    public void Connection_strings_of_a_settings_file_are_hidden() =>
        new TrafficRedactor().RedactBody("""{"ConnectionStrings":{"Default":"Data Source=x fakeOne"},"Logging":{"Default":"Warning"}}""")
            .Should().Be("""{"ConnectionStrings":{"Default":"[REDACTED]"},"Logging":{"Default":"Warning"}}""");

    [Fact]
    public void A_hidden_number_is_visible_as_such_where_the_type_allows_it()
    {
        var redactor = new TrafficRedactor();

        redactor.RedactBody("var pin = 4821;", "text/javascript").Should().Be("var pin = 0/*[REDACTED]*/;");
        redactor.RedactBody("log \"pin\":4821, end").Should().Be("log \"pin\":\"[REDACTED]\", end");
        redactor.RedactBody("""{"pin":4821,"cvc":123,"n":[{"pin":12}]}""").Should().Be("""{"pin":0,"cvc":0,"n":[{"pin":12}]}""");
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
        const int size = 5_000;
        // Fewer levels give about an eighth of the text.
        string Mixed(int levels) => Enumerable.Range(0, levels).Aggregate("""{"token":"fakeDeep2"}""",
            (inner, _) => """{"a":"http://x.test/?u=""" + Uri.EscapeDataString(inner) + "\"} z");
        string Strings(int levels) => Enumerable.Range(0, levels).Aggregate("""{"token":"fakeDeep2"}""",
            (inner, _) => JsonSerializer.Serialize(new { a = "x " + inner, b = inner.Length }));
        string Urls(int count) => string.Concat(Enumerable.Repeat("https://x.test/?u=", count)) + "token=fakeDeep1";
        string Text(int count) => kind switch
        {
            "urls" => "see " + Urls(count),
            "url" => Urls(count),
            "mixed" => Mixed(count == size ? 9 : 3),
            "strings" => Strings(count == size ? 12 : 9),
            _ => "<a b='" + string.Concat(Enumerable.Repeat("<a b=\"", count * 5)) + "token=fakeDeep4",
        };

        LinearTime.Check(Text, size, text =>
            redactor.RedactBody(text).Should().NotContain("fakeDeep").And.Contain("REDACTED"));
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
    [InlineData("a=")]
    [InlineData("a:")]
    [InlineData("aa:bb:0c:")]
    [InlineData("token:")]
    [InlineData("auth=")]
    [InlineData("password=f(")]
    [InlineData("a:b,c;")]
    [InlineData("a=u://b:c/")]
    [InlineData("u://b:c@/")]
    [InlineData("<cookies>a")]
    [InlineData("<a name=\"key\">b")]
    [InlineData("<name>token</name><value>")]
    [InlineData(":a\r")]
    [InlineData("--b\n")]
    [InlineData("aB-")]
    public void Repeated_parts_take_linear_time(string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        var redactor = new TrafficRedactor([new("A", "aB1aB1aB1aB1aB1aB1x"), new("B", "password: x")]);

        LinearTime.Check(part, text =>
        {
            redactor.RedactBody(text);
            redactor.RedactBody("see " + text);
            redactor.RedactBody("x://a:" + text);
            redactor.RedactBody("<a b=\"" + text + "\">", "text/html");
        });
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
