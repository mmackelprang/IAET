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

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
