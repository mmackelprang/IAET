using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Export;
using Prybar.Specification.Facts;
using Prybar.Tests.Probes;

namespace Prybar.Specification.Tests;

public sealed class SettingsFactsTests
{
    private const string Config = """
        <?xml version="1.0" encoding="utf-8"?>
        <configuration>
          <configSections>
            <section name="shop" type="Shop.Section, Shop" />
          </configSections>
          <connectionStrings>
            <clear />
            <add name="Shop" connectionString="Server=db.shop.test;Database=Shop;Trusted_Connection=True"
                 providerName="System.Data.SqlClient" />
          </connectionStrings>
          <appSettings>
            <add key="PageSize" value="50" />
            <!-- <add key="Old" value="1" /> -->
            <add key="Greeting" value="a &lt; b" />
          </appSettings>
          <startup>
            <supportedRuntime version="v4.0" sku=".NETFramework,Version=v4.7.2" />
          </startup>
          <shop><add key="PageSize" value="7" /></shop>
          <applicationSettings>
            <ShopFill.Properties.Settings>
              <setting name="Folder" serializeAs="String">
                <value>C:\Orders</value>
              </setting>
              <setting name="Mails" serializeAs="Xml">
                <value>
                  <ArrayOfString>
                    <string>a@shop.test</string>
                    <string>b@shop.test</string>
                  </ArrayOfString>
                </value>
              </setting>
            </ShopFill.Properties.Settings>
          </applicationSettings>
          <userSettings>
            <ShopFill.Properties.Settings>
              <setting name="Folder" serializeAs="String"><value /></setting>
            </ShopFill.Properties.Settings>
          </userSettings>
        </configuration>
        """;

    private static FoundFacts Extract(string text, params int[] changed) => ExtractFrom("ShopFill.exe.config", text, changed);

    private static FoundFacts Json(string text, params int[] changed) => ExtractFrom("appsettings.json", text, changed);

    private static FoundFacts ExtractFrom(string name, string text, int[] changed) =>
        SettingsFacts.Extract(new EvidenceFile($"settings/{name}", "ShopFill", "original", "copy", SourceSamples.Sha, changed), text.ReplaceLineEndings("\n"));

    private static string InConfig(string content) => $"<configuration>\n{content}\n</configuration>";

    [Fact]
    public void The_facts_of_a_config_file_are_complete()
    {
        var found = Extract(Config);

        found.Facts.Select(f => (f.Subject, f.Value, f.Line)).Should().Equal(
            ("connectionStrings:Shop", "Data Source=db.shop.test; Initial Catalog=Shop; Integrated Security=True", 8),
            ("connectionStrings:Shop:providerName", "System.Data.SqlClient", 8),
            ("appSettings:PageSize", "50", 12),
            ("appSettings:Greeting", "a < b", 14),
            ("startup:supportedRuntime", "v4.0 .NETFramework,Version=v4.7.2", 17),
            ("applicationSettings:ShopFill.Properties.Settings:Folder", @"C:\Orders", 22),
            ("applicationSettings:ShopFill.Properties.Settings:Mails", "a@shop.test; b@shop.test", 25),
            ("userSettings:ShopFill.Properties.Settings:Folder", "", 37));
        found.Facts.Should().OnlyContain(f => f.Kind == FactKind.Setting && f.Evidence == EvidenceKind.Observation && f.Id.Length == 0
            && f.File == "settings/ShopFill.exe.config" && f.Sha256 == SourceSamples.Sha);
        var lines = Config.ReplaceLineEndings("\n").Split('\n');
        found.Facts.Should().OnlyContain(f => f.Quote == lines[f.Line - 1].Trim());
        found.Facts[6].Limitations.Should().Equal(SettingsFacts.PartsLimit);
        found.Facts[7].Limitations.Should().Equal(SettingsFacts.UserLimit);
        found.Facts.Take(6).Should().OnlyContain(f => f.Limitations.Count == 0);
        found.Notes.Should().Equal("settings/ShopFill.exe.config: it also has sections that were not read: shop (line 19).");
    }

