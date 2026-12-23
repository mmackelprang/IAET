using FluentAssertions;
using Prybar.Android.Decompilation;

namespace Prybar.Android.Tests.Decompilation;

public sealed class JadxRunnerTests
{
    [Fact]
    public void BuildArguments_produces_correct_command()
    {
        var args = JadxRunner.BuildArguments("/path/to/app.apk", "/output/dir");

        args.Should().Contain("-d");
        args.Should().Contain("/output/dir");
        args.Should().Contain("/path/to/app.apk");
    }

    [Fact]
    public void BuildArguments_includes_no_imports_flag()
    {
        var args = JadxRunner.BuildArguments("/app.apk", "/out");

        args.Should().Contain("--no-imports");
    }

    [Fact]
    public async Task RunAsync_throws_when_jadx_not_found()
    {
        var runner = new JadxRunner("nonexistent-jadx-binary-xyz");

        var act = () => runner.RunAsync("/fake.apk", "/fake-out");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*not found*");
    }

    [Fact]
    public void BuildResult_treats_nonzero_exit_with_new_source_as_partial_success()
    {
        var result = JadxRunner.BuildResult(3, "INFO - done\nERROR - finished with errors, count: 72", "/out", filesWritten: 3056, durationMs: 1);

        result.Success.Should().BeTrue();
        result.Warning.Should().Contain("code 3").And.Contain("count: 72");
        result.ErrorMessage.Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void BuildResult_fails_with_the_log_when_nothing_was_written_whatever_the_exit_code(int exitCode)
    {
        var result = JadxRunner.BuildResult(exitCode, "ERROR - bad zip", "/out", filesWritten: 0, durationMs: 1);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("bad zip");
        result.Warning.Should().BeNull();
    }

    [Fact]
    public void BuildResult_says_so_when_jadx_stopped_before_finishing()
    {
        var result = JadxRunner.BuildResult(1, "java.lang.OutOfMemoryError", "/out", filesWritten: 12, durationMs: 1);

        result.Success.Should().BeTrue();
        result.Warning.Should().Contain("whole packages may be missing");
    }

    [Fact]
    public async Task RunAsync_does_not_count_source_left_by_an_earlier_run()
    {
        var root = Directory.CreateTempSubdirectory("prybar-jadx-");
        try
        {
            var output = root.CreateSubdirectory("out").FullName;
            await File.WriteAllTextAsync(Path.Combine(output, "Old.java"), "class Old {}");
            var tool = FakeTool.Create(root.FullName, windows: "echo bad zip\r\nexit /b 1", unix: "echo bad zip\nexit 1");

            var result = await new JadxRunner(tool).RunAsync("app.apk", output);

            result.Success.Should().BeFalse();
            result.ErrorMessage.Should().Contain("bad zip");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_counts_what_a_partly_successful_run_wrote()
    {
        var root = Directory.CreateTempSubdirectory("prybar-jadx-");
        try
        {
            var output = root.CreateSubdirectory("out").FullName;
            var file = Path.Combine(output, "New.java");
            var tool = FakeTool.Create(
                root.FullName,
                windows: $"echo class New {{}}> \"{file}\"\r\necho finished with errors, count: 1\r\nexit /b 3",
                unix: $"echo 'class New {{}}' > '{file}'\necho 'finished with errors, count: 1'\nexit 3");

            var result = await new JadxRunner(tool).RunAsync("app.apk", output);

            result.Success.Should().BeTrue();
            result.FileCount.Should().Be(1);
            result.Warning.Should().Contain("some methods");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
