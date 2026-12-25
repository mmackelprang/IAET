using System.Net;
using System.Text.Json;
using FluentAssertions;
using Prybar.Tests.Probes;

namespace Prybar.Export.Tests;

/// <summary>Scripts of web pages. In the examples, "Q" stands for a quote, and "@" for a made-up credential.</summary>
public sealed class ScriptRedactionTests
{
    private const string Secret = "fakeSecret42Zq";

    /// <summary>A password can begin with a sign that can also stand behind a text.</summary>
    private static readonly string[] Starts = ["", "!", "+", ".", "/", "#", "-", "(", "{", ">", "</"];

    /// <summary>What stands before the credential, and looks like a name with a value or like the begin of a text.</summary>
    private static readonly string[] Before =
    [
        "", "log(QInvalid Password = Q+k);", "log(QPassword: Q,k);", "a=QPassword:Q;", "f(QtokenQ,QxQ);", "a=[Qpassword=Q,b];", "u=Q/x?token=Q+t+Q&a=1Q;",
        "h=Q<input name=password value=Q+v+Q>Q;", "e.password=QQ;", "if(password===QQ)x();", "if(QQ!==password)x();", "r=/[\"']/g;", "r=/password=\"/;",
        "if(a)/[Q]/.test(b);", "a=/\\d/;", "y=b/2;z=c/3;", "// it's\n", "// don't use password=\n", "/* the token: \" */", "s=Qit\\Qs a password: Q+p;", "x=Qa\\\\Q;",
        "m={password:QPassword must be setQ};", "p=`password: ${x}`;", "t=`a${b?`c${d}`:Q}Q}`;", "x?QpasswordQ:QtextQ;", "case Qtoken:Q:return;", "a=Qpassword is Q+p;",
        "const h=n++/2,u=Q/apiQ;", "x=y--/2;v=Q/aQ;", "z=(a+b)/c;w=Q/xQ;", "a=Qsrc/**/*.jsQ;", "importQ./a/Q;", "import a fromQhttps://cdn.test/a.jsQ;",
    ];

    private static readonly string[] Credentials =
    [
        "r.token=Q@Q;", "var c={password:Q@Q};", "var c={QpasswordQ:Q@Q};", "r[QtokenQ]=Q@Q;", "h.set(QX-Api-KeyQ,Q@Q);", "const apiKey = Q@Q;", "a.password=b.password=Q@Q;",
        "token=e.t||Q@Q;", "var c={token:x?Q@Q:QbQ};", "login({user:Qu1Q,password:Q@Q});", "if(password===Q@Q)go();", "password=[Q@Q].join(QQ);", "class A{static password=Q@Q}",
        "xhr.setRequestHeader(QAuthorizationQ,QBearer @Q);", "u=Qhttps://x.test/?token=@&b=1Q;", "h=Q<input name=password value=@>Q;", "/* password: @ */", "// password: @\n", "s=Qpassword=@Q;",
        "f();var token = { prod: Q@Q, QdevQ: Q@Q };", "f();var c={token:{value:Q@Q}};", "const token={[k]:Q@Q};", "var secrets={a:{b:[Q@Q]}};", "f(Q/a?token=Q+Q@Q)", "const{password:e=Q@Q}=t", "k=process.env.API_KEY||Q@Q;", "p=void 0===password?Q@Q:password;", "<Login password={Q@Q} user=QbQ/>", "<input type=password value=\"@\">",
    ];

    public static TheoryData<string, string> Places => new()
    {
        { "script", "application/javascript" }, { "page", "text/html" }, { "attribute", "text/html" }, { "JSON", "application/json" }, { "text", "text/plain" },
    };

    [Theory]
    [MemberData(nameof(Places))]
    public void A_credential_is_hidden_whatever_stands_before_it(string place, string contentType)
    {
        var readable = new List<string>();
        foreach (var start in Starts)
        foreach (var quote in (string[])["\"", "'", "`"])
        foreach (var before in Before)
        foreach (var credential in Credentials)
        {
            var script = (before + credential).Replace("Q", quote, StringComparison.Ordinal).Replace("@", start + Secret, StringComparison.Ordinal);
            // Without quotes, a value with the sign of a tag is not known.
            if (start is ">" or "</" && (credential[0] == '<' || !credential.Contains("Q@Q", StringComparison.Ordinal)))
                continue;
            // In an attribute, a script has one line.
            if (place == "attribute" && script.Contains('\n', StringComparison.Ordinal))
                continue;
            var body = place switch
            {
                "page" => $"<html><body><script>{script}</script></body></html>",
                "attribute" => $"<a onclick=\"{WebUtility.HtmlEncode(script)}\">x</a>",
                "JSON" => JsonSerializer.Serialize(new { code = script }),
                _ => script,
            };
            if (new TrafficRedactor().RedactBody(body, contentType)!.Contains(Secret, StringComparison.Ordinal))
                readable.Add(script);
        }

        readable.Should().BeEmpty();
    }

