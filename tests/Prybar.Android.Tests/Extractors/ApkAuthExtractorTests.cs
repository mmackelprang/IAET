using FluentAssertions;
using Prybar.Android.Extractors;
using Prybar.Core.Models;

namespace Prybar.Android.Tests.Extractors;

public sealed class ApkAuthExtractorTests
{
    [Fact]
    public void Extract_finds_api_key_constants()
    {
        var java = """
            public class Config {
                public static final String API_KEY = "AIzaSyDTYc1N4xiODyrQYK0Kl6g_y279LjYkrBg";
                public static final String CLIENT_ID = "1234567890-abcdefg.apps.googleusercontent.com";
            }
            """;

        var auth = ApkAuthExtractor.Extract(java, "Config.java");

        auth.Should().Contain(a => a.Key == "API_KEY" && a.Value.StartsWith("AIza", StringComparison.Ordinal));
        auth.Should().Contain(a => a.Key == "CLIENT_ID");
    }

    [Fact]
    public void Extract_finds_header_construction()
    {
        var java = """
            request.addHeader("Authorization", "Bearer " + token);
            request.addHeader("X-Api-Key", apiKey);
            """;

        var auth = ApkAuthExtractor.Extract(java, "Client.java");

        auth.Should().Contain(a => a.Key == "Authorization");
        auth.Should().Contain(a => a.Key == "X-Api-Key");
    }

    [Fact]
    public void Extract_works_with_obfuscated_constants()
    {
        var java = """
            public class a {
                static final String b = "AIzaSyBGb5fGAyC-pRcRU6MUHb__b_vKha71HRE";
            }
            """;

        var auth = ApkAuthExtractor.Extract(java, "a.java");

        auth.Should().Contain(a => a.Value.StartsWith("AIza", StringComparison.Ordinal));
    }

    [Fact]
    public void Extract_ignores_constants_that_only_name_something()
    {
        var java = """
            static final String KEY_MESSAGES = "messages";
            static final String TOKENIZER_SIMPLE = "simple";
            static final String KEY_ACCESS_TOKEN = "access_token";
            static final String EXTRA_TOKEN = "androidx.core.extra.SESSION";
            static final String SAVED_COMPONENTS_KEY = "androidx.lifecycle.BundlableSavedStateRegistry.key";
            """;

        ApkAuthExtractor.Extract(java, "Compat.java").Should().BeEmpty();
    }

    [Theory]
    [InlineData("apiKey", "demo")]
    [InlineData("CLIENT_SECRET", "correct horse")]
    [InlineData("clientId", "com-example-app")]
    [InlineData("MAPS_KEY", "k-1")]
    [InlineData("KEY_BLOB", "9f86d081884c7d659a2feaa0c55ad015")]
    public void Extract_keeps_likely_credentials(string name, string value)
    {
        ApkAuthExtractor.Extract($"static final String {name} = \"{value}\";", "Config.java")
            .Should().ContainSingle().Which.Key.Should().Be(name);
    }

    [Fact]
    public void Extract_handles_empty()
    {
        ApkAuthExtractor.Extract("", "empty.java").Should().BeEmpty();
    }

    [Theory]
    [InlineData("AES_KEY", "MySecretKey12345", ConfidenceLevel.Medium)]
    [InlineData("HMAC_KEY", "my-hmac-passphrase", ConfidenceLevel.Medium)]
    [InlineData("ENCRYPT_KEY", "0123456789abcdef", ConfidenceLevel.Medium)]
    [InlineData("SECURE_KEY", "ABCDEFGHIJKLMNOPQRSTUVWX", ConfidenceLevel.Medium)]
    [InlineData("ANON_KEY", "eyJhbGciOiJub25lIn0.eyJmYWtlIjoxfQ.ZmFrZQ", ConfidenceLevel.High)]
    [InlineData("FCM_SERVER_KEY", "AAAAfake:APA91bFAKEFAKE", ConfidenceLevel.High)]
    [InlineData("SENDGRID_KEY", "SG.FAKEfake.FAKEfake", ConfidenceLevel.High)]
    [InlineData("clientsecret", "s3cret", ConfidenceLevel.Medium)]
    [InlineData("AUTHTOKEN", "tok-12345", ConfidenceLevel.Medium)]
    [InlineData("API_KEY2", "abc-123", ConfidenceLevel.Medium)]
    [InlineData("mApiToken", "x9", ConfidenceLevel.Medium)]
    [InlineData("DATABASE_KEY", "hunterpass", ConfidenceLevel.Low)]
    [InlineData("KEY_PIN", "12-34-56", ConfidenceLevel.Low)]
    [InlineData("API_PASS", "hunter22", ConfidenceLevel.Low)]
    public void Extract_keeps_credentials_and_rates_them(string name, string value, ConfidenceLevel expected)
    {
        ApkAuthExtractor.Extract($"static final String {name} = \"{value}\";", "Config.java")
            .Should().ContainSingle().Which.Confidence.Should().Be(expected);
    }

    [Fact]
    public void Analyze_counts_the_lookup_keys_it_leaves_out()
    {
        var java = """
            static final String KEY_MESSAGES = "messages";
            static final String KEY_THEME = "ui_theme";
            static final String TOKENIZER_NAME = "porter";
            static final String API_URL = "https://api.example.com/v2/";
            static final String API_KEY = "demo-1";
            """;

        var result = ApkAuthExtractor.Analyze(java, "Compat.java");

        result.Entries.Should().ContainSingle().Which.Key.Should().Be("API_KEY");
        result.LookupKeys.Should().Be(4);
    }
}
