using System.Text.Json;
using FluentAssertions;
using Prybar.Export.Generators;
using Prybar.Tests.Probes;

namespace Prybar.Export.Tests;

/// <summary>Settings files of .NET programs. Every value is made up; those that must disappear contain "fake" or "hunter".</summary>
public sealed class SettingsRedactionTests
{
    private readonly TrafficRedactor _redactor = new([new("SHOP_KEY", "stored-hunter-41")]);

    private string Redact(string text) => _redactor.RedactFound("settings", text);

    [Theory]
    [InlineData("<add key=\"ShopPassword\" value=\"hunter2-Correct\" />", "<add key=\"ShopPassword\" value=\"[REDACTED]\" />")]
    [InlineData("<add value='hunter2-Correct' key='ShopPassword' />", "<add value='[REDACTED]' key='ShopPassword' />")]
    [InlineData("<add key=\"ShopPassword\"\n     value=\"hunter2-Correct\" />", "<add key=\"ShopPassword\"\n     value=\"[REDACTED]\" />")]
    [InlineData("<add key=\"Mail\" value=\"stored-hunter-41\" />", "<add key=\"Mail\" value=\"[REDACTED:SHOP_KEY]\" />")]
    [InlineData("<!-- <add key=\"ApiKey\" value=\"hunter2-Correct\" /> -->", "<!-- <add key=\"ApiKey\" value=\"[REDACTED]\" /> -->")]
    [InlineData("<!-- old password: hunter2-Correct -->", "<!-- old password: [REDACTED] -->")]
    [InlineData("<setting name=\"Password\" serializeAs=\"String\">\n  <value>hunter2-Correct</value>\n</setting>", "<setting name=\"Password\" serializeAs=\"String\">\n  <value>[REDACTED]</value>\n</setting>")]
    [InlineData("<network host=\"mail.shop.test\" userName=\"ann\" password=\"hunter2-Correct\" />", "<network host=\"mail.shop.test\" userName=\"ann\" password=\"[REDACTED]\" />")]
    [InlineData("<machineKey validationKey=\"fake0123456789ABCDEF0123456789ABCDEF\" decryptionKey=\"fake0123456789ABCDEF\" validation=\"SHA1\" />", "<machineKey validationKey=\"[REDACTED]\" decryptionKey=\"[REDACTED]\" validation=\"SHA1\" />")]
    [InlineData("<add key=\"Password\" val=\"hunter2-Correct\" />", "<add key=\"Password\" val=\"[REDACTED]\" />")]
    [InlineData("<add key=\"Password\" text=\"hunter2-Correct\" />", "<add key=\"Password\" text=\"[REDACTED]\" />")]
    [InlineData("<add key=\"Password\" data=\"hunter2-Correct\" />", "<add key=\"Password\" data=\"[REDACTED]\" />")]
    [InlineData("<add setting=\"Password\" value=\"hunter2-Correct\" />", "<add setting=\"Password\" value=\"[REDACTED]\" />")]
    [InlineData("<add setting=\"Password\"><value>hunter2-Correct</value></add>", "<add setting=\"Password\"><value>[REDACTED]</value></add>")]
    [InlineData("<add key=\"Password\" value=\"a&#xD;&#xA;hunter\" />", "<add key=\"Password\" value=\"[REDACTED]\" />")]
    [InlineData("<add name=\"S\" connectionString=\"Server=db;&#xD;&#xA;Password=hunter;Database=S\" />", "<add name=\"S\" connectionString=\"Server=db;&#xD;&#xA;Password=[REDACTED];Database=S\" />")]
    [InlineData("<add key=\"Q\" value=\"a&#10;password=hunter2&#10;b\" />", "<add key=\"Q\" value=\"a&#xA;password=[REDACTED]&#xA;b\" />")]
    [InlineData("<add key=\"Q\" value=\"a&#10;b\npassword=hunter2\" />", "<add key=\"Q\" value=\"[REDACTED]\n[REDACTED]\" />")]
    [InlineData("<add key=\"Server\" value=\"https://ann:hunter2-Correct@shop.test/a\" />", "<add key=\"Server\" value=\"https://REDACTED_SECRET@shop.test/a\" />")]
    public void Credentials_in_xml_are_hidden_and_the_rest_stays(string text, string expected) =>
        Redact($"<configuration>\n{text}\n</configuration>").Should().Be($"<configuration>\n{expected}\n</configuration>");

