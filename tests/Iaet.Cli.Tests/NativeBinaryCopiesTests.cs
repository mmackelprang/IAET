using FluentAssertions;
using Iaet.Cli.Commands;
using Iaet.Core.Models;
using Iaet.Native;

namespace Iaet.Cli.Tests;

public sealed class NativeBinaryCopiesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("iaet-copies-").FullName;
    private List<NativeBinaryInfo> _known = [];

    private FileInfo Write(string relative, string content)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return new FileInfo(path);
    }

    /// <summary>One <c>native analyze --binary</c> run: copy the file and record the entry. Returns the name of the copy.</summary>
    private async Task<string> RunAsync(FileInfo file)
    {
        var copies = new NativeBinaryCopies(_dir, _known);
        var (path, note) = await copies.AddAsync(file, default);
        var name = Path.GetFileName(path);
        (note is not null).Should().Be(name != file.Name);
        var relative = "native/binaries/" + name;
        _known = NativeCommand.MergeBinaries(_known,
            [new NativeBinaryInfo { Path = relative, Format = BinaryFormat.Pe, Sha256 = await NativeAnalysisCache.HashFileAsync(path), SourcePath = copies.SourceOf(relative) }]);
        return name;
    }

    [Fact]
    public async Task Files_with_one_name_keep_their_own_copy_across_runs()
    {
        var a = Write("a/core.dll", "first");
        var b = Write("b/core.dll", "second");

        (await RunAsync(a)).Should().Be("core.dll");
        (await RunAsync(b)).Should().Be("b_core.dll");
        (await RunAsync(b)).Should().Be("b_core.dll");
        (await RunAsync(Write("c/core.dll", "first"))).Should().Be("core.dll", "the same name and bytes are the same entry");

        Write("a/core.dll", "rebuilt");
        (await RunAsync(a)).Should().Be("core.dll", "a rebuilt file replaces its own entry");

        _known.Should().HaveCount(2);
        (await File.ReadAllTextAsync(Path.Combine(_dir, "native/binaries/core.dll"))).Should().Be("rebuilt");
        (await File.ReadAllTextAsync(Path.Combine(_dir, "native/binaries/b_core.dll"))).Should().Be("second");
    }

    [Fact]
    public async Task An_entry_without_a_known_source_is_not_overwritten()
    {
        _known = [new NativeBinaryInfo { Path = "native/binaries/core.dll", Sha256 = "old", Format = BinaryFormat.Pe }];

        (await RunAsync(Write("a/core.dll", "new"))).Should().Be("a_core.dll");
    }

    [Fact]
    public async Task The_projects_own_copy_is_analyzed_in_place()
    {
        await RunAsync(Write("a/core.dll", "first"));

        (await RunAsync(new FileInfo(Path.Combine(_dir, "native", "binaries", "core.dll")))).Should().Be("core.dll");
        _known.Should().ContainSingle().Which.SourcePath.Should().EndWith("core.dll").And.Contain("a");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
