using System.Diagnostics;
using FluentAssertions;

namespace Prybar.Cli.Tests;

/// <summary>Starts Prybar as a process of its own, for what happens before a command is read.</summary>
public sealed class ProgramTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("prybar-program-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task An_argument_that_is_no_setting_is_an_ordinary_error()
    {
        var start = new ProcessStartInfo("dotnet", [typeof(CliRunner).Assembly.Location, "project", "list", "-a=b"])
        {
            WorkingDirectory = _dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await output;
        await process.WaitForExitAsync();

        process.ExitCode.Should().Be(1);
        error.Should().Contain("'-a=b'").And.NotContain("Unhandled").And.NotContain("   at ");
    }
}
