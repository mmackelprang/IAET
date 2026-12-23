using System.Diagnostics;
using FluentAssertions;
using Prybar.Native.Zword;

namespace Prybar.Native.Tests.Zword;

/// <summary>Uses the system shell as the child process, so no zword is needed.</summary>
public sealed class ZwordRunnerTests
{
    private static readonly string Shell = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";

    private static string[] Script(string windows, string unix) => OperatingSystem.IsWindows() ? ["/c", windows] : ["-c", unix];

    [Fact]
    public async Task Returns_exit_code_and_both_streams()
    {
        var result = await new ZwordRunner(Shell).RunAsync(Script("echo out& echo err 1>&2& exit 3", "echo out; echo err >&2; exit 3"), TimeSpan.FromSeconds(30));

        result.Failure.Should().BeNull();
        result.ExitCode.Should().Be(3);
        result.Stdout.Trim().Should().Be("out");
        result.Stderr.Trim().Should().Be("err");
    }

    [Fact]
    public async Task Closes_standard_input()
    {
        // Both commands read stdin to the end, so they only return when it is closed.
        var result = await new ZwordRunner(Shell).RunAsync(Script("sort", "cat"), TimeSpan.FromSeconds(30));

        result.Failure.Should().BeNull();
        result.ExitCode.Should().Be(0);
    }

    [Fact]
    public async Task Kills_the_process_on_timeout()
    {
        var clock = Stopwatch.StartNew();
        var result = await new ZwordRunner(Shell).RunAsync(Script("ping -n 30 127.0.0.1", "sleep 30"), TimeSpan.FromMilliseconds(300));

        result.Failure.Should().Contain("terminated");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Caller_cancellation_is_not_reported_as_a_timeout()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var act = () => new ZwordRunner(Shell).RunAsync(Script("ping -n 30 127.0.0.1", "sleep 30"), TimeSpan.FromMinutes(1), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Reports_an_executable_that_cannot_start()
    {
        var result = await new ZwordRunner(Path.Combine(Path.GetTempPath(), "no-such-zword-" + Guid.NewGuid().ToString("N"))).RunAsync(["--version"], TimeSpan.FromSeconds(5));

        result.Failure.Should().Contain("could not be started");
    }
}
