using FluentAssertions;
using Iaet.Android.Decompilation;

namespace Iaet.Android.Tests.Decompilation;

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
}
