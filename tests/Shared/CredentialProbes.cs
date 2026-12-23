using System.Globalization;
using System.Text;
using System.Text.Json;
using Iaet.Core.Models;

namespace Iaet.Tests.Probes;

/// <summary>A made-up credential in one place of a request.</summary>
internal sealed record CredentialProbe(string Place, string Secret, CapturedRequest Request)
{
    public override string ToString() => Place;
}

/// <summary>
/// Requests with one made-up credential each, in every kind of place that the user guide promises to search. Each value
/// has the number of its probe in it, so a test can say which one it found. "@" stands for the value, and "¤" for a real "@".
/// </summary>
internal static class CredentialProbes
{
    public static readonly Guid SessionId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private const string Form = "application/x-www-form-urlencoded";
    private const string Part = "--b\r\nContent-Disposition: form-data; ";

    public static IReadOnlyList<CredentialProbe> All { get; } = Create();

    private static List<CredentialProbe> Create()
    {
        var probes = new List<CredentialProbe>();

        void Add(string place, string secret = "fakeSecret#Zq", string? url = null, string? body = null, string? type = null, string? response = null,
            string responseType = "application/json", (string Name, string Value)? header = null, (string Name, string Value)? responseHeader = null)
        {
            var number = probes.Count.ToString("00", CultureInfo.InvariantCulture);
            secret = secret.Replace("#", number, StringComparison.Ordinal);
            string Fill(string text) => text.Replace("@", secret, StringComparison.Ordinal).Replace("¤", "@", StringComparison.Ordinal);
            var requestHeaders = new Dictionary<string, string>();
            var responseHeaders = new Dictionary<string, string>();
            if (type is not null)
                requestHeaders["Content-Type"] = type;
            if (header is var (name, value))
                requestHeaders[name] = Fill(value);
            if (response is not null)
                responseHeaders["Content-Type"] = responseType;
            if (responseHeader is var (responseName, responseValue))
                responseHeaders[responseName] = Fill(responseValue);
            probes.Add(new CredentialProbe($"{number} {place}", secret, new CapturedRequest
            {
                Id = new Guid(probes.Count + 1, 0, 0, new byte[8]), // Not random: a short secret could be in it.
                SessionId = SessionId,
                Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(probes.Count),
                HttpMethod = body is null ? "GET" : "POST",
                Url = Fill(url ?? $"https://p{number}.shop.test/probe{number}"),
                RequestHeaders = requestHeaders,
                RequestBody = body is null ? null : Fill(body),
                ResponseStatus = 200,
                ResponseHeaders = responseHeaders,
                ResponseBody = response is null ? null : Fill(response),
                DurationMs = 1,
            }));
        }

        // Names
        foreach (var name in (string[])["password", "admin_token", "adminToken", "backendToken", "frontend_token", "asyncToken", "mfa_code", "smsCode", "access_code",
            "security_code", "loginCode", "pw", "passwd", "subscription_key", "functions_key", "pairing_code", "seed_phrase", "wifi_key", "security_answer", "ltk",
            "password2", "sid", "clientsecret", "userAccessToken", "DB_PASSWORD", "passwordHash", "privateKeyPem", "csrfmiddlewaretoken", "ssotoken", "x-api-key", "refresh_token"])
        {
            Add($"JSON field {name}", response: $$"""{"{{name}}":"@","n":1}""");
        }
        foreach (var name in (string[])["Ocp-Apim-Subscription-Key", "x-functions-key", "Authentication", "X-Admin-Token", "X-Auth", "X-Session", "X-Api-Token", "X-Amz-Security-Token", "X-CSRF-Token"])
            Add($"header {name}", header: (name, "@"), response: "{}");
        Add("header Authorization", header: ("Authorization", "Bearer @"), response: "{}");

        // JSON
        Add("JSON one-time code", "4829#", response: """{"mfa_code":"@"}""");
        Add("JSON number", "4830#", response: """{"pin":@}""");
        Add("GraphQL variables", body: """{"query":"m","variables":{"pw":"@"}}""", type: "application/json");
        Add("JSON type and value", response: """{"type":"password","value":"@"}""");
        Add("JSON value before its name", response: """{"value":"@","name":"password"}""");
        Add("JSON key and val", response: """{"key":"password","val":"@"}""");
        Add("JSON pairs in arrays", response: """{"headers":[["X-Api-Key","@"]]}""");
        Add("JSON cookies", response: """{"cookies":{"lang":"@"}}""");
        Add("JSON credentials", response: """{"credentials":{"user":"u","key":"@"}}""");
        Add("JSON in JSON", response: """{"body":"{\"a\":\"{\\\"session_id\\\":\\\"@\\\"}\"}"}""");
        Add("JSON cut off", response: """{"a":1,"token":"@""");
        Add("JSON lines", response: "{\"a\":1}\n{\"token\":\"@\"}\n");

        // Headers with a URL
        Add("Location, path", responseHeader: ("Location", "https://x.test/reset/@"), response: "{}");
        Add("Location, encoded twice", "fake.dbl#", responseHeader: ("Location", "https://x.test/login?continue=https%253A%252F%252Fy.test%252F%253Ftoken%253D@"), response: "{}");
        Add("Refresh", responseHeader: ("Refresh", "0; url=https://x.test/?token=@"), response: "{}");
        Add("Link", responseHeader: ("Link", "<https://x.test/?access_token=@>; rel=next"), response: "{}");

        // URLs
        Add("URL, encoded twice", "fake.dbl#", url: "https://dbl.shop.test/go?continue=https%253A%252F%252Fy.test%252F%253Ftoken%253D@", response: "{}");
        Add("URL, password with a semicolon", "fakeTail#", url: "https://semi.shop.test/a?password=abc;@", response: "{}");
        Add("URL, user info", "fake.user#", url: "https://ann:@¤info.shop.test/a", response: "{}");
        Add("URL, fragment", url: "https://frag.shop.test/a#access_token=@&token_type=bearer", response: "{}");
        Add("URL, matrix parameter", url: "https://mat.shop.test/a;jsessionid=@/b", response: "{}");
        Add("URL, Slack hook", "fakefghijklmnopqrst#", url: "https://hooks.slack.com/services/T0FAKE000/B0FAKE000/@", response: "{}");
        Add("Slack hook in JSON", "fakefghijklmnopqrsu#", response: """{"webhook_url":"https://hooks.slack.com/services/T0FAKE000/B0FAKE000/@"}""");
        Add("path, 38 small letters and digits", "fa#abcdefgh2345ijklmnop6789qrstuv01wx", url: "https://la.shop.test/s/@", response: "{}");
        Add("path, 48 hex digits", "fa#0123456789abcdef0123456789abcdef0123456789ab", url: "https://hx.shop.test/share/@", response: "{}");
        Add("path after reset", "fakeC#XyzQq", url: "https://rs.shop.test/reset/@", response: "{}");
        Add("path after verify", "8421#", url: "https://vf.shop.test/verify/@", response: "{}");
        Add("form, code", "5730#", body: "code=@&user=1", type: Form);
        Add("form, JSON", body: "data=%7B%22csrf%22%3A%22@%22%7D", type: Form);

        // XML
        Add("XML pin", "71#53", response: "<r><pin>@</pin></r>", responseType: "text/xml");
        Add("XML sessionId", response: "<r><sessionId>@</sessionId></r>", responseType: "text/xml");
        Add("XML csrf", response: "<r><csrf>@</csrf></r>", responseType: "text/xml");
        Add("XML attribute", response: "<user token=\"@\"/>", responseType: "text/xml");
        Add("XML settings", response: "<add key=\"ApiKey\" value=\"@\"/>", responseType: "text/xml");
        Add("XML nested", response: "<credentials><user>u</user><part>@</part></credentials>", responseType: "text/xml");
        Add("WS-Security", body: "<wsse:Password Type=\"http://x/#PasswordText\">@</wsse:Password>", type: "text/xml");
        Add("XML CDATA", body: "<password><![CDATA[@]]></password>", type: "text/xml");
        Add("Android string", response: "<string name=\"api_key\">@</string>", responseType: "text/xml");
        Add("XML on its own line", response: "<password>\n  @\n</password>", responseType: "text/xml");

        // HTML and scripts
        Add("HTML, escaped JSON", response: "<div data-props=\"{&quot;csrf_token&quot;:&quot;@&quot;}\"></div>", responseType: "text/html");
        Add("HTML, long field", "fake#QmFzZTY0", response: "<form><input type=\"hidden\" name=\"SAMLResponse\" value=\"@" + string.Concat(Enumerable.Repeat("QUJD", 1500)) + "\"></form>", responseType: "text/html");
        Add("HTML, password field", "fake words #", response: "<input value='@' type=password>", responseType: "text/html");
        Add("HTML, textarea", response: "<textarea name=\"token\">@</textarea>", responseType: "text/html");
        Add("HTML, link", response: "<a href=\"/open?a=1&amp;token=@\">x</a>", responseType: "text/html");
        Add("HTML, cut off", response: "<input name=\"csrf\" value=\"@", responseType: "text/html");
        Add("script, key without quotes", response: "<script>var c={csrf:'@'}</script>", responseType: "text/html");
        Add("script, sessionId", response: "<script>window.c={sessionId:\"@\"}</script>", responseType: "text/html");
        Add("script, several words", "fake#staple", response: "const password = \"correct horse @\";", responseType: "application/javascript");
        Add("script, number", "93#11", response: "var pin = @;", responseType: "application/javascript");
        Add("script, call", response: "h.set('X-Api-Key', '@')", responseType: "application/javascript");
        Add("script, name and value", response: "x({name:'password',value:'@'})", responseType: "application/javascript");

        // Text
        Add("text, sign in a password", "fake#tail", response: "password=aB3,@!", responseType: "text/plain");
        Add("text, dictionary", response: "{'session_id': '@'}", responseType: "text/plain");
        Add("Markdown table", response: "| Name | Value |\n|---|---|\n| password | @ |", responseType: "text/markdown");
        Add("Markdown, several words", "fake#staple", response: "- **password**: correct horse @", responseType: "text/markdown");
        Add("text, curl", response: "curl -H \"Authorization: Custom @\" https://x.test/", responseType: "text/plain");
        Add("text, connection string", response: """{"db":"Server=db;User Id=sa;Password=@;Database=q"}""");
        Add("text, sentence", response: "The admin_token is @.", responseType: "text/plain");

        // Server-sent events
        foreach (var (name, data) in ((string, string)[])[
            ("cookies", """{"cookies":{"SID":"@"}}"""), ("name and value", """{"name":"password","value":"@"}"""), ("array", """{"accessTokens":["@"]}"""),
            ("credentials", """{"credentials":{"user":"u","key":"@"}}"""), ("JSON in JSON", """{"body":"{\"session_id\":\"@\"}"}"""), ("two lines", "{\"a\":1,\ndata: \"token\":\"@\"}")])
        {
            Add($"event, {name}", response: $"event: x\ndata: {data}\n\n", responseType: "text/event-stream");
        }

        // GraphQL
        Add("GraphQL pin", "64#20", body: """{"query":"mutation{login(pin:\"@\"){id}}"}""", type: "application/json");
        Add("GraphQL otp", "64#21", body: """{"query":"mutation{login(user:\"ann\", otp:\"@\"){id}}"}""", type: "application/json");
        Add("GraphQL password", body: """{"query":"mutation{login(password:\"@\"){id}}"}""", type: "application/json");
        Add("GraphQL sessionId", body: """{"query":"mutation{x(sessionId:\"@\"){id}}"}""", type: "application/json");

        // Multipart
        Add("multipart, with a file name", body: Part + "name=\"password\"; filename=\"a\"\r\n\r\n@\r\n--b--", type: "multipart/form-data; boundary=b");
        Add("multipart, name without quotes", body: Part + "name=password\r\n\r\n@\r\n--b--", type: "multipart/form-data; boundary=b");
        Add("multipart, JSON", body: Part + "name=\"data\"\r\nContent-Type: application/json\r\n\r\n{\"csrf\":\"@\"}\r\n--b--", type: "multipart/form-data; boundary=b");
        foreach (var line in (string[])["X-Session-Id:@", "X-Session-Id: @", "X-Admin-Token: @", "Cookie: a=@"])
        {
            Add($"batch, {line}", body: $"--b\r\nContent-Type: application/http\r\n\r\nGET /a HTTP/1.1\r\n{line}\r\n\r\n--b--", type: "multipart/mixed; boundary=b");
        }

        // Known by their form
        Add("Google token without a name", "ya29.a0fake#ABCdefGHIjklMNOpqrSTUvwx", response: """[["@",3599]]""", responseType: "application/json+protobuf");

        // Hidden in one place, and shown in another without a name
        Add("cookie in an array", "s:fakeCookie#abcdef.ghi", header: ("Cookie", "connect.sid=s%3AfakeCookie" + probes.Count.ToString("00", CultureInfo.InvariantCulture) + "abcdef.ghi"), response: """[["@",1]]""");
        Add("header value in a path", "fakeOpaque#abcdef9", url: "https://le.shop.test/u/@/inbox", header: ("X-Api-Key", "@"), response: "{}");

        return probes;
    }

    /// <summary>The probes whose secret is in a text, also when a serializer escaped it.</summary>
    public static IEnumerable<string> FoundIn(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return All.Where(p => text.Contains(p.Secret, StringComparison.Ordinal) || text.Contains(JsonEncodedText.Encode(p.Secret).ToString(), StringComparison.Ordinal)
            || text.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(p.Secret)), StringComparison.Ordinal)).Select(p => p.Place);
    }
}