    [Fact]
    public void The_facts_of_an_appsettings_file_are_complete()
    {
        var found = Json("""
            {
              // where the orders are
              "ConnectionStrings": { "Shop": "Server=.;Database=Shop" },
              "Logging": {
                "Level":
                  "Debug", "Max": 1.50
              },
              "Hosts": [ "a.shop.test", { "Name": "b", "Port": 80 } ],
              "Dry": true, "Mail": null, "Empty": [], "None": {},
            }
            """);

        found.Facts.Select(f => (f.Subject, f.Value, f.Line)).Should().Equal(
            ("ConnectionStrings:Shop", "Data Source=.; Initial Catalog=Shop", 3),
            ("Logging:Level", "Debug", 5), ("Logging:Max", "1.50", 6),
            ("Hosts:0", "a.shop.test", 8), ("Hosts:1:Name", "b", 8), ("Hosts:1:Port", "80", 8),
            ("Dry", "true", 9), ("Mail", "null", 9), ("Empty", "[]", 9), ("None", "{}", 9));
        found.Facts[1].Quote.Should().Be("\"Level\":");
        found.Facts.Should().OnlyContain(f => f.Kind == FactKind.Setting && f.Evidence == EvidenceKind.Observation && f.Limitations.Count == 0);
        found.Notes.Should().BeEmpty();
    }

    [Fact]
    public void A_setting_with_a_hidden_value_is_named_without_its_value()
    {
        var xml = Extract(InConfig("""
            <appSettings>
            <add key="Pin" value="[REDACTED]" />
            <add key="Size" value="5" /><add key="Key" value="[REDACTED]" />
            <add key="Max"
                 value="0"
                 />
            <add key="Rows" value="0" />
            </appSettings>
            <applicationSettings><S><setting name="Token">
            <value>
            0</value></setting>
            <setting name="Count"><value>3</value></setting></S></applicationSettings>
            """), 3, 4, 7, 12);

        xml.Of(FactKind.Setting).Should().Equal(
            ("appSettings:Pin", "hidden"), ("appSettings:Size", "hidden"), ("appSettings:Key", "hidden"), ("appSettings:Max", "hidden"), ("appSettings:Rows", "0"),
            ("applicationSettings:S:Token", "hidden"), ("applicationSettings:S:Count", "3"));
        xml.Facts.Where(f => f.Value == "hidden").Should().OnlyContain(f => f.Limitations.Contains(SettingsFacts.HiddenLimit));
        xml.Facts.Single(f => f.Subject == "appSettings:Max").Line.Should().Be(5);

        var json = Json("{\n\"MaxRows\": 500,\n\"Pin\": 0,\n\"Code\":\n0,\n\"Rows\": 0\n}", 3, 5);
        json.Of(FactKind.Setting).Should().Equal(("MaxRows", "500"), ("Pin", "hidden"), ("Code", "hidden"), ("Rows", "0"));
    }