    [Theory]
    [InlineData("Data Source=db.shop.test;Initial Catalog=Shop;Integrated Security=True", "Data Source=db.shop.test;Initial Catalog=Shop;Integrated Security=True")]
    [InlineData("Server=.;Database=Shop;User Id=sa;Password=hunter2-Correct", "Server=.;Database=Shop;User Id=sa;Password=[REDACTED]")]
    [InlineData("Server=db;UID=sa;PWD=hunter2-Correct;Connect Timeout=30", "Server=db;UID=sa;PWD=[REDACTED];Connect Timeout=30")]
    [InlineData("Server=db;\n  Password='hunter2;Data Source=fake';\n  Database=Shop", "Server=db;\n  Password=[REDACTED];\n  Database=Shop")]
    [InlineData("Server=db;Password={hunter2;fake}};x=y};Database=Shop", "Server=db;Password=[REDACTED];Database=Shop")]
    [InlineData("Server=db;Password=&quot;hunter2;fake&quot;;Database=Shop", "Server=db;Password=[REDACTED];Database=Shop")]
    [InlineData("Server=db;Password=hunter2&amp;fake;Database=Shop", "Server=db;Password=[REDACTED];Database=Shop")]
    [InlineData("Server=db;Special Word=hunter2-Correct;Database=Shop", "Server=db;Special Word=[REDACTED];Database=Shop")]
    [InlineData("Server=db;Password='hunter2-Correct;Database=Shop", "Server=db;Password=[REDACTED]")]
    [InlineData("metadata=res://*/Shop.csdl;provider=System.Data.SqlClient;provider connection string=&quot;data source=.;initial catalog=Shop;password=hunter2-Correct&quot;", "metadata=res://*/Shop.csdl;provider=System.Data.SqlClient;provider connection string=&quot;data source=.;initial catalog=Shop;password=[REDACTED]&quot;")]
    [InlineData("Server=db;Database=stored-hunter-41;Password=x", "Server=db;Database=[REDACTED:SHOP_KEY];Password=[REDACTED]")]
    [InlineData("hunter2-Correct", "[REDACTED]")]
    [InlineData("hunter2;fake=Correct", "[REDACTED]")]
    [InlineData("ann:12345", "[REDACTED]")]
    [InlineData("ann/hunter2@//db:1521/x", "[REDACTED]")]
    [InlineData("/hunter2/fake", "[REDACTED]")]
    [InlineData("Filename=shop.db", "Filename=shop.db")]
    [InlineData("URI=file:shop.db", "URI=file:shop.db")]
    [InlineData("C:\\Shop\\shop.db", "C:\\Shop\\shop.db")]
    [InlineData("data/shop.sqlite", "data/shop.sqlite")]
    [InlineData("mongodb://db.shop.test:27017/shop", "mongodb://db.shop.test:27017/shop")]
    [InlineData("mongodb://ann:hunter2-Correct@db.shop.test:27017/shop", "mongodb://REDACTED_SECRET@db.shop.test:27017/shop")]
    [InlineData("https://shop.test/api", "https://shop.test/api")]
    [InlineData("https://shop.test/api?token=hunter2-Correct", "https://shop.test/api?token=REDACTED_SECRET")]
    [InlineData("cache.test:6379,ssl=True", "cache.test:6379,ssl=True")]
    [InlineData("cache:6379,password=hunter2-Correct,ssl=True,connectTimeout=5000", "cache:6379,password=[REDACTED],ssl=True,connectTimeout=5000")]
    [InlineData("a.test:6379,b.test:6380,password=hunter2,fake", "a.test:6379,b.test:6380,password=[REDACTED],[REDACTED]")]
    [InlineData("localhost:6379", "localhost:6379")]
    [InlineData("tcpip=127.0.0.1:42424", "tcpip=127.0.0.1:42424")]
    [InlineData("tcp:db.shop.test,1433", "tcp:db.shop.test,1433")]
    [InlineData("tcp:10.0.0.5,1433", "tcp:10.0.0.5,1433")]
    [InlineData("tcp:hunter2,1433", "[REDACTED]")]
    [InlineData("tcp:db.shop.test,hunter2", "[REDACTED]")]
    [InlineData("tcp:db.shop.test,1433,hunter2", "[REDACTED]")]
    [InlineData("tcp:db.shop.test,1433,password=hunter2", "[REDACTED]")]
    [InlineData("tcp:ann:hunter2@db.shop.test,1433", "[REDACTED]")]
    [InlineData("hunter2.fake,1433", "[REDACTED]")]
    [InlineData("XpoProvider=MSSqlServer;data source=db;initial catalog=Shop;integrated security=SSPI", "XpoProvider=MSSqlServer;data source=db;initial catalog=Shop;integrated security=SSPI")]
    [InlineData("Custom=hunter2-Correct;data source=db;password=fake", "Custom=[REDACTED];data source=db;password=[REDACTED]")]
    [InlineData("Host=a;Region=EU;Queue=orders;Retry=3;Durable=true", "Host=a;Region=[REDACTED];Queue=[REDACTED];Retry=3;Durable=true")]
    [InlineData("Host=a;Password=fake;hunter=2;Port=hunter3;Database=Shop", "Host=a;Password=[REDACTED];[REDACTED];Port=[REDACTED];Database=Shop")]
    [InlineData("Host=a;Pin=482;Code=48213", "Host=a;Pin=[REDACTED];Code=[REDACTED]")]
    [InlineData("Data Source=C:\\in;Extended Properties=&quot;text;HDR=Yes;FMT=Delimited&quot;", "Data Source=C:\\in;Extended Properties=&quot;text;HDR=Yes;FMT=Delimited&quot;")]
    [InlineData("Data Source=C:\\in;Extended Properties=&quot;text;Password=hunter2&quot;", "Data Source=C:\\in;Extended Properties=&quot;text;Password=[REDACTED]&quot;")]
    [InlineData("DSN=Shop;DBQ=C:\\a.mdb;DefaultDir=C:\\;DriverId=25;FIL=MS Access;MaxBufferSize=2048;PageTimeout=5", "DSN=Shop;DBQ=C:\\a.mdb;DefaultDir=C:\\;DriverId=25;FIL=MS Access;MaxBufferSize=2048;PageTimeout=5")]
    [InlineData("Data Source=shop.db;Version=3;BusyTimeout=5000", "Data Source=shop.db;Version=3;BusyTimeout=5000")]
    public void A_connection_string_keeps_its_harmless_parts(string value, string expected)
    {
        foreach (var form in (string[])["<add name=\"Shop\" connectionString=\"@\" providerName=\"System.Data.SqlClient\" />", "<setting name=\"ShopConnectionString\" serializeAs=\"String\"><value>@</value></setting>", "<add key=\"ShopConnectionString\" value=\"@\" />"])
        {
            var redacted = Redact("<configuration>" + form.Replace("@", value, StringComparison.Ordinal) + "</configuration>");
            redacted.Should().Be("<configuration>" + form.Replace("@", expected, StringComparison.Ordinal) + "</configuration>");
        }
    }

