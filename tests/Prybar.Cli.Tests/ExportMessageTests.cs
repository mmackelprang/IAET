using System.CommandLine;
using FluentAssertions;
using Prybar.Cli.Commands;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Projects;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Tests;

/// <summary>Reads the console, which all tests share, so nothing else runs at the same time.</summary>
[CollectionDefinition(nameof(ExportMessageTests), DisableParallelization = true)]
[Collection(nameof(ExportMessageTests))]
public sealed class ExportMessageTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("prybar-message-");

    public void Dispose() => _dir.Delete(recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_report_says_how_many_places_were_hidden(bool isToConsole)
    {
        await using var services = new ServiceCollection().AddPrybarProjects(_dir.FullName).BuildServiceProvider();
        var projects = services.GetRequiredService<IProjectStore>();
        await projects.CreateAsync(new ProjectConfig { Name = "demo", DisplayName = "Demo", TargetType = TargetType.Web, EntryPoints = [] });
        var knowledge = Directory.CreateDirectory(Path.Combine(projects.GetProjectDirectory("demo"), "knowledge"));
        await File.WriteAllTextAsync(Path.Combine(knowledge.FullName, "native-binaries.json"),
            """{"binaries":[{"path":"a.dll","sha256":"x","format":"pe","urls":[{"url":"https://x.test/?token=fakeToken1","confidence":"high"}]}]}""");
        using var output = new StringWriter();
        using var error = new StringWriter();
        var (previousOutput, previousError) = (Console.Out, Console.Error);
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            var exit = await CliRunner.RunAsync(new RootCommand { ExportCommand.Create(services) },
                ["export", "native-report", "--project", "demo", .. isToConsole ? (string[])["--output", "-"] : []], projects, error);
            exit.Should().Be(0);
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
        }

        (isToConsole ? error : output).ToString().Should().Contain("1 place shows that a credential was hidden.");
        output.ToString().Contains("A value that looks like an address can be hidden too.", StringComparison.Ordinal).Should().Be(!isToConsole);
        (isToConsole ? output : error).ToString().Should().NotContain("credential was hidden", "a report on the console stays a document").And.NotContain("fakeToken1");
    }
}
