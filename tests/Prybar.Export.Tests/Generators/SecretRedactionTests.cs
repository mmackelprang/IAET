using System.Diagnostics;
using System.Text.RegularExpressions;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Export.Generators;
using Prybar.Native;

namespace Prybar.Export.Tests.Generators;

/// <summary>The values are invented. Some are put together from parts, so that secret scanners do not report this file.</summary>
public sealed class SecretRedactionTests
{
    private const string Mark = "[REDACTED]";

    public static TheoryData<string, string> Secrets => new()
    {
        { "client_secret=abcDEFghi", "abcDEFghi" },
        { "db_password=hunter", "hunter" },
        { "AWS_SECRET_ACCESS_KEY=wJalrXUtnFEMIK7MDENG", "wJalrXUtnFEMIK7MDENG" },
        { "dbPassword=letmein", "letmein" },
        { "Server=db;User Id=sa;Password=letmein;", "letmein" },
        { "passphrase=correcthorse", "correcthorse" },
        { "passphrase: horse77", "horse77" },
        { "access_token=abcdefgh", "abcdefgh" },
        { "AccountKey=abcdefgh==", "abcdefgh" },
        { """{"password":"open sesame"}""", "sesame" },
        { """{"user":"a", "client_secret" : "abc"}""", "abc" },
        { """{\"password\":\"hunter\"}""", "hunter" },
        { """{\"password\":\"hun\\\"ter\"}""", "ter\\" },
        { """{"password":"hun\"ter"}""", "ter\"" },
        { "password='open sesame'", "sesame" },
        { "<password>hunter</password>", "hunter" },
        { "https://x.test/a?key=abcdefgh&b=1", "abcdefgh" },
        { "https://x.test/a?b=1&auth=abcdefgh", "abcdefgh" },
        { "https://user:hunter@x.test/", "hunter" },
        { "-----BEGIN RSA PRIVATE KEY-----\nMIIEow\nAbCdEf012345678901234567890\n-----END RSA PRIVATE KEY-----", "AbCdEf0123" },
        { @"-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQEFAASC\nAbCdEf012345678901234567890", "AbCdEf0123" },
        { "key ghp" + "_abcdefghijklmnopqrstuvwxyz0123456789", "abcdefghij" },
        { "github" + "_pat_11ABCDEFG0abcdefghijkl_mnopqrstuvwxyz", "abcdefghij" },
        { "AIza" + "SyA1234567890abcdefghijklmnopqrstuv", "1234567890" },
        { "eyJ" + "hbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N", "dozjgNry" },
        { "xox" + "b-123456789012-abcdefghijkl", "abcdefghijkl" },
        { "sk" + "-abcdefghij0123456789abcd", "0123456789" },
        { "sk" + "-proj-abcdefghij_0123456789abcd", "0123456789" },
        { "AKIA" + "IOSFODNN7EXAMPLE", "IOSFODNN7" },
        { "Authorization: Bearer abcdefghijklmnop1234", "abcdefghijklmnop" },
        { "Authorization: Basic dXNlcjpwYXNzd29yZA==", "dXNlcjpwYXNz" },
        { "Invalid token: password=letmein", "letmein" },
        { "Credentials: password=letmein", "letmein" },
        { "secret: client_secret=abcdef", "abcdef" },
        { "password=%s token=abcdef", "abcdef" },
        { "Driver=x;Uid=sa;Pwd={hunter2};", "hunter2" },
        { "Pwd={open sesame};Database=x", "sesame" },
        { "password=%40dmin123", "dmin123" },
        { "password=%21Secret9", "Secret9" },
        { "password=none-of-1business", "business" },
        { "password=\"%s-hunter\"", "hunter" },
        { "<add key=\"Password\" value=\"hunter\"/>", "hunter" },
        { "<add key='DbPassword' value='open sesame' />", "sesame" },
        { "<add key=\\\"Password\\\" value=\\\"hunter\\\"/>", "hunter" },
        { "user=a&pass=hunter", "hunter" },
        { "aes_key=00112233445566778899aabbccddeeff", "8899aabb" },
        { "npm" + "_abcdefghijklmnopqrstuvwxyz0123456789", "abcdefghij" },
        { "SG" + ".abcdefghijklmnopqrstuv.ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789abcdefg", "ABCDEFGHIJ" },
        { "https://hooks.slack.com/" + "services/T00000000/B00000000/XXXXabcdefghXXXX", "abcdefgh" },
        { "password=ab&cd12", "cd12" },
        { "password=ab\\cd12", "cd12" },
        { "password=ab,cd12", "cd12" },
        { "password: letmein", "letmein" },
        { "password : letmein, user: bob", "letmein" },
        { "password: letmein;", "letmein" },
        { "signature=MEUCIQDx7Zk0Q2b8abcdefabcdef0123", "abcdefabcdef" },
        { "token=\"password=\\\"hunter\\\"\"", "hunter" },
        { "postgres://user:FAKE@ssw0rd@host/db", "ssw0rd" },
        { "https://user:FAKE/ter9@host/db", "ter9" },
        { "https://user:FAKE?ter#9@host/db", "ter#9" },
        { "https://proxy.test/https://user:FAKEpw@host/db", "FAKEpw" },
        { @"mongodb:\x2f\x2froot:FAKEmongo9@cluster.test/db", "FAKEmongo9" },
        { @"mongodb:\057\057root:FAKEmongo9@cluster.test/db", "FAKEmongo9" },
        { @"mongodb:\u002f\u002froot:FAKEmongo9@cluster.test/db", "FAKEmongo9" },
        { @"password\x3dFAKEletmein", "FAKEletmein" },
        { "password=FAKETOPSECRET", "TOPSECRET" },
        { "password=SECRETMODE", "SECRETMODE" },
        { "password=TOP_SECRET", "TOP_SECRET" },
        { "Pwd={topsecret};", "topsecret" },
        { "tool --password hunter2", "hunter2" },
        { "tool --db-password hunter --user bob", "hunter" },
        { "tool -password 'FAKE pw' --user bob", "FAKE pw" },
        { "password := \"hunter2\"", "hunter2" },
        { "<password encrypted=\"false\">hunter2</password>", "hunter2" },
        { "<password><![CDATA[hunt]er2]]></password>", "er2" },
        { "<key>Password</key>\n  <string>hunter</string>", "hunter" },
        { "password%3Dhunter2", "hunter2" },
        { "psk=\"hunter\"", "hunter" },
        { "sessionid=abcdefgh", "abcdefgh" },
        { "Authorization: Token abcdefgh", "abcdefgh" },
        { "authorization: bearer abcdefghijklmnop1234", "abcdefghijklmnop" },
    };