    [Fact]
    public void A_connection_string_under_another_name_is_searched_too() =>
        Redact("<configuration><appSettings><add key=\"Db\" value=\"Server=db;Database=Shop;User=sa;Password=hunter2-Correct\" /></appSettings></configuration>")
            .Should().Contain("Server=db;Database=Shop;User=sa;Password=[REDACTED]\"");

    [Fact]
    public void Harmless_settings_stay_as_they_are()
    {
        const string Text = """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <configSections>
                <section name="shop" type="System.Configuration.ClientSettingsSection, System, Version=2.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089" requirePermission="false" />
              </configSections>
              <appSettings>
                <add key="PasswordMinLength" value="8" />
                <add key="ShowPassword" value="1" />
                <add key="EncryptPassword" value="Y" />
                <add key="PassThrough" value="1" />
                <add name="Shop" passwordAttemptWindow="10" passwordStrengthRegularExpression="^a+$" />
                <add key="Folder" value="C:\Shop\in&amp;out" />
                <add key="Mode" value='a "b"' />
              </appSettings>
              <startup><supportedRuntime version="v4.0" sku=".NETFramework,Version=v4.8" /></startup>
              <runtime><assemblyIdentity name="Shop" publicKeyToken="b77a5c561934e089" culture="neutral" /></runtime>
            </configuration>
            """;
        Redact(Text).Should().Be(Text);
        const string Json = "\uFEFF{\n  // How much is written.\n  \"Logging\": { \"LogLevel\": { \"Default\": \"Information\" } },\n  \"Orders\": { \"MaxRows\": 500, },\n  \"ConnectionStrings\": { \"Shop\": \"Server=.;Database=Shop;Trusted_Connection=True\" }\n}\n";
        Redact(Json).Should().Be(Json);
    }

