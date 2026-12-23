using System.Diagnostics;
using FluentAssertions;
using Prybar.Native.DotNet;

namespace Prybar.Native.Tests.DotNet;

/// <summary>Uses the system shell as the child process, so no ilspycmd is needed.</summary>
public sealed class IlspyRunnerTests : IDisposable
{
    private static readonly string Shell = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
    private static readonly string[] Wait = OperatingSystem.IsWindows() ? ["/c", "ping -n 30 127.0.0.1"] : ["-c", "sleep 30"];
    private readonly string _dir = Directory.CreateTempSubdirectory("prybar-ilspy").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Returns_exit_code_and_both_streams()
    {
        string[] script = OperatingSystem.IsWindows() ? ["/c", "echo out& echo err 1>&2& exit 3"] : ["-c", "echo out; echo err >&2; exit 3"];

        var result = await new IlspyRunner(Shell).RunAsync(script, _dir, TimeSpan.FromSeconds(30));

        result.Should().Match<IlspyRunResult>(r => r.Failure == null && r.ExitCode == 3 && r.Stdout.Trim() == "out" && r.Stderr.Trim() == "err");
    }

    [Fact]
    public async Task Stops_on_timeout_cancellation_and_too_much_output()
    {
        var clock = Stopwatch.StartNew();
        (await new IlspyRunner(Shell).RunAsync(Wait, _dir, TimeSpan.FromMilliseconds(200))).Failure.Should().Contain("--ilspy-timeout");

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await FluentActions.Awaiting(() => new IlspyRunner(Shell).RunAsync(Wait, _dir, TimeSpan.FromMinutes(1), cts.Token)).Should().ThrowAsync<OperationCanceledException>();

        await File.WriteAllTextAsync(Path.Combine(_dir, "big"), "0123456789");
        foreach (var runner in new[] { new IlspyRunner(Shell) { MaxOutputBytes = 5, CheckInterval = TimeSpan.FromMilliseconds(50) }, new IlspyRunner(Shell) { MaxOutputFiles = 0, CheckInterval = TimeSpan.FromMilliseconds(50) } })
            (await runner.RunAsync(Wait, _dir, TimeSpan.FromMinutes(1))).Failure.Should().Contain("was not used");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20), "the child waits 30 seconds");
    }

    [Fact]
    public async Task Reports_a_program_that_cannot_start() =>
        (await new IlspyRunner(Path.Combine(_dir, "none")).RunAsync([], null, TimeSpan.FromSeconds(5))).Failure.Should().Contain("could not be started");

    [Fact]
    public void Found_by_path_then_setting_then_search_path()
    {
        var name = OperatingSystem.IsWindows() ? "ilspycmd.exe" : "ilspycmd";
        string Make(string folder)
        {
            var file = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, folder)).FullName, name);
            File.WriteAllText(file, "x");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return file;
        }
        string a = Make("a"), b = Make("b"), c = Make("c");

        IlspyLocator.Find(Path.Combine(_dir, "a"), _ => b, Path.GetDirectoryName(c)).Should().Be(a);
        IlspyLocator.Find(null, _ => b, Path.GetDirectoryName(c)).Should().Be(b);
        IlspyLocator.Find(null, _ => null, Path.GetDirectoryName(c)).Should().Be(c);
        IlspyLocator.Find(Path.Combine(_dir, "none"), _ => b, Path.GetDirectoryName(c)).Should().BeNull("a wrong explicit path is an error, not a reason to use another copy");
        IlspyLocator.EnvironmentWarning(_ => Path.Combine(_dir, "none")).Should().NotBeNull();
        File.WriteAllText(Path.Combine(_dir, "x.cmd"), "x");
        IlspyLocator.Find(Path.Combine(_dir, "x.cmd"), _ => null, string.Empty).Should().BeNull();
    }
}