    [Theory]
    [InlineData("Data Source=db;Initial Catalog=Shop;User ID=sa;Password=[REDACTED]", null, "Data Source=db; Initial Catalog=Shop; User ID=sa; Password=hidden")]
    [InlineData("server = db ; pwd=[REDACTED];[REDACTED];Integrated Security=SSPI;", null, "Data Source=db; pwd=hidden; hidden; Integrated Security=SSPI")]
    [InlineData("Server=db;Password=&quot;[REDACTED]&quot;;Application Name='a;b'", null, "Data Source=db; Password=hidden; Application Name='a;b'")]
    [InlineData("Driver={SQL Server};Server=db;Pwd=[REDACTED]", null, "Driver={SQL Server}; Server=db; Pwd=hidden")]
    [InlineData("Server=db;Database=Shop;Pwd=[REDACTED]", "MySql.Data.MySqlClient", "Server=db; Database=Shop; Pwd=hidden")]
    [InlineData("metadata=res://*/Shop.csdl;provider=System.Data.SqlClient;provider connection string=&quot;server=db;password=[REDACTED]&quot;", "System.Data.EntityClient",
        "metadata=res://*/Shop.csdl; provider=System.Data.SqlClient; provider connection string=(Data Source=db; password=hidden)")]
    [InlineData("metadata=res://*/Shop.csdl;provider=MySql.Data.MySqlClient;provider connection string='server=db;database=Shop;password=[REDACTED]'", "System.Data.EntityClient",
        "metadata=res://*/Shop.csdl; provider=MySql.Data.MySqlClient; provider connection string=(server=db; database=Shop; password=hidden)")]
    [InlineData("Host=db;Database=Shop;Username=ann;Password=[REDACTED]", null, "Host=db; Database=Shop; Username=ann; Password=hidden")]
    [InlineData("Database=C:\\d\\s.fdb;User=ann;Password=[REDACTED]", null, "Database=C:\\d\\s.fdb; User=ann; Password=hidden")]
    [InlineData("Server=db;Database=Shop;Uid=ann;Pwd=[REDACTED];Connect Timeout=5", null, "Data Source=db; Initial Catalog=Shop; Uid=ann; Pwd=hidden; Connect Timeout=5")]
    [InlineData("Server=db;Database={a;Password=[REDACTED]", "System.Data.SqlClient", "Data Source=db; Initial Catalog={a; Password=hidden")]
    [InlineData("Server=db;Uid={a;b};Pwd=[REDACTED]", "System.Data.Odbc", "Server=db; Uid={a;b}; Pwd=hidden")]
    [InlineData("[REDACTED]", null, "hidden")]
    [InlineData("Server=db;Password='[REDACTED]", null, "hidden")]
    [InlineData("Server=db;rest;Password=[REDACTED]", null, "hidden")]
    public void A_connection_string_names_its_parts_that_are_not_hidden(string connection, string? provider, string expected)
    {
        var name = provider is null ? "" : $"providerName=\"{provider}\"";
        var found = Extract(InConfig($"<connectionStrings>\n<add name=\"Shop\" connectionString=\"{connection}\" {name} />\n</connectionStrings>"), 3);

        var fact = found.Facts.Single(f => f.Subject == "connectionStrings:Shop");
        fact.Value.Should().Be(expected);
        fact.Limitations.Should().Equal(SettingsFacts.HiddenLimit);
    }

    [Fact]
    public void A_connection_string_among_other_settings_names_its_parts_too()
    {
        Extract(InConfig("<appSettings><add key=\"Db\" value=\"Server=db;Database=Shop;Password=[REDACTED]\" /></appSettings>"), 2)
            .Of(FactKind.Setting).Should().Equal(("appSettings:Db", "Data Source=db; Initial Catalog=Shop; Password=hidden"));
        Json("{ \"ConnectionStrings\": { \"Shop\": \"Server=db;Password=[REDACTED]\" }, \"Pin\": 0 }", 1)
            .Of(FactKind.Setting).Should().Equal(("ConnectionStrings:Shop", "Data Source=db; Password=hidden"), ("Pin", "hidden"));
    }

    /// <summary>Hides the credentials of a file as its copy does, and reads the facts from the result.</summary>
    private static (string Copy, FoundFacts Found) FromOriginal(string name, string text)
    {
        var copy = new TrafficRedactor().RedactFound("settings", text);
        var (before, after) = (text.Split('\n'), copy.Split('\n'));
        after.Should().HaveSameCount(before);
        return (copy, ExtractFrom(name, copy, [.. Enumerable.Range(1, before.Length).Where(n => before[n - 1] != after[n - 1])]));
    }

    private static IEnumerable<string[]> Orders(string[] items) => items.Length <= 1
        ? [items]
        : items.SelectMany((item, at) => Orders([.. items[..at], .. items[(at + 1)..]]).Select(rest => (string[])[item, .. rest]));