    [Theory]
    [InlineData("\"Mail\": { \"Password\": \"hunter2-Correct\", \"Port\": 25 }", "\"Mail\": { \"Password\": \"[REDACTED]\", \"Port\": 25 }")]
    [InlineData("\"ConnectionStrings\": { \"Shop\": \"Server=.;Password=hunter2-Correct;Database=Shop\" }", "\"ConnectionStrings\": { \"Shop\": \"Server=.;Password=[REDACTED];Database=Shop\" }")]
    [InlineData("\"ConnectionStrings\": { \"Queue\": \"hunter2-Correct\" }", "\"ConnectionStrings\": { \"Queue\": \"[REDACTED]\" }")]
    [InlineData("\"ConnectionStrings\": { \"Cache\": \"localhost:6379,password=hunter2\", \"Mongo\": { \"Value\": \"mongodb://db.shop.test:27017\" } }", "\"ConnectionStrings\": { \"Cache\": \"localhost:6379,password=[REDACTED]\", \"Mongo\": { \"Value\": \"mongodb://db.shop.test:27017\" } }")]
    [InlineData("\"ConnectionStrings\": { \"Password\": \"localhost:6379\" }, \"Secret\": \"Server=db;Database=hunter\"", "\"ConnectionStrings\": { \"Password\": \"[REDACTED]\" }, \"Secret\": \"[REDACTED]\"")]
    [InlineData("\"Password\": \"hunter\\nfake\"", "\"Password\": \"[REDACTED]\"")]
    [InlineData("\"ConnectionStrings\": { \"Shop\": \"tcp:db.shop.test,1433\" }, \"Password\": \"tcp:db.shop.test,1433\"", "\"ConnectionStrings\": { \"Shop\": \"tcp:db.shop.test,1433\" }, \"Password\": \"[REDACTED]\"")]
    [InlineData("\"Pin\": 48291", "\"Pin\": 0")]
    [InlineData("\"a\": 1 // \"Password\": \"hunter2-Correct\"", "\"a\": 1 // \"Password\": \"[REDACTED]\"")]
    [InlineData("/* \"Password\": \"hunter2-Correct\",\n */ \"a\": 1", "/* \"Password\": \"[REDACTED]\",\n */ \"a\": 1")]
    [InlineData("\"stored-hunter-41\": 1", "\"REDACTED_SECRET\": 1")]
    public void Credentials_in_json_are_hidden_and_the_rest_stays(string text, string expected) =>
        Redact($"{{\n{text}\n}}").Should().Be($"{{\n{expected}\n}}");

