using FluentAssertions;
using Prybar.Core.Utilities;

namespace Prybar.Core.Tests.Utilities;

public sealed class AtomicFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("prybar-atomic-").FullName;

    [Fact]
    public async Task Waits_for_a_program_that_is_reading_the_file()
    {
        var path = Path.Combine(_dir, "knowledge.json");
        await File.WriteAllTextAsync(path, "old");
        using var reader = File.OpenRead(path);
        _ = Task.Delay(200).ContinueWith(_ => reader.Dispose(), TaskScheduler.Default);

        await AtomicFile.WriteAllTextAsync(path, "new");

        (await File.ReadAllTextAsync(path)).Should().Be("new");
        Directory.GetFiles(_dir).Should().ContainSingle();
    }

    [Fact]
    public async Task A_file_that_stays_open_elsewhere_is_named_as_the_cause()
    {
        var path = Path.Combine(_dir, "knowledge.json");
        await File.WriteAllTextAsync(path, "old");
        using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

        (await FluentActions.Awaiting(() => FileInUse.OpenReadAsync(path)).Should().ThrowAsync<IOException>()).Which.Should().Match<IOException>(ex => FileInUse.Is(ex));
        // Other systems replace a file that is open.
        if (OperatingSystem.IsWindows())
            (await FluentActions.Awaiting(() => AtomicFile.WriteAllTextAsync(path, "new")).Should().ThrowAsync<IOException>().WithMessage("*another program has it open*")).Which.Should().Match<IOException>(ex => FileInUse.Is(ex));
        FileInUse.Is(new IOException("disk full")).Should().BeFalse();
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite)]
    [InlineData(UnixFileMode.UserRead)]
    public async Task A_file_keeps_its_mode(UnixFileMode mode)
    {
        // Files on Windows have none.
        if (OperatingSystem.IsWindows())
            return;
        var path = Path.Combine(_dir, "answers.json");
        await File.WriteAllTextAsync(path, "old");
        File.SetUnixFileMode(path, mode);

        await AtomicFile.WriteAllTextAsync(path, "new");
        (await File.ReadAllTextAsync(path)).Should().Be("new");
        File.GetUnixFileMode(path).Should().Be(mode);

        await AtomicFile.WriteAllBytesAsync(path, new byte[] { 65 });
        File.GetUnixFileMode(path).Should().Be(mode);

        if (!mode.HasFlag(UnixFileMode.UserWrite))
            return;
        await AtomicFile.WriteAllTextsAsync([(path, "newer")]);
        (await File.ReadAllTextAsync(path)).Should().Be("newer");
        File.GetUnixFileMode(path).Should().Be(mode);
    }

    [Fact]
    public async Task Files_that_belong_together_are_all_replaced_or_none()
    {
        string[] paths = [Path.Combine(_dir, "a.md"), Path.Combine(_dir, "b.md"), Path.Combine(_dir, "c.md")];
        await File.WriteAllTextAsync(paths[0], "old");

        await AtomicFile.WriteAllTextsAsync([.. paths.Take(2).Select(p => (p, "new"))]);
        paths.Take(2).Select(File.ReadAllText).Should().Equal("new", "new");

        // The last one cannot be written, because a folder has its name.
        File.Delete(paths[1]);
        Directory.CreateDirectory(paths[2]);
        (await FluentActions.Awaiting(() => AtomicFile.WriteAllTextsAsync([.. paths.Select(p => (p, "newer"))])).Should().ThrowAsync<Exception>()).Which.Should().Match(ex => ex is IOException || ex is UnauthorizedAccessException);

        (await File.ReadAllTextAsync(paths[0])).Should().Be("new");
        Directory.GetFiles(_dir).Should().Equal(paths[0]);
    }

    [Fact]
    public async Task When_one_file_cannot_be_put_back_the_others_are_and_each_state_is_told()
    {
        string[] paths = [Path.Combine(_dir, "a.md"), Path.Combine(_dir, "b.md"), Path.Combine(_dir, "c.md")];
        foreach (var path in paths)
            await File.WriteAllTextAsync(path, "old");

        var error = (await FluentActions.Awaiting(() => AtomicFile.WriteAllTextsAsync([.. paths.Select(p => (p, "new"))], Replace, CancellationToken.None)).Should().ThrowAsync<IOException>()).Which;

        paths.Select(File.ReadAllText).Should().Equal("new", "old", "old");
        error.Message.Should().StartWith($"{paths[2]} could not be written: c.md is full.").And.Contain($"{paths[0]} has the new content").And.Contain($"{paths[1]} was put back").And.Contain($"{paths[2]} was not changed");
        var kept = Directory.GetFiles(_dir).Except(paths).Should().ContainSingle().Which;
        (await File.ReadAllTextAsync(kept)).Should().Be("old");
        error.Message.Should().Contain(kept);

        Task Replace(string from, string to)
        {
            if (to == paths[2])
                throw new IOException("c.md is full.");
            if (to == paths[0] && from.Contains(".old.", StringComparison.Ordinal))
                throw new IOException("a.md is open.");
            File.Move(from, to, overwrite: true);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_read_only_file_is_named_and_leaves_nothing_behind()
    {
        string[] paths = [Path.Combine(_dir, "a.md"), Path.Combine(_dir, "b.md")];
        foreach (var path in paths)
            await File.WriteAllTextAsync(path, "old");
        File.SetAttributes(paths[1], FileAttributes.ReadOnly);
        try
        {
            (await FluentActions.Awaiting(() => AtomicFile.WriteAllTextsAsync([.. paths.Select(p => (p, "new"))])).Should().ThrowAsync<IOException>()).Which.Message.Should().Contain($"{paths[1]} is read-only");
        }
        finally
        {
            File.SetAttributes(paths[1], FileAttributes.Normal);
        }

        Directory.GetFiles(_dir).Order(StringComparer.Ordinal).Should().Equal(paths);
        paths.Select(File.ReadAllText).Should().Equal("old", "old");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