    /// <summary>An apostrophe or a sign for inches does not begin a text.</summary>
    [Theory]
    [InlineData("""{"error":"Can't log in with password='@'"}""")]
    [InlineData("""5" pipe, password="@";""")]
    [InlineData("WARN can't connect (user='bob', password='@')")]
    [InlineData("the '90s, the boys' password='@'; x")]
    [InlineData("<p>Don't</p><script>c={password:'@'}</script>")]
    [InlineData("# don't\npassword: \"@\"\nf: g('x');\n")]
    public void Ordinary_text_does_not_uncover_a_credential(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        foreach (var start in Starts)
        {
            var body = text.Replace("@", start + Secret, StringComparison.Ordinal);
            new TrafficRedactor().RedactBody(body).Should().NotContain(Secret, because: body);
            new TrafficRedactor().RedactText(body).Should().NotContain(Secret, because: body);
        }
    }

    [Theory]
    [InlineData("""log("Invalid Password = "+k);log("Password: ",k);log('Password: '+k);x()""")]
    [InlineData("""if(typeof token==="undefined"||token==="string"||t.token==="accessToken"||e.key==="Enter"||e.code==="KeyA")return""")]
    [InlineData("""if(password===""||type==="password")a.password="";""")]
    [InlineData("""this.options.credentials = { username, password: password || "" };""")]
    [InlineData("""var o={password:{min:8,hint:""},a:{b:"C1"}};""")]
    [InlineData("""this.currentToken = {type: 1};this.tokens = [];""")]
    [InlineData("""r=/a"b/;x=(a+b)/2;y="c"/d;s=`password ${p}`""")]
    [InlineData("""h='<input name=password value='+v+'>';if(a&&b<c)d()""")]
    public void Ordinary_code_stays_as_it_is(string script) =>
        new TrafficRedactor().RedactBody(script, "application/javascript").Should().Be(script);

    /// <summary>A credential in a script is also looked for elsewhere, as every other one.</summary>
    [Fact]
    public void A_credential_of_a_script_is_hidden_in_other_requests()
    {
        var script = CredentialProbes.All[0].Request with
        {
            ResponseHeaders = new() { ["Content-Type"] = "application/javascript" },
            ResponseBody = $$"""log("Password: "+k);c={token:x?"{{Secret}}":""}""",
        };
        var other = script with { Id = Guid.NewGuid(), ResponseHeaders = [], ResponseBody = $$"""{"items":["{{Secret}}"]}""" };

        var redacted = new TrafficRedactor().WithSecretsOf([script, other], []).Redact(other);

        redacted.ResponseBody.Should().NotContain(Secret);
    }

    [Theory]
    [InlineData("""token = {a:1,b:c?"my fake9 pass":d};""", """token = {a:1,b:c?"[REDACTED]":d};""")]
    [InlineData("""token = {a:1,"b":"my fake9 pass"};""", """token = {a:1,"b":"[REDACTED]"};""")]
    public void An_object_of_a_secret_name_keeps_its_structure(string script, string expected) =>
        new TrafficRedactor().RedactBody(script, "application/javascript").Should().Be(expected);

    /// <summary>Copying what was found for each object shows only in long scripts.</summary>
    [Fact]
    public void Many_objects_take_linear_time() =>
        LinearTime.Check(count => string.Concat(Enumerable.Repeat("token={a:\"b\"};var x=1;", count)), 100_000, text => new TrafficRedactor().RedactBody(text, "application/javascript"));

    [Theory]
    [InlineData("a=\"Password: \"+k;")]
    [InlineData("`${")]
    [InlineData("=/[")]
    [InlineData("=/a")]
    [InlineData("/*")]
    [InlineData("(\"token\",")]
    [InlineData("password=['")]
    [InlineData("x='<input value=\"';")]
    [InlineData("<input ")]
    [InlineData("password={\"")]
    [InlineData("a++/")]
    public void Hostile_scripts_take_linear_time(string part)
    {
        ArgumentNullException.ThrowIfNull(part);

        LinearTime.Check(part, text => new TrafficRedactor().RedactBody(text, "application/javascript"));
    }
}
