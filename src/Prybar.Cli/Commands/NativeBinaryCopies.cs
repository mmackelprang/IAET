using Prybar.Core.Models;
using Prybar.Native;

namespace Prybar.Cli.Commands;

/// <summary>
/// Copies <c>--binary</c> files into <c>native/binaries/</c>. A file keeps its own copy: the same source path replaces
/// it, the same name with the same bytes shares it, and any other file of that name gets a new name. A copy that is
/// shared, was used in this run or is not in knowledge is never replaced by other bytes.
/// </summary>
internal sealed class NativeBinaryCopies(string projectDirectory, IEnumerable<NativeBinaryInfo> known)
{
    private const string Folder = "native/binaries/";

    private readonly string _directory = Path.Combine(projectDirectory, "native", "binaries");
    private readonly List<Copy> _copies = known
        .Where(b => b.Path.StartsWith(Folder, StringComparison.OrdinalIgnoreCase))
        .Select(b => new Copy(b.Path[Folder.Length..], b.SourcePath, b.Sha256) { IsShared = b.IsSharedCopy })
        .ToList();

    /// <summary>The folder of each file that was given in this run, with the full path of its copy.</summary>
    private readonly List<(string Copy, string Folder)> _folders = [];

    /// <summary>The folders that a copy stands for in this run. Files with the same name and bytes share one copy.</summary>
    public IReadOnlyList<string> SourceFoldersOf(string copy) =>
        [.. _folders.Where(f => f.Copy.Equals(copy, StringComparison.OrdinalIgnoreCase)).Select(f => f.Folder)];

    /// <summary>True for a file that already is in the project's folder.</summary>
    public bool IsOwn(FileInfo file) => Path.GetRelativePath(_directory, file.FullName) == file.Name;

    /// <summary>
    /// Returns the full path of the copy, and a note when it has another name than the file. Files for which
    /// <see cref="IsOwn"/> is true must be added first.
    /// </summary>
    public async Task<(string Path, string? Note)> AddAsync(FileInfo file, CancellationToken ct)
    {
        var sha = await NativeAnalysisCache.HashFileAsync(file.FullName, ct).ConfigureAwait(false);
        var sameName = _copies.Find(c => c.Name.Equals(file.Name, StringComparison.OrdinalIgnoreCase));
        if (IsOwn(file))
        {
            if (sameName is null)
                _copies.Add(sameName = new Copy(file.Name, null, sha));
            sameName.Sha256 = sha;
            sameName.IsUsed = true;
            _folders.Add((file.FullName, _directory));
            return (file.FullName, null);
        }

        // Left by a run that was stopped, or placed there by hand.
        if (sameName is null && await HasBytesAsync(Path.Combine(_directory, file.Name), sha, ct).ConfigureAwait(false))
            _copies.Add(sameName = new Copy(file.Name, null, sha));

        var fromHere = _copies.Where(c => file.FullName.Equals(c.Source, StringComparison.OrdinalIgnoreCase)).ToList();
        var copy = fromHere.Find(c => c.Sha256 == sha) ?? fromHere.Find(c => !c.IsShared && !c.IsUsed);
        if (copy is null && sameName?.Sha256 == sha)
        {
            copy = sameName;
            copy.IsShared = true;
        }

        Directory.CreateDirectory(_directory);
        if (copy is null)
        {
            // Another file still needs these, so a later run must not replace them either.
            fromHere.ForEach(c => c.IsShared = true);
            _copies.Add(copy = new Copy(CopyToNewName(file), file.FullName, sha));
        }
        else if (!await HasBytesAsync(Path.Combine(_directory, copy.Name), sha, ct).ConfigureAwait(false))
        {
            var existing = new FileInfo(Path.Combine(_directory, copy.Name));
            if (existing.Exists)
                existing.IsReadOnly = false;
            file.CopyTo(existing.FullName, overwrite: true).IsReadOnly = false;
        }

        copy.Sha256 = sha;
        copy.IsUsed = true;
        _folders.Add((Path.Combine(_directory, copy.Name), file.DirectoryName!));
        return (Path.Combine(_directory, copy.Name), copy.Name.Equals(file.Name, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"{file.FullName} is stored as {copy.Name}, because another file named {file.Name} is already in the project.");
    }

    /// <summary>Adds where the copy came from, for the runs that follow.</summary>
    public NativeBinaryInfo Describe(NativeBinaryInfo info) =>
        _copies.Find(c => info.Path.Equals(Folder + c.Name, StringComparison.OrdinalIgnoreCase)) is { } copy
            ? info with { SourcePath = copy.Source, IsSharedCopy = copy.IsShared } : info;

    private string CopyToNewName(FileInfo file)
    {
        for (var attempt = 0; ; attempt++)
        {
            var name = NativeCommand.UniqueDestinationName(file, _copies.Select(c => c.Name).Concat(Directory.EnumerateFiles(_directory).Select(f => Path.GetFileName(f))));
            var destination = Path.Combine(_directory, name);
            try
            {
                file.CopyTo(destination, overwrite: false).IsReadOnly = false;
                return name;
            }
            catch (IOException) when (attempt < 20 && File.Exists(destination))
            {
                // Another run took the name in the meantime.
            }
        }
    }

    private static async Task<bool> HasBytesAsync(string path, string sha, CancellationToken ct)
    {
        try
        {
            return File.Exists(path) && await NativeAnalysisCache.HashFileAsync(path, ct).ConfigureAwait(false) == sha;
        }
        catch (IOException)
        {
            return false; // Another run is still writing it.
        }
    }

    private sealed class Copy(string name, string? source, string sha256)
    {
        public string Name { get; } = name;
        public string? Source { get; } = source;
        public string Sha256 { get; set; } = sha256;
        public bool IsShared { get; set; }
        public bool IsUsed { get; set; }
    }
}
