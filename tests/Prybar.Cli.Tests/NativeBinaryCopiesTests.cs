using FluentAssertions;
using Prybar.Cli.Commands;
using Prybar.Core.Models;
using Prybar.Native;

namespace Prybar.Cli.Tests;

public sealed class NativeBinaryCopiesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("prybar-copies-").FullName;
    private List<NativeBinaryInfo> _known = [];

    private FileInfo Write(string relative, string content)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return new FileInfo(path);
    }

    private async Task<string> RunAsync(FileInfo file) => (await RunAsync([file])).Single();

    /// <summary>One <c>native analyze --binary</c> run: copy the files and record the entries. Returns the names of the copies.</summary>
    private async Task<List<string>> RunAsync(params FileInfo[] files)
    {
        var copies = new NativeBinaryCopies(_dir, _known);
        var names = new List<string>();
        foreach (var file in files.OrderByDescending(copies.IsOwn))
        {
            var (path, note) = await copies.AddAsync(file, default);
            var name = Path.GetFileName(path);
            (note is not null).Should().Be(name != file.Name);
            names.Add(name);
        }
        foreach (var name in names)
        {
            var relative = "native/binaries/" + name;
            _known = NativeCommand.MergeBinaries(_known, [copies.Describe(new NativeBinaryInfo
            {
                Path = relative,
                Format = BinaryFormat.Pe,
                Sha256 = await NativeAnalysisCache.HashFileAsync(Path.Combine(_dir, relative)),
            })]);
        }
        return names;
    }

    private string Stored(string name) => File.ReadAllText(Path.Combine(_dir, "native", "binaries", name));

    [Fact]
    public async Task Files_with_one_name_keep_their_own_copy_across_runs()
    {
        var a = Write("a/core.dll", "first");
        var b = Write("b/core.dll", "second");

        (await RunAsync(a)).Should().Be("core.dll");
        (await RunAsync(b)).Should().Be("b_core.dll");
        (await RunAsync(b)).Should().Be("b_core.dll");

        Write("a/core.dll", "rebuilt");
        (await RunAsync(a)).Should().Be("core.dll", "a rebuilt file replaces its own entry");

        _known.Should().HaveCount(2);
        Stored("core.dll").Should().Be("rebuilt");
        Stored("b_core.dll").Should().Be("second");
    }

    [Fact]
    public async Task A_rebuilt_file_does_not_replace_an_entry_that_another_file_uses()
    {
        var a = Write("a/core.dll", "first");
        await RunAsync(a);
        (await RunAsync(Write("b/core.dll", "first"))).Should().Be("core.dll", "the same name and bytes are the same entry");

        Write("a/core.dll", "rebuilt");
        (await RunAsync(a)).Should().Be("a_core.dll");
        Write("a/core.dll", "rebuilt again");
        (await RunAsync(a)).Should().Be("a_core.dll", "that is its own entry now");

        _known.Should().HaveCount(2);
        Stored("core.dll").Should().Be("first");
        Stored("a_core.dll").Should().Be("rebuilt again");
    }

    [Fact]
    public async Task One_run_does_not_store_two_different_files_in_one_entry()
    {
        var a = Write("a/core.dll", "first");
        await RunAsync(a);
        var b = Write("b/core.dll", "first");
        Write("a/core.dll", "rebuilt");

        (await RunAsync(b, a)).Should().Equal("core.dll", "a_core.dll");

        Stored("core.dll").Should().Be("first");
        Stored("a_core.dll").Should().Be("rebuilt");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_placed_in_the_folder_by_hand_is_not_overwritten(bool named)
    {
        var own = Write("native/binaries/core.dll", "by hand");
        var other = Write("a/core.dll", "other");

        (await RunAsync(named ? [other, own] : [other])).Should().Equal(named ? ["core.dll", "a_core.dll"] : ["a_core.dll"]);

        Stored("core.dll").Should().Be("by hand");
        Stored("a_core.dll").Should().Be("other");
    }

    [Fact]
    public async Task A_copy_named_together_with_its_rebuilt_source_is_kept()
    {
        var a = Write("a/core.dll", "first");
        await RunAsync(a);
        Write("a/core.dll", "rebuilt");

        (await RunAsync(a, new FileInfo(Path.Combine(_dir, "native", "binaries", "core.dll")))).Should().Equal("core.dll", "a_core.dll");
        Write("a/core.dll", "rebuilt again");
        (await RunAsync(a)).Should().Be("a_core.dll");

        Stored("core.dll").Should().Be("first");
    }

    [Fact]
    public async Task A_copy_left_by_a_stopped_run_is_used_again()
    {
        var a = Write("a/core.dll", "first");
        await new NativeBinaryCopies(_dir, []).AddAsync(a, default);

        (await RunAsync(a)).Should().Be("core.dll");
    }

    [Fact]
    public async Task A_read_only_source_can_be_analyzed_again()
    {
        var a = Write("a/core.dll", "first");
        a.IsReadOnly = true;
        await RunAsync(a);
        var copy = new FileInfo(Path.Combine(_dir, "native", "binaries", "core.dll"));
        copy.IsReadOnly.Should().BeFalse();

        copy.IsReadOnly = true; // as earlier versions left it
        a.IsReadOnly = false;
        Write("a/core.dll", "rebuilt");
        a.IsReadOnly = true;
        (await RunAsync(a)).Should().Be("core.dll");

        Stored("core.dll").Should().Be("rebuilt");
        a.Refresh();
        a.IsReadOnly.Should().BeTrue("only the copy may change");
        a.IsReadOnly = false;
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