    /// <summary>A file with a text like a connection string in it is still a file, whatever comes before that text.</summary>
    [Fact]
    public void A_json_file_with_a_connection_string_is_not_read_as_one()
    {
        string[] members =
        [
            "\"Password\":\"hunter2abc\"", "\"Pin\":\"hunter\"", "\"Token\":[\"hunter123456\"]", "\"Folder\":\"C:/in;x=1\"",
            "\"ConnectionStrings\":{\"Shop\":\"Server=db;Database=Shop\"}",
        ];
        foreach (var order in Orders(members))
        {
            foreach (var (start, end) in new[] { ("{", "}"), ("\uFEFF {", "}"), ("// Password=x\n{", "}"), ("/* a */{", "}"), ("{", ""), ("{", ",,}"), ("[{", "}]") })
            {
                var redacted = Redact(start + string.Join(",\n", order) + end);
                redacted.Should().NotContain("hunter").And.Contain("Server=db;Database=Shop\"");
                redacted.Split('\n').Should().HaveCount(start.Split('\n').Length + order.Length - 1);
            }
        }
    }

    /// <summary>.NET cannot load such a file, so nothing after the damage is worth the risk.</summary>
    [Theory]
    [InlineData("{\"a\":", "{\"a\":")]
    [InlineData("{\"a\" ", "")]
    [InlineData("{ x ", "")]
    [InlineData("", "")]
    [InlineData("// x\n\"a\": 1,", "")]
    [InlineData("{\"Server\": \"db\" \"a\": 1,", "{\"Server\": \"db\"")]
    public void What_follows_the_damage_in_a_json_file_is_hidden(string start, string kept)
    {
        ArgumentNullException.ThrowIfNull(start);
        var text = start + "\"Password\":\"hunter2abc\",\n\"Token\":[\"hunter123456\"],\n\"Secret\":{\"x\":\"hunter\"},\n\"Shop\":\"Server=db;Database=Shop\"}";
        var redacted = Redact(text);
        redacted.Should().StartWith(kept).And.NotContain("hunter").And.EndWith("[REDACTED]");
        redacted.Split('\n').Should().HaveSameCount(text.Split('\n'));
    }

    [Fact]
    public void An_xml_file_with_a_connection_string_is_not_read_as_one()
    {
        string[] members = ["key=\"Password\" value=\"hunter2abc\"", "key=\"Pin\" value=\"hunter\"", "key=\"Folder\" value=\"C:/in;x=1\"", "key=\"Shop\" value=\"Server=db;Database=Shop\""];
        foreach (var order in Orders(members))
        {
            foreach (var (start, end) in new[] { ("<c>", "</c>"), ("<c>", ""), ("\uFEFF<c><", "</c>") })
                Redact(start + string.Join('\n', order.Select(m => $"<add {m} />")) + end).Should().NotContain("hunter").And.Contain("Server=db;Database=Shop\"");
        }
    }

    private static IEnumerable<string[]> Orders(string[] items) => items.Length <= 1
        ? [items]
        : items.SelectMany((item, at) => Orders([.. items[..at], .. items[(at + 1)..]]).Select(rest => (string[])[item, .. rest]));

