using FluentAssertions;
using Iaet.Cli.Commands;

namespace Iaet.Cli.Tests;

public sealed class KnowledgeLockTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("iaet-lock-").FullName;

    private Task<IDisposable> AcquireAsync(TimeSpan patience) =>
        KnowledgeLock.AcquireAsync("native-binaries.json", Path.Combine(_dir, "knowledge.lock"), patience, default);

    [Fact]
    public async Task One_run_at_a_time_merges()
    {
        var path = Path.Combine(_dir, "count.txt");
        await File.WriteAllTextAsync(path, "0");

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(async () =>
        {
            using var held = await AcquireAsync(TimeSpan.FromSeconds(30));
            var count = int.Parse(await File.ReadAllTextAsync(path), System.Globalization.CultureInfo.InvariantCulture);
            await Task.Delay(20);
            await File.WriteAllTextAsync(path, $"{count + 1}");
        })));

        (await File.ReadAllTextAsync(path)).Should().Be("5");
    }

    [Fact]
    public async Task The_wait_ends_with_an_error_that_names_the_file()
    {
        using var held = await AcquireAsync(TimeSpan.Zero);

        var act = () => AcquireAsync(TimeSpan.FromMilliseconds(150));

        (await act.Should().ThrowAsync<CliException>()).WithMessage("native-binaries.json was not updated*another run*knowledge.lock*");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
