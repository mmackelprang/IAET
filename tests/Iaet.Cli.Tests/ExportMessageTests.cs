using System.CommandLine;
using FluentAssertions;
using Iaet.Cli.Commands;
using Iaet.Core.Abstractions;
using Iaet.Core.Models;
using Iaet.Projects;
using Microsoft.Extensions.DependencyInjection;

namespace Iaet.Cli.Tests;

/// <summary>Reads the console, which all tests share, so nothing else runs at the same time.</summary>
[CollectionDefinition(nameof(ExportMessageTests), DisableParallelization = true)]
[Collection(nameof(ExportMessageTests))]
public sealed class ExportMessageTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("iaet-message-");

    public void Dispose() => _dir.Delete(recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_report_says_how_many_places_were_hidden(bool isToConsole)
    {
        await using var services = new ServiceCollection().AddIaetProjects(_dir.FullName).BuildServiceProvider();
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
        (isToConsole ? output : error).ToString().Should().NotContain("credential was hidden", "a report on the console stays a document").And.NotContain("fakeToken1");
    }
}
