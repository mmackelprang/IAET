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

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
