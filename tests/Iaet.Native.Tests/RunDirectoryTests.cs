using FluentAssertions;

namespace Iaet.Native.Tests;

public sealed class RunDirectoryTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("iaet-run-").FullName;

    [Fact]
    public void A_new_run_removes_what_dead_runs_left_and_spares_a_live_one()
    {
        var dead = Directory.CreateDirectory(Path.Combine(_work, "run-dead")).FullName;
        File.WriteAllText(Path.Combine(dead, ".lock"), string.Empty);
        File.WriteAllText(Path.Combine(dead, ".sweep-1.tmp"), "x");
        var cache = Directory.CreateDirectory(Path.Combine(_work, "cache")).FullName;
        var old = Path.Combine(cache, ".sweep-1-2-3.tmp");
        var recent = Path.Combine(cache, ".sweep-4-5-6.tmp");
        var result = Path.Combine(cache, "key.tsv");
        foreach (var file in new[] { old, recent, result })
            File.WriteAllText(file, "x");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(result, DateTime.UtcNow.AddDays(-2));

        using var live = new RunDirectory(_work);
        File.WriteAllText(Path.Combine(live.FullPath, ".sweep-2.tmp"), "x");
        string second;
        using (var other = new RunDirectory(_work))
            second = other.FullPath;

        Directory.Exists(dead).Should().BeFalse();
        Directory.Exists(second).Should().BeFalse("a run removes its own folder");
        File.Exists(Path.Combine(live.FullPath, ".sweep-2.tmp")).Should().BeTrue();
        File.Exists(old).Should().BeFalse();
        File.Exists(recent).Should().BeTrue("nothing tells whether it is still being written");
        File.Exists(result).Should().BeTrue();
    }

    public void Dispose() => Directory.Delete(_work, recursive: true);
}