    [Fact]
    public void The_order_of_the_names_does_not_change_what_is_hidden()
    {
        string[] members =
        [
            "\"Password\":\"hunter2abc\"", "\"Pin\":\"hunter\"", "\"Token\":[\"hunter123456\"]", "\"Rows\":5",
            "\"ConnectionStrings\":{\"Shop\":\"Server=db;Database=Shop\"}",
        ];
        foreach (var order in Orders(members))
        {
            var (copy, found) = FromOriginal("appsettings.json", $"{{{string.Join(",\n", order)}}}");
            copy.Should().NotContain("hunter");
            found.Of(FactKind.Setting).Should().BeEquivalentTo(
                [("Password", "hidden"), ("Pin", "hidden"), ("Token:0", "hidden"), ("Rows", "5"), ("ConnectionStrings:Shop", "Data Source=db; Initial Catalog=Shop")]);

            foreach (var damaged in new[] { $"{{{string.Join(",\n", order)}", $"{{\"a\" {string.Join(",\n", order)}}}", string.Join(",\n", order) + "}" })
            {
                (copy, found) = FromOriginal("appsettings.json", damaged);
                copy.Should().NotContain("hunter");
                found.Facts.Should().BeEmpty();
                found.Notes.Should().ContainSingle();
            }
        }
    }

    [Theory]
    [InlineData("Host=db;Database=Shop;Username=ann")]
    [InlineData("User=ann;Database=C:/d/s.fdb")]
    public void A_connection_string_in_json_that_is_not_for_SQL_Server_keeps_its_names(string connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Json($"{{\"ConnectionStrings\": {{ \"Shop\": \"{connection}\" }}}}")
            .Of(FactKind.Setting).Should().Equal(("ConnectionStrings:Shop", connection.Replace(";", "; ", StringComparison.Ordinal)));
    }

    [Fact]
    public void An_address_is_no_connection_string() =>
        Extract(InConfig("<appSettings><add key=\"Mail\" value=\"address=ann@shop.test;password=[REDACTED]\" /></appSettings>"), 2)
            .Of(FactKind.Setting).Should().Equal(("appSettings:Mail", "hidden"));

    [Fact]
    public void A_text_in_json_that_looks_like_another_value_is_in_quotes() =>
        Json("""{"A": null, "B": "null", "C": true, "D": "true", "E": "false", "F": "[]", "G": "{}", "H": "yes"}""").Facts.Select(f => f.Value)
            .Should().Equal("null", "\"null\"", "true", "\"true\"", "\"false\"", "\"[]\"", "\"{}\"", "yes");

    [Fact]
    public void A_removed_setting_whose_name_is_hidden_has_a_note()
    {
        var found = Extract(InConfig("<appSettings>\n<add key=\"A\" value=\"1\" />\n<remove key=\"[REDACTED]\" />\n</appSettings>"), 4);

        found.Of(FactKind.Setting).Should().Equal(("appSettings:A", "1"));
        found.Notes.Should().Equal("settings/ShopFill.exe.config: it removes settings whose names are hidden, so one of the settings before them may not count (line 4).");
    }

    [Theory]
    [InlineData("<?xml version=\"1.0\"?>\n<!-- <!DOCTYPE a> -->\n<!DOCTYPE configuration>\n<configuration />", 3)]
    [InlineData("<!--\n<!DOCTYPE a>\n--><?a <!DOCTYPE b>\n?>\n <!DOCTYPE configuration><configuration />", 5)]
    public void The_line_of_a_document_type_is_not_that_of_a_comment(string text, int line) =>
        Extract(text).Notes.Should().ContainSingle().Which.Should().Contain($"a document type definition (line {line})");

