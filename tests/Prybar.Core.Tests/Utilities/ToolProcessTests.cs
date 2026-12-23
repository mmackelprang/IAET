using FluentAssertions;
using Prybar.Core.Utilities;

namespace Prybar.Core.Tests.Utilities;

public sealed class ToolProcessTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("prybar tool process ").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task RunAsync_releases_a_launcher_that_waits_for_a_key()
    {
        var tool = FakeTool.Create(_root, windows: "echo 2.9.3\r\npause", unix: "echo 2.9.3\nread key");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));

        var result = await ToolProcess.RunAsync(tool, "--version", timeout.Token);

        result.StandardOutput.Should().Contain("2.9.3");
    }

    [Fact]
    public async Task RunAsync_captures_both_streams_and_the_exit_code_of_a_chatty_tool()
    {
        // More than a pipe buffer on each stream.
        var line = new string('x', 1000);
        var tool = FakeTool.Create(
            _root,
            windows: $"for /L %%i in (1,1,100) do (echo {line}& echo {line}>&2)\r\nexit /b 3",
            unix: $"i=0; while [ $i -lt 100 ]; do echo {line}; echo {line} >&2; i=$((i+1)); done; exit 3");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));

        var result = await ToolProcess.RunAsync(tool, string.Empty, timeout.Token);

        result.ExitCode.Should().Be(3);
        result.StandardOutput.Length.Should().BeGreaterThan(100_000);
        result.StandardError.Length.Should().BeGreaterThan(100_000);
    }

    [Fact]
    public async Task RunAsync_reports_a_missing_tool()
    {
        var act = () => ToolProcess.RunAsync("nonexistent-tool-xyz", "--version");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*nonexistent-tool-xyz*not found*");
    }
}
