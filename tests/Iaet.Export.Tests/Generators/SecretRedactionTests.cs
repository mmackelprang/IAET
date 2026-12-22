using System.Diagnostics;
using FluentAssertions;
using Iaet.Core.Models;
using Iaet.Export.Generators;
using Iaet.Native;

namespace Iaet.Export.Tests.Generators;

/// <summary>The values are invented. Some are put together from parts, so that secret scanners do not report this file.</summary>
public sealed class SecretRedactionTests
{
    [Fact]
    public void A_long_run_of_backslashes_does_not_take_long()
    {
        var watch = Stopwatch.StartNew();

        NativeFacts.Redact("password=\\\"" + new string('\\', 1_000_000));
        NativeFacts.Redact("password=" + new string('\\', 1_000_000));

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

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
    public void Hostile_repetition_does_not_take_long(string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        var text = string.Concat(Enumerable.Repeat(part, 400_000 / part.Length));
        var watch = Stopwatch.StartNew();

        NativeFacts.Redact(text);
        NativeFacts.RedactCode(text);

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }
}