    [Theory]
    [MemberData(nameof(Secrets))]
    public void Secrets_are_hidden(string text, string secret)
    {
        ArgumentNullException.ThrowIfNull(text);
        NativeFacts.Redact(text).Should().Contain(Mark).And.NotContain(secret);
        var literal = text.Replace("\n", "\\n", StringComparison.Ordinal);
        if (!text.Contains('"', StringComparison.Ordinal))
            NativeFacts.RedactCode($"send(\"{literal}\", token);").Should().NotContain(secret).And.EndWith("\", token);");

        var binary = new NativeBinaryInfo
        {
            Path = "a.dll",
            Sha256 = "a",
            Format = BinaryFormat.Pe,
            Urls = [new ExtractedUrl { Url = text }],
            Limitations = [text],
            Functions = [new NativeFunction { Name = "f", EntryAddress = "0x1", ReferencedStrings = [text, "some words before " + text] }],
        };
        var knowledge = new NativeKnowledge { Binaries = [binary] };
        NativeReportGenerator.Generate("x", knowledge).Should().NotContain(secret);
        NativePromptSection.Generate(knowledge).Should().NotContain(secret);
    }

    [Theory]
    [InlineData("password: %s")]
    [InlineData("password=%s&user=%s")]
    [InlineData("Password={0};User={1}")]
    [InlineData("password=${DB_PASSWORD}")]
    [InlineData("password=<password>")]
    [InlineData("password: incorrect, try again")]
    [InlineData("password = required")]
    [InlineData("Enter the password:")]
    [InlineData("Enter password:\n2. Continue")]
    [InlineData("""{"password":"%s","token":"%.*s"}""")]
    [InlineData("""{"password":""}""")]
    [InlineData("""{"password":null}""")]
    [InlineData("set_password")]
    [InlineData("get_access_token(ctx)")]
    [InlineData("crypto::secret::v1")]
    [InlineData("CryptUnprotectData")]
    [InlineData("invalid token at line 12")]
    [InlineData("task-management-with-a-very-long-name")]
    [InlineData("sk-some-long-kebab-case-name")]
    [InlineData("https://x.test/a?key=%s&auth=%d")]
    [InlineData("https://x.test/keys?page=2&monkey=blue")]
    [InlineData("Basic internationalization support")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----")]
    [InlineData("-----BEGIN CERTIFICATE REQUEST-----")]
    [InlineData("eyJ is how a token starts")]
    [InlineData("System.Xml, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089")]
    [InlineData("Bad signature: 0x5A4D")]
    [InlineData("signature=0xAA55AA55")]
    [InlineData("signature: 5A4D found")]
    [InlineData("usage: tool --token=TOKEN --password=YOUR_PASSWORD")]
    [InlineData("--api-key=<key> --secret=[SECRET]")]
    [InlineData("password=%s:%d")]
    [InlineData("password=%s\\n")]
    [InlineData("password=0x%08lx.")]
    [InlineData("password={password}&user={0:x}")]
    [InlineData("password=%PASSWORD%")]
    [InlineData("password: wrong or missing")]
    [InlineData("password: incorrect")]
    [InlineData("new password: Mismatch; try again")]
    [InlineData("sk-ssh-ed25519-cert-v01@openssh.com,sk-ecdsa-sha2-nistp256@openssh.com")]
    [InlineData("password: string")]
    [InlineData("Unexpected token: identifier")]
    [InlineData("All tests pass: good")]
    [InlineData("Unexpected token: Eof2")]
    [InlineData("Access key: Ctrl+F5")]
    [InlineData("password: UTF8 encoded")]
    [InlineData("signature: RSA2048")]
    [InlineData("usage: tool --password <password> --token TOKEN")]
    [InlineData("--password requires a value")]
    [InlineData("--token is deprecated")]
    [InlineData("password=DB_PASSWORD")]
    [InlineData("https://api.vendor.test/v1?token=%02x%02x%02x%02x_%d")]
    [InlineData("http://%s:%s@%s:%d/")]
    [InlineData("https://x.test/users/@me and mail a@b.test")]
    [InlineData("Authorization: Bearer token")]
    [InlineData(@"Cannot open C:\new folder\temp\password list")]
    public void Ordinary_text_survives(string text)
    {
        NativeFacts.Redact(text).Should().Be(text);
    }

    [Fact]
    public void Code_that_only_looks_for_key_headers_survives()
    {
        const string code = """
            v1 = strstr(rdi, "-----BEGIN RSA PRIVATE KEY-----");
            token = read_token(rdi);
            if (password == 0) return fail("password: %s");
            v2 = strstr(rdi, "-----END RSA PRIVATE KEY-----");
            """;

        NativeFacts.RedactCode(code).Should().Be(code);
    }

    /// <summary>Code in which the name says that "hunter2x" is a secret.</summary>
    [Theory]
    [InlineData("""string password = "hunter2x";""")]
    [InlineData("""private const string clientSecret = "hunter2x";""")]
    [InlineData("""public static readonly string API_KEY = "hunter2x", Other = "b";""")]
    [InlineData("""{ "password", "hunter2x" }""")]
    [InlineData("""x = new Dictionary<string, string> { { "user", "bob" }, { "password", "hunter2x" } };""")]
    [InlineData("""client.DefaultRequestHeaders.Add("X-Api-Key", "hunter2x");""")]
    [InlineData("""c = new NetworkCredential("user", "hunter2x");""")]
    [InlineData("""c = new NetworkCredential("user", "hunter2x", "domain");""")]
    [InlineData("[DefaultSettingValue(\"hunter2x\")]\npublic string SmtpPassword\n{\n\tget")]
    [InlineData("[UserScopedSetting]\n[DebuggerNonUserCode]\n[DefaultSettingValue(\"hunter2x\")]\npublic string ApiKey => (string)this[\"ApiKey\"];")]
    [InlineData("x(); // Server=db;Password=hunter2x;")]
    [InlineData("/* password: hunter2x */ x();")]
    [InlineData("""if (password == "hunter2x")""")]
    [InlineData("""if ("hunter2x" != user.Password && ok)""")]
    [InlineData("""return password.Equals("hunter2x");""")]
    [InlineData("""return "hunter2x".Equals(password);""")]
    [InlineData("""return string.Equals(password, "hunter2x", StringComparison.Ordinal);""")]
    [InlineData("""if (strcmp("hunter2x", password))""")]
    [InlineData("""v1->password = L"hunter2x";""")]
    [InlineData("""strcpy(g_password, "hunter2x");""")]
    [InlineData("""config["Smtp:Password"] = "hunter2x";""")]
    [InlineData("""txtPassword.Text = "hunter2x";""")]
    [InlineData("""Login(user: "bob", password: "hunter2x");""")]
    [InlineData("""x = { user: "bob", password: "hunter2x" }""")]
    [InlineData("""password = isTest ? "hunter2x" : Read();""")]
    [InlineData("""password = mode == "a" ? Read() : "hunter2x";""")]
    [InlineData("""password = Read() ?? "hunter2x";""")]
    [InlineData("""byte[] key = Read(), password = Encoding.UTF8.GetBytes("hunter2x");""")]
    [InlineData("""string[] passwords = new string[2] { "hunter2x", "b" };""")]
    [InlineData("""public string Password { get; set; } = "hunter2x";""")]
    [InlineData("""public string Password => "hunter2x";""")]
    [InlineData("""switch (password) { case "hunter2x": return 1; }""")]
    [InlineData("""builder.WithPassword("hunter2x");""")]
    [InlineData("""x = '('; y = '"'; password = "hunter2x";""")]
    [InlineData("""password = $"hunter2x{number}";""")]
    [InlineData("""accessToken = "hunter2x";""")]
    [InlineData("""token = "hunter2x9k3";""")]
    [InlineData("""password = "hunter2xPassword";""")]
    [InlineData("""password = 5 + "hunter2x";""")]
    [InlineData("""} } ) password = "hunter2x";""")]
    public void Texts_with_the_name_of_a_secret_are_hidden_in_code(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        var redacted = NativeFacts.RedactCode(code);

        redacted.Should().Contain(Mark).And.NotContain("hunter2x");
        redacted.Count(c => c == '\n').Should().Be(code.Count(c => c == '\n'));
        // Everything but the values stays.
        redacted.Replace("\"" + Mark + "\"", "\"hunter2x\"", StringComparison.Ordinal).Length.Should().BeInRange(code.Length - 12, code.Length + 12);
    }

    [Theory]
    [InlineData("""token = Read();""")]
    [InlineData("""password = "";""")]
    [InlineData("""passwordLabel = "Password:";""")]
    [InlineData("""password = Prompt("Enter your password");""")]
    [InlineData("""password = "Enter your password";""")]
    [InlineData("""errors.Add("password", "The password is too short.");""")]
    [InlineData("""PasswordFormat = "Hashed";""")]
    [InlineData("""authentication = "Windows";""")]
    [InlineData("""credentialType = "Basic";""")]
    [InlineData("""tokenKind = "Identifier";""")]
    [InlineData("""if (token == "(" || token == "end" || token.Equals("begin"))""")]
    [InlineData("""switch (token) { case "select": return Select(token, "from"); }""")]
    [InlineData("""public const string ApiKey = "X-Api-Key";""")]
    [InlineData("""private const string PasswordKey = "Password";""")]
    [InlineData("""private const string PasswordOption = "--password";""")]
    [InlineData("""grant["grant_type"] = "client_credentials";""")]
    [InlineData("""{ "username", "bob" }""")]
    [InlineData("""new string[2] { "password", "username" }""")]
    [InlineData("""throw new ArgumentNullException("password");""")]
    [InlineData("""throw new ArgumentException(SR.PasswordTooShort, "value");""")]
    [InlineData("""password = password.Replace("a", "b");""")]
    [InlineData("""text = Mask(password, "stars");""")]
    [InlineData("""password = settings.Get("Smtp.Login");""")]
    [InlineData("""authHeader = $"Bearer {token}";""")]
    [InlineData("""connectionString = "Server=db.test;Database=shop;Integrated Security=True";""")]
    [InlineData("""tokenEndpoint = "https://login.vendor.test/oauth/token";""")]
    [InlineData("""PasswordClaim = "http://schemas.vendor.test/claims/password";""")]
    [InlineData("""{ "TripleDESKeyWrap", "1.2.840.113549.1.9.16.3.6" }""")]
    [InlineData("""UseAuthentication("Cookies");""")]
    [InlineData("""private const string _passwordRecoveryLinkID = "PasswordRecoveryLink";""")]
    [InlineData("""FindControl("Password", "Login_NoPasswordTextBox");""")]
    [InlineData("""PwdInfo = "Vendor.PasswordInfo.LastPasswordSet";""")]
    [InlineData("""x = kind switch { Kind.Password => "PasswordCredentials", _ => "b" };""")]
    [InlineData("""key = Derive(section.EncryptionKey, 0, 256, "Broken");""")]
    [InlineData("""new Cipher(encryptionKey, "AES_256_CBC");""")]
    [InlineData("""Get(cannotChangePassword, "Reason");""")]
    [InlineData("/// <returns>The default is \"Password:\".</returns>")]
    [InlineData("""x = password; name = "bob";""")]
    [InlineData("""Info($"userToken:{userToken} Id:{Id}", "Complete");""")]
    [InlineData("""Login(password, name == "bob");""")]
    [InlineData("""lblPassword.Text = "Kennwort";""")]
    [InlineData("[DefaultSettingValue(\"Hashed\")]\npublic string PasswordFormat\n{\n\tget")]
    [InlineData("[DefaultSettingValue(\"bob\")]\npublic string User { get; }\npublic string Password { get; }")]
    public void Ordinary_code_survives(string code) => NativeFacts.RedactCode(code).Should().Be(code);

    /// <summary>A name inside a text does not make the text harmless.</summary>
    [Theory]
    [InlineData("supersecret")]
    [InlineData("adminpassword")]
    [InlineData("admin")]
    [InlineData("MySecretWord")]
    [InlineData("correct horse battery staple")]
    public void Weak_passwords_are_hidden_too(string value) => NativeFacts.RedactCode($"password = \"{value}\";").Should().Be($"password = \"{Mark}\";");

    [Fact]
    public void Lines_of_code_keep_their_numbers()
    {
        const string code = "a = \"-----BEGIN PRIVATE KEY-----\n\"\n  \"AbCdEf012345678901234567890123456789\n\"\n  \"-----END PRIVATE KEY-----\";\npassword = \"FAKE\"\n  \"split\";\nlast();";

        var lines = NativeFacts.RedactCode(code).Split('\n');

        lines.Should().HaveCount(code.Split('\n').Length);
        lines[^1].Should().Be("last();");
    }

    [Fact]
    public void A_key_split_over_several_literals_is_hidden_in_code()
    {
        var code = "k = \"-----BEGIN PRIVATE KEY-----\\n\"\n  \"MIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcw\\n\"\n  \"AbCdEf012345678901234567890123456789\\n\"\n  \"-----END PRIVATE KEY-----\";\nreturn k;";

        NativeFacts.RedactCode(code).Should().NotContain("AbCdEf0123").And.NotContain("BKcw").And.Contain("return k;");
    }

    [Theory]
    [InlineData("password")]
    [InlineData("password=\\\"")]
    [InlineData("\\\"")]
    [InlineData("\"\\")]
    [InlineData("://")]
    [InlineData("eyJ-")]
    [InlineData("eyJabcdefgh")]
    [InlineData("<a")]
    [InlineData("-----BEGIN PRIVATE KEY-----")]
    [InlineData("password \t")]
    [InlineData("password:")]
    [InlineData("password: ")]
    [InlineData("password=&a")]
    [InlineData("password=%s")]
    [InlineData("token: password\\")]
    [InlineData("key=\\\"password\\\" value=")]
    [InlineData("?key=")]
    [InlineData("Bearer ")]
    [InlineData("\\\\")]
    [InlineData("\\x2f\\x2f")]
    [InlineData("\"a\" ")]
    [InlineData("<password a")]
    [InlineData("<password><![CDATA[")]
    [InlineData("<key>password</key>")]
    [InlineData("--password a ")]
    [InlineData("password={")]
    [InlineData("://a:b@")]
    [InlineData("a@://")]
    [InlineData("authorization: token ")]
    [InlineData("password = (")]
    [InlineData("[Default(\"a\")")]
    [InlineData("password == \"a\")]}")]
    [InlineData("{ \"password\", \"a\" }, ")]
    [InlineData("password, \"a\", ")]
    [InlineData("password = \"a b\" ? ")]
    [InlineData("/* password=")]
    public void Time_grows_with_the_length_of_hostile_text(string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        AssertLinear(n => string.Concat(Enumerable.Repeat(part, n / part.Length)));
    }

    [Theory]
    [InlineData("password=\\\"", "\\")]
    [InlineData("password=", "\\")]
    [InlineData("password=", "%s")]
    [InlineData("password=\"", "a")]
    [InlineData("token: ", "a=")]
    public void Time_grows_with_the_length_of_one_value(string start, string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        AssertLinear(n => start + string.Concat(Enumerable.Repeat(part, n / part.Length)) + "~");
    }

    /// <summary>
    /// Compares two sizes, because the time itself depends on the machine and on the coverage tool. Eight times the text
    /// takes about 8 times as long when the time is linear, and 64 times when it is quadratic.
    /// </summary>
    private static void AssertLinear(Func<int, string> make)
    {
        const int size = 5_000;
        double shortest = double.MaxValue;
        for (var attempt = 0; attempt < 4 && shortest >= 24; attempt++)
        {
            var small = Math.Max(Measure(make(size)), TimeSpan.FromMilliseconds(1).Ticks);
            shortest = Math.Min(shortest, (double)Measure(make(size * 8)) / small);
        }
        shortest.Should().BeLessThan(24);
    }

    private static long Measure(string text)
    {
        var best = long.MaxValue;
        for (var i = 0; i < 2; i++)
        {
            var watch = Stopwatch.StartNew();
            NativeFacts.Redact(text);
            NativeFacts.RedactCode(text);
            NativeFacts.RedactCode($"puts(\"{text}\");");
            NativeFacts.RedactCode($"password = \"{text}\";");
            best = Math.Min(best, watch.Elapsed.Ticks);
        }
        return best;
    }

    [Theory]
    [InlineData("%02x")]
    [InlineData("%0d")]
    [InlineData("%-0+#08x")]
    [InlineData("[]")]
    [InlineData("YOUR_")]
    public void A_long_value_that_is_almost_a_placeholder_is_decided_at_once(string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        // With exponential time the match runs into its limit, and then the whole text is hidden.
        var text = "https://api.vendor.test/v1?token=" + string.Concat(Enumerable.Repeat(part, 240 / part.Length)) + "~";

        NativeFacts.Redact(text).Should().Be("https://api.vendor.test/v1?token=" + Mark);
    }

    [Fact]
    public void Text_with_a_password_split_over_literals_is_hidden_in_code()
    {
        const string code = """
            puts("http:\x2f\x2f""admin:FAKEurlpw9@host.example.test/path" /* 0x1 */);
            if (c == '"') puts("password=" "FAKEsplit" /* 0x2 */, "user");
            """;

        var redacted = NativeFacts.RedactCode(code);

        redacted.Should().NotContain("FAKE").And.Contain("host.example.test/path\" /* 0x1 */);").And.Contain(" /* 0x2 */, \"user\");");
    }

    [Fact]
    public void Text_is_hidden_when_a_pattern_runs_out_of_time()
    {
        SecretRedactor.OrHide(() => throw new RegexMatchTimeoutException()).Should().Be(Mark);
    }
}