    [Fact]
    public void A_setting_that_holds_json_is_not_read_as_a_connection_string()
    {
        const string Json = "{'Password':'hunter2abc','Token':['hunter123456'],'Shop':'Server=db;Database=Shop'}";
        foreach (var name in new[] { "Data", "ShopConnectionString" })
            Redact($"<configuration><add key=\"{name}\" value=\"{Json.Replace("'", "&quot;", StringComparison.Ordinal)}\" /></configuration>").Should().NotContain("hunter");
    }

    [Theory]
    [InlineData("PasswordThrough")]
    [InlineData("PasswordExpression")]
    [InlineData("SecretWindow")]
    public void A_name_that_only_seems_to_describe_a_secret_does_not_free_its_value(string name) =>
        Redact($"<configuration><add key=\"{name}\" value=\"hunter1A2b\" /></configuration>").Should().NotContain("hunter");

    [Theory]
    [InlineData("Server=db;Password=a;Name=hunter", "Server=db;Password=[REDACTED];[REDACTED]")]
    [InlineData("Server=db;Password=a;New=hunter;Schema=hunter", "Server=db;Password=[REDACTED];[REDACTED];[REDACTED]")]
    [InlineData("Server=db;Password=a;ServiceName=hunter;sslHost=hunter", "Server=db;Password=[REDACTED];[REDACTED];[REDACTED]")]
    [InlineData("Server={a;Password=hunter};Database=Shop", "Server=[REDACTED];Database=Shop")]
    [InlineData("Server=db;Password=a;hunterPasswordThrough=x;SecretWindow=true;Database=Shop", "Server=db;Password=[REDACTED];[REDACTED];[REDACTED];Database=Shop")]
    [InlineData("Name=hunter;Server=db;PasswordThrough=hunter;Pin=5", "Name=[REDACTED];Server=db;PasswordThrough=[REDACTED];Pin=[REDACTED]")]
    [InlineData("cache:6379,password=a,name=shop,serviceName=main", "cache:6379,password=[REDACTED],name=shop,serviceName=main")]
    public void Only_a_list_for_Redis_has_the_names_of_Redis(string value, string expected)
    {
        ArgumentNullException.ThrowIfNull(value);
        // Without a name that says what it is, a list for Redis is searched as text.
        foreach (var name in value.StartsWith("cache", StringComparison.Ordinal) ? ["ShopConnectionString"] : (string[])["ShopConnectionString", "Db"])
        {
            Redact($"<configuration><add name=\"{name}\" value=\"{value}\" /></configuration>")
                .Should().Be($"<configuration><add name=\"{name}\" value=\"{expected}\" /></configuration>");
        }
    }

    [Fact]
    public void Hidden_text_keeps_its_lines()
    {
        const string Key = "-----BEGIN RSA PRIVATE KEY-----\nMIIEfake0hunter\nMIIEfake1hunter\n-----END RSA PRIVATE KEY-----";
        var stored = new TrafficRedactor([new("CERT", "first-hunter\r\nsecond-hunter\r\nthird-hunter")]);
        foreach (var (text, kind) in new[]
        {
            ($"<configuration>\n<add key=\"Cert\" value=\"{Key}\" />\n<last/>\n</configuration>", "settings"),
            ($"<configuration>\n<cert>\n{Key}\n</cert>\n<last/>\n</configuration>", "settings"),
            ("<configuration>\n<password>\nhunter one\nhunter two\n</password>\n<last/>\n</configuration>", "settings"),
            ("<configuration>\n<a>first-hunter\nsecond-hunter\nthird-hunter</a>\n<last/>\n</configuration>", "settings"),
            ("class A {\n/* first-hunter\nsecond-hunter\nthird-hunter */\nint last;\n}", "source"),
        })
        {
            var redacted = stored.RedactFound(kind, text);
            redacted.Should().NotContain("hunter");
            redacted.Split('\n').Should().HaveSameCount(text.Split('\n'));
            Array.FindIndex(redacted.Split('\n'), l => l.Contains("last", StringComparison.Ordinal)).Should().Be(Array.FindIndex(text.Split('\n'), l => l.Contains("last", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public void A_verbatim_text_over_several_lines_is_searched_to_its_end() =>
        _redactor.RedactFound("source", "var a = @\"C:\\\";\nvar s = $@\"Server=db;\nPassword=\"\"hunter2 fake\"\";\nPwd=hunter3-fake\";\nvar b = \"token\";")
            .Should().NotContain("hunter").And.StartWith("var a = @\"C:\\\";\nvar s = $@\"Server=db;\nPassword=").And.EndWith("\";\nvar b = \"token\";");

    /// <summary>Objective-C writes a quote in <c>@"..."</c> with a backslash, and C# writes it twice.</summary>
    [Theory]
    [InlineData("x = @\"say \\\"password=hunter2x\\\"\";")]
    [InlineData("s=@\"{\\\"password\\\":\\\"hunter2x\\\"}\"")]
    [InlineData("f(@\"a\\\"\", \"password=hunter2x\");")]
    public void A_text_of_Objective_C_ends_where_that_language_ends_it(string code)
    {
        _redactor.RedactFound("code", code).Should().NotContain("hunter").And.Contain("REDACTED");
        NativeFacts.RedactCode(code).Should().NotContain("hunter");
    }

    [Fact]
    public void Verbatim_texts_are_read_as_such_in_CSharp_only()
    {
        const string Code = "a(@\"C:\\\", \"key\", @\"x\nPwd=hunter3-fake\");";
        _redactor.RedactFound("source", Code).Should().Be("a(@\"C:\\\", \"key\", @\"x\nPwd=[REDACTED]\");");
        _redactor.RedactFile("a.cs", Code).Should().NotContain("hunter");
        _redactor.RedactFound("code", Code).Should().Be(Code);
    }

    [Theory]
    [InlineData("[\n}")]
    [InlineData("({)]}")]
    [InlineData("}[}password = \"hunter2-Correct\"; ({]")]
    public void Brackets_without_a_partner_are_no_problem(string code) =>
        _redactor.RedactFound("code", code + "\npassword = \"hunter2-Correct\";").Should().NotContain("hunter").And.StartWith(code[..2]);

    [Fact]
    public void Hostile_settings_take_linear_time() => LinearTime.Check(
        "<add connectionString=\"Server=a;Password='",
        text => Redact(text));

    /// <summary>The value of a harmless part goes on to the next ";", and can have another name in it.</summary>
    [Theory]
    [InlineData("Server=db,Password=hunter2abc;Database=Shop", "Server=db,Password=[REDACTED];Database=Shop")]
    [InlineData("Server=db&Password = hunter2abc;Database=Shop", "Server=db&Password = [REDACTED];Database=Shop")]
    [InlineData("Server=db\nToken =hunter;zebra", "Server=db\nToken =[REDACTED];[REDACTED]")]
    [InlineData("Initial Catalog = Shop,Token\t=\thunter|zebra|Secret : hunter;zebra", "Initial Catalog = Shop,Token\t=\t[REDACTED];[REDACTED]")]
    [InlineData("Database=db,Pwd={hunter;zebra},Pwd=hunter2abc", "Database=db,Pwd=[REDACTED];[REDACTED]")]
    [InlineData("Password=hunter2abc;Server=db&Token : hunter;zebra|Access Key=zebra99x", "Password=[REDACTED];Server=db&Token : [REDACTED];[REDACTED]")]
    [InlineData("Server=db,Password=ab;hunter) Token=zebra", "Server=db,Password=[REDACTED];[REDACTED]")]
    [InlineData("Server=db,Password=ab;hunterPin\tToken=zebra", "Server=db,Password=[REDACTED];[REDACTED]")]
    [InlineData("Server=db,Password=ab;hunterPwd!=zebra", "Server=db,Password=[REDACTED];[REDACTED]")]
    [InlineData("Server=db,Password=ab;Token=zebra;Access Key=zebra", "Server=db,Password=[REDACTED];Token=[REDACTED];Access Key=[REDACTED]")]
    [InlineData("Token=a;Server=db'),r.password='ab;hunterPwd=zebra;Database=Shop", "Token=[REDACTED];Server=db'),r.password='[REDACTED];[REDACTED];Database=Shop")]
    [InlineData("Server=tcp:db.shop.test,1433;Database=Shop", "Server=tcp:db.shop.test,1433;Database=Shop")]
    public void A_secret_in_the_value_of_another_part_is_hidden(string text, string expected)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(expected);
        var redactor = new TrafficRedactor();
        redactor.RedactFound("settings", $"<c><!-- {text} --></c>").Should().Be($"<c><!-- {expected} --></c>");
        redactor.RedactFound("settings", JsonSerializer.Serialize(new { a = text })).Should().NotContain("hunter").And.NotContain("zebra");
    }

    [Theory]
    [InlineData("Server=a,b=c;")]
    [InlineData("a:b,c = d,")]
    [InlineData("Password=a;")]
    [InlineData("&Token : a b")]
    public void Names_in_the_values_of_parts_take_linear_time(string part) =>
        LinearTime.Check(count => "Server=a" + string.Concat(Enumerable.Repeat(part, count)), 5_000, text => new TrafficRedactor().RedactFound("settings", text));
}
