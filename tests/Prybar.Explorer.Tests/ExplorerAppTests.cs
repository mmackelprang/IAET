using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;

namespace Prybar.Explorer.Tests;

public sealed class ExplorerAppTests
{
    [Fact]
    public async Task Does_not_watch_the_working_directory()
    {
        await using var app = ExplorerApp.Build(Path.Combine(Path.GetTempPath(), "prybar-not-opened.db"));

        ((IConfigurationBuilder)app.Configuration).Sources.OfType<JsonConfigurationSource>()
            .Should().NotBeEmpty().And.OnlyContain(s => !s.ReloadOnChange);
    }
}
