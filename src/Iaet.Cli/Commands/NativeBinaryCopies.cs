using Iaet.Core.Models;
using Iaet.Native;

namespace Iaet.Cli.Commands;

/// <summary>
/// Copies <c>--binary</c> files into <c>native/binaries/</c>. A file keeps its own copy: the same source path replaces
/// it, the same name with the same bytes reuses it, and any other file of that name gets a new name.
/// </summary>
internal sealed class NativeBinaryCopies(string projectDirectory, IEnumerable<NativeBinaryInfo> known)
{
    private const string Folder = "native/binaries/";

    private readonly List<(string Name, string? Source, string Sha256)> _copies = known
        .Where(b => b.Path.StartsWith(Folder, StringComparison.OrdinalIgnoreCase))
        .Select(b => (b.Path[Folder.Length..], b.SourcePath, b.Sha256))
        .ToList();

    /// <summary>Returns the full path of the copy, and a note when it has another name than the file.</summary>
    public async Task<(string Path, string? Note)> AddAsync(FileInfo file, CancellationToken ct)
    {
        var directory = Path.Combine(projectDirectory, "native", "binaries");
        var relative = Path.GetRelativePath(directory, file.FullName);
        if (relative == Path.GetFileName(relative))
            return (file.FullName, null); // already the project's own copy

        var sha = await NativeAnalysisCache.HashFileAsync(file.FullName, ct).ConfigureAwait(false);
        var index = _copies.FindIndex(c => file.FullName.Equals(c.Source, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            index = _copies.FindIndex(c => c.Sha256 == sha && c.Name.Equals(file.Name, StringComparison.OrdinalIgnoreCase));

        var name = index >= 0 ? _copies[index].Name : NativeCommand.UniqueDestinationName(file, _copies.Select(c => c.Name));
        if (index < 0)
            _copies.Add((name, file.FullName, sha));
        else
            _copies[index] = (name, _copies[index].Source ?? file.FullName, sha);

        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, name);
        File.Copy(file.FullName, destination, overwrite: true);
        return (destination, name.Equals(file.Name, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"{file.FullName} is stored as {name}, because another file named {file.Name} is already in the project.");
    }

    /// <summary>Where the copy at this project-relative path came from.</summary>
    public string? SourceOf(string projectRelativePath) =>
        _copies.Find(c => projectRelativePath.Equals(Folder + c.Name, StringComparison.OrdinalIgnoreCase)).Source;
}