    [Fact]
    public void An_external_entity_is_not_read()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "words from another file");
            var found = Extract($"<?xml version=\"1.0\"?>\n<!DOCTYPE configuration [ <!ENTITY other SYSTEM \"{new Uri(path)}\"> ]>\n{InConfig("<appSettings><add key=\"A\" value=\"1\" /><add key=\"B\" value=\"&other;\" /></appSettings>")}");

            found.Facts.Should().BeEmpty();
            found.Notes.Should().Equal("settings/ShopFill.exe.config: it has a document type definition (line 2), which can name other files. Prybar does not read one, so there are no facts from this file.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Another_file_that_the_settings_name_has_a_note()
    {
        var found = Extract(InConfig("""
            <appSettings file="user.config">
            <add key="A" value="1" />
            </appSettings>
            <connectionStrings configSource="db.config" />
            <runtime><assemblyBinding xmlns="urn:schemas-microsoft-com:asm.v1"><linkedConfiguration href="file://shop.config" /></assemblyBinding></runtime>
            <applicationSettings configProtectionProvider="Rsa"><EncryptedData /></applicationSettings>
            """));

        found.Of(FactKind.Setting).Should().Equal(("appSettings:A", "1"));
        found.Facts[0].Limitations.Should().Equal(SettingsFacts.OtherFileLimit);
        found.Notes.Should().BeEquivalentTo(
            "settings/ShopFill.exe.config: it also takes settings from user.config, which was not read (line 2).",
            "settings/ShopFill.exe.config: it also takes settings from db.config, which was not read (line 5).",
            "settings/ShopFill.exe.config: it also takes settings from file://shop.config, which was not read (line 6).",
            "settings/ShopFill.exe.config: the section applicationSettings is encrypted, so its settings are not known (line 7).",
            "settings/ShopFill.exe.config: it also has sections that were not read: runtime (line 6).");
    }

    [Fact]
    public void A_setting_that_is_set_twice_or_removed_is_not_stated_as_certain()
    {
        var found = Extract(InConfig("""
            <appSettings>
            <add key="A" value="1" />
            <add key="B" value="1" />
            <clear />
            <add key="B" value="2" />
            <add key="C" value="3" />
            <add key="D" value="4" />
            <remove key="c" />
            <add key="d" value="5" />
            <add key="E" />
            </appSettings>
            <startup><supportedRuntime version="v4.0" /><supportedRuntime version="v2.0.50727" /></startup>
            """));

        found.Of(FactKind.Setting).Should().Equal(("appSettings:B", "2"), ("appSettings:D", "4"), ("appSettings:d", "5"), ("startup:supportedRuntime", "v4.0"), ("startup:supportedRuntime", "v2.0.50727"));
        found.Facts.Select(f => string.Join('|', f.Limitations)).Should().Equal("", SettingsFacts.TwiceLimit, SettingsFacts.TwiceLimit, "Choice 1 of 2. The first is preferred.", "Choice 2 of 2. The first is preferred.");
        found.Notes.Should().BeEquivalentTo(
            "settings/ShopFill.exe.config: settings that the file removes again were left out (line 5, 9).",
            "settings/ShopFill.exe.config: settings without a name or a value were left out (line 11).");

        Json("{\"A\": 1, \"a\": 2}").Facts.Should().HaveCount(2).And.OnlyContain(f => f.Limitations.Contains(SettingsFacts.TwiceLimit));
    }

    [Theory]
    [InlineData("<clear />")]
    [InlineData("<remove name=\"Shop\" />")]
    public void A_removed_connection_string_takes_its_provider_with_it(string removal)
    {
        var found = Extract(InConfig($"<connectionStrings><add name=\"Shop\" connectionString=\"Server=db\" providerName=\"System.Data.SqlClient\" />{removal}</connectionStrings>"));

        found.Facts.Should().BeEmpty();
        found.Notes.Should().Equal("settings/ShopFill.exe.config: settings that the file removes again were left out (line 2).");
    }

    [Theory]
    [InlineData("a.config", "<configuration>\n<appSettings><add key=\"A\" value=\"1\" />\n</configuration>", "it cannot be parsed as XML (line 3), so there are no facts from it.")]
    [InlineData("a.config", "", "it cannot be parsed as XML (line 1), so there are no facts from it.")]
    [InlineData("a.json", "{\n\"A\": 1,\n\"B\": }", "it cannot be parsed as JSON (line 3), so there are no facts from it.")]
    [InlineData("a.json", "{\"A\": 1, \"B\": \"\\ud800\"}", "it has a text that is not valid, so there are no facts from it.")]
    [InlineData("a.json", "[1]", "its content is not an object with names, so there are no facts from it.")]
    public void A_file_that_cannot_be_read_has_one_note(string name, string text, string note)
    {
        ArgumentNullException.ThrowIfNull(text);
        var found = ExtractFrom(name, text, []);

        found.Facts.Should().BeEmpty();
        found.Notes.Should().Equal($"settings/{name}: {note}");
    }

    [Fact]
    public void A_name_that_is_hidden_or_very_long_gives_no_fact()
    {
        var longName = new string('n', SettingsList.MaxSubject);
        var found = Extract(InConfig($"<appSettings>\n<add key=\"[REDACTED]\" value=\"1\" />\n<add key=\"{longName}\" value=\"1\" />\n</appSettings>"), 3);

        found.Facts.Should().BeEmpty();
        found.Notes.Should().HaveCount(2);
        Json($"{{\"{longName}\": {{\"A\": 1}}}}").Facts.Should().BeEmpty();
    }

    [Fact]
    public void The_quote_from_a_long_line_starts_at_the_setting()
    {
        var settings = string.Concat(Enumerable.Range(0, 100).Select(n => $"<add key=\"Größe{n}\" value=\"{n}\" />"));
        var xml = Extract(InConfig($"<appSettings>{settings}</appSettings>")).Facts[70];
        xml.Quote.Should().StartWith("<add key=\"Größe70\"").And.HaveLength(SettingsList.MaxQuote);

        var json = Json($"{{{string.Join(',', Enumerable.Range(0, 100).Select(n => $"\"Größe{n}\": {n}"))}}}").Facts[70];
        json.Quote.Should().StartWith("\"Größe70\": 70");
        json.Quote.Length.Should().BeLessThanOrEqualTo(SettingsList.MaxQuote);
    }

    [Theory]
    [InlineData("<a>")]
    [InlineData("<add key=\"A\" value=\"1\" /><clear />")]
    [InlineData("<add key=\"A\" value=\"1\" />")]
    [InlineData("<add key=\"A\"\n value=\"1\" />\n")]
    [InlineData("<add key=\"A\" value=\"[REDACTED]\" /><remove key=\"A\" />")]
    public void Large_xml_is_read_in_linear_time(string part) =>
        LinearTime.Check(size => InConfig($"<appSettings>{string.Concat(Enumerable.Repeat(part, size))}</appSettings>"), 20_000, text => Extract(text, 2));

    [Fact]
    public void Many_names_and_sections_are_read_in_linear_time()
    {
        LinearTime.Check(size => InConfig($"<appSettings>{string.Concat(Enumerable.Range(0, size).Select(n => $"<add key=\"K{n}\" value=\"{n}\" />"))}</appSettings>"), 20_000, text => Extract(text));
        LinearTime.Check(size => InConfig(string.Concat(Enumerable.Range(0, size).Select(n => $"<s{n} configSource=\"f{n}\" />\n"))), 20_000, text => Extract(text));
        LinearTime.Check(size => InConfig($"<applicationSettings><{new string('n', size)}>{string.Concat(Enumerable.Repeat("<setting name=\"A\"><value>1</value></setting>", size / 10))}</{new string('n', size)}></applicationSettings>"), 40_000, text => Extract(text));
        LinearTime.Check(size => InConfig($"<appSettings><add {string.Concat(Enumerable.Range(0, size).Select(n => $"a{n}=\"\" "))} /></appSettings>"), 20_000, text => Extract(text));
        LinearTime.Check(size => InConfig($"<connectionStrings><add name=\"A\" connectionString=\"{string.Concat(Enumerable.Repeat("Server={a}};", size))}\" /></connectionStrings>"), 20_000, text => Extract(text));
    }

    [Fact]
    public void Large_json_is_read_in_linear_time()
    {
        LinearTime.Check(size => string.Concat(Enumerable.Repeat("{\"a\":", size)), 20_000, text => Json(text));
        LinearTime.Check(size => new string('[', size), 50_000, text => Json(text));
        LinearTime.Check(size => $"{{{string.Join(',', Enumerable.Range(0, size).Select(n => $"\"K{n}\":{n}"))}}}", 20_000, text => Json(text));
        LinearTime.Check(size => $"{{\"{new string('n', size)}\":{{{string.Join(',', Enumerable.Range(0, size / 10).Select(n => $"\"K{n}\":{n}"))}}}}}", 40_000, text => Json(text));
        LinearTime.Check(size => $"{{\"a\":[{string.Join(",\n", Enumerable.Repeat("{}", size))}]}}", 20_000, text => Json(text, 2));
    }
}
