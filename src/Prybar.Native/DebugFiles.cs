using System.Buffers;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Prybar.Core.Models;

namespace Prybar.Native;

/// <summary>
/// Finds the debug file (PDB) that a Windows program names and keeps a copy in the project. The recorded path is text
/// from an untrusted file: nothing is opened over the network because of it, no link is followed, and only its last part,
/// the name, is ever stored or shown, because the folder can hold the name of a person.
/// </summary>
public static class DebugFiles
{
    /// <summary>In <c>native/</c> of the project, with one folder for each program.</summary>
    public const string Folder = "debug-files";

    internal const long MaxBytes = 2L * 1024 * 1024 * 1024;
    private const int HashDigits = 12;
    private const int MaxNameLength = 200;
    private const int MaxEntries = 64;
    private const int MaxEntryBytes = 4096;
    private const int SignatureLength = 4;
    private const string Extension = ".pdb";

    /// <summary>An empty file beside a copy that Ghidra has loaded. The name cannot be that of a debug file.</summary>
    private const string Marker = "loaded";

    /// <summary>Every .NET program with a starter names one of these. They stay with Microsoft, so nobody can look for them.</summary>
    private static readonly string[] OfDotNetStarters = ["apphost.pdb", "singlefilehost.pdb"];
    private static readonly SearchValues<char> NotInFolders = SearchValues.Create("<>:\"|?*");

    /// <summary>The path that the linker wrote into the program (CodeView entry); null when there is none or it is damaged.</summary>
    public static string? RecordedPath(string programPath)
    {
        ArgumentNullException.ThrowIfNull(programPath);
        try
        {
            using var stream = File.OpenRead(programPath);
            return RecordedPath(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? RecordedPath(Stream program)
    {
        try
        {
            using var pe = new PEReader(program, PEStreamOptions.LeaveOpen);
            return pe.ReadDebugDirectory().Take(MaxEntries).Where(e => e.Type == DebugDirectoryEntryType.CodeView)
                .Select(e => PathOf(pe, program, e)).FirstOrDefault(path => !string.IsNullOrEmpty(path));
        }
#pragma warning disable CA1031 // The reader throws many kinds of errors for damaged files.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>Null for an entry that is damaged or has another form, such as NB09 and NB11, which name no debug file.</summary>
    private static string? PathOf(PEReader pe, Stream program, DebugDirectoryEntry entry)
    {
        long start = (uint)entry.DataPointer, size = (uint)entry.DataSize;
        if (size is < SignatureLength or > MaxEntryBytes || start + size > program.Length)
            return null;
        var data = new byte[size];
        program.Position = start;
        program.ReadExactly(data);
        if (data.AsSpan().StartsWith("NB10"u8))
            return OldPathOf(data);
        try
        {
            return data.AsSpan().StartsWith("RSDS"u8) ? pe.ReadCodeViewDebugDirectoryData(entry).Path : null;
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The entry of linkers before Visual C++ 7: signature, offset, time stamp and age with four bytes each, then the path
    /// in the code page of the computer that built the program. That is not known, so every character outside ASCII
    /// becomes a question mark, with which neither a name nor a folder is used.
    /// </summary>
    private static string? OldPathOf(ReadOnlySpan<byte> entry)
    {
        const int PathStart = 16;
        if (entry.Length <= PathStart)
            return null;
        var path = entry[PathStart..];
        var end = path.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? path : path[..end]);
    }

    /// <summary>The last part of a recorded path; null when it is not a plain name of a PDB file that a user can have.</summary>
    internal static string? NameOf(string? recordedPath)
    {
        if (recordedPath is null)
            return null;
        var name = recordedPath[(recordedPath.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.Length <= MaxNameLength
            && name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)
            && name.All(c => char.IsLetterOrDigit(c) || " ._-+".Contains(c, StringComparison.Ordinal))
            && !AppInventoryScanner.IsDeviceName(name)
            && !OfDotNetStarters.Contains(name, StringComparer.OrdinalIgnoreCase)
            ? name : null;
    }

    /// <summary>
    /// Looks for the debug file under its recorded name, first in <paramref name="sourceFolder"/>, then in the recorded
    /// folder when that is on a fixed drive of this computer. Whether it belongs to the program is left to Ghidra.
    /// </summary>
    /// <param name="programPath">The program, or a copy of it.</param>
    /// <param name="sourceFolder">The folder the program came from; null for the one it is in.</param>
    internal static FileInfo? Find(string programPath, string? sourceFolder) => Find(programPath, sourceFolder, FixedDrive);

    /// <param name="programPath">The program.</param>
    /// <param name="sourceFolder">The folder it came from.</param>
    /// <param name="fixedDrive">Gives the root folder of a drive; null when it is not a fixed one.</param>
    internal static FileInfo? Find(string programPath, string? sourceFolder, Func<char, string?> fixedDrive)
    {
        ArgumentNullException.ThrowIfNull(programPath);
        return Find(RecordedPath(programPath), [sourceFolder ?? Path.GetDirectoryName(Path.GetFullPath(programPath))!], fixedDrive);
    }

    private static FileInfo? Find(string? recorded, IReadOnlyList<string> sourceFolders, Func<char, string?> fixedDrive)
    {
        if (recorded is null || NameOf(recorded) is not { } name)
            return null;
        try
        {
            return sourceFolders.Select(folder => PlainFile(Path.Combine(folder, name))).FirstOrDefault(file => file is not null)
                ?? InRecordedFolder(recorded, name, fixedDrive);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A pipe or a device has no length either, and opening one could wait forever.</summary>
    internal static bool HasContent(FileInfo file) => file.Exists && file.Length > 0;

    private static FileInfo? PlainFile(string path) => new FileInfo(path) is { LinkTarget: null } file && HasContent(file) ? file : null;

    private static string? FixedDrive(char letter) =>
        OperatingSystem.IsWindows() && new DriveInfo(letter.ToString()).DriveType == DriveType.Fixed ? $"{letter}:\\" : null;

    /// <summary>
    /// Goes down folder by folder, because each can be a link that leads to another computer. Here every special folder or
    /// file counts as one, also a mounted drive or a file that is only stored online.
    /// </summary>
    private static FileInfo? InRecordedFolder(string recorded, string name, Func<char, string?> fixedDrive)
    {
        if (LocalFolders(recorded) is not { } folders || fixedDrive(recorded[0]) is not { } path)
            return null;
        foreach (var folder in folders)
        {
            path = Path.Combine(path, folder);
            if (!IsPlain(new DirectoryInfo(path)))
                return null;
        }
        var file = new FileInfo(Path.Combine(path, name));
        return IsPlain(file) && HasContent(file) ? file : null;

        static bool IsPlain(FileSystemInfo entry) => entry.Exists && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    /// <summary>The folders of a path like <c>C:\work\shop\shop.pdb</c>; null when it has another form or could lead out of them.</summary>
    private static string[]? LocalFolders(string recorded)
    {
        if (recorded.Length < 3 || !char.IsAsciiLetter(recorded[0]) || recorded[1] != ':' || recorded[2] != '\\')
            return null;
        var folders = recorded[3..].Split('\\', '/')[..^1];
        // Windows drops dots and spaces at the end, so ".. " would be "..".
        return folders.All(f => f.Length > 0 && f[^1] is not ('.' or ' ') && !f.AsSpan().ContainsAny(NotInFolders) && !AppInventoryScanner.IsDeviceName(f) && !f.Any(char.IsControl)) ? folders : null;
    }

    /// <summary>
    /// Copies the debug file to <c>native/debug-files/&lt;program&gt;/&lt;content&gt;/&lt;name&gt;</c>, so that later runs do
    /// not need the original. Another file of that name has another folder, so it never replaces this one. Returns the
    /// copy, or null when that was not possible.
    /// </summary>
    internal static async Task<string?> CopyIntoProjectAsync(FileInfo pdb, string programSha256, string nativeDirectory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdb);
        ArgumentNullException.ThrowIfNull(programSha256);
        ArgumentNullException.ThrowIfNull(nativeDirectory);
        string? target = null;
        try
        {
            if (!HasContent(pdb) || await HashAsync(pdb.FullName, MaxBytes, ct).ConfigureAwait(false) is not { } sha)
                return null;
            if (HasLinkedFolder(target = PathInProject(pdb.Name, programSha256, sha, nativeDirectory)))
                return target = null;
            if (await HasHashAsync(target, sha, ct).ConfigureAwait(false))
                return target;
            // What a stopped run leaves in this folder is removed by a later one.
            using var run = new RunDirectory(Path.Combine(nativeDirectory, "work"));
            var copy = Path.Combine(run.FullPath, pdb.Name);
            if (await CopyAsync(pdb.FullName, copy, MaxBytes, ct).ConfigureAwait(false) is not { } copied)
                return null;
            // It can have changed since the first look.
            target = PathInProject(pdb.Name, programSha256, copied, nativeDirectory);
            if (HasLinkedFolder(target))
                return target = null;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // A link at this place is replaced; the file it leads to stays as it is.
            if (new FileInfo(target) is { Exists: true, LinkTarget: null })
                File.SetAttributes(target, FileAttributes.Normal);
            File.Move(copy, target, overwrite: true);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another run can have stored the same file in the meantime. The folder has the hash in its name.
            return target is not null && PlainFile(target) is not null ? target : null;
        }
    }

    /// <summary>
    /// The path to give to the analysis. The copy in the project that Ghidra has loaded for the same program comes first,
    /// then a file that <see cref="Find(string, string?)"/> finds, then the newest copy. A file that is found is copied
    /// into the project when Ghidra is the engine for this program. When it is not, or the copying fails, the path is
    /// that of the file itself, and the analysis says so if it cannot be read. Null when there is no debug file.
    /// </summary>
    /// <param name="programPath">The program, or a copy of it.</param>
    /// <param name="sourceFolders">The folders the program came from; none for the one it is in.</param>
    /// <param name="nativeDirectory">The folder <c>native</c> of the project.</param>
    /// <param name="options">The options of the analysis, which decide the engine.</param>
    /// <param name="ct">Cancels reading and copying.</param>
    public static async Task<ProvidedDebugFile?> ProvideAsync(string programPath, IReadOnlyList<string> sourceFolders, string nativeDirectory,
        NativeAnalysisOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(programPath);
        ArgumentNullException.ThrowIfNull(sourceFolders);
        ArgumentNullException.ThrowIfNull(options);
        nativeDirectory = Path.GetFullPath(nativeDirectory);
        var recorded = RecordedPath(programPath);
        if (NameOf(recorded) is not { } name)
            return null;
        var image = await File.ReadAllBytesAsync(programPath, ct).ConfigureAwait(false);
        var sha = Convert.ToHexStringLower(SHA256.HashData(image));

        foreach (var loaded in LoadedCopies(name, sha, nativeDirectory))
        {
            if (await FitsFolderAsync(loaded, ct).ConfigureAwait(false))
                return InProject(loaded.FullName);
        }

        var folders = sourceFolders.Count > 0 ? sourceFolders : [Path.GetDirectoryName(Path.GetFullPath(programPath))!];
        if (Find(recorded, folders, FixedDrive) is not { } found)
            return InProject(NewestCopy(name, sha, nativeDirectory));
        if (!EngineRun.StartsWithGhidra(image, Path.GetFileName(programPath), options))
            return new ProvidedDebugFile(found.FullName);
        return InProject(await CopyIntoProjectAsync(found, sha, nativeDirectory, ct).ConfigureAwait(false))
            ?? (CanRead(found) ? null : InProject(NewestCopy(name, sha, nativeDirectory)))
            ?? new ProvidedDebugFile(found.FullName);

        ProvidedDebugFile? InProject(string? copy) => copy is null ? null : new ProvidedDebugFile(copy) { NativeDirectory = nativeDirectory };
    }

    private static string PathInProject(string name, string programSha256, string sha256, string nativeDirectory) =>
        Path.Combine(nativeDirectory, Folder, programSha256[..HashDigits], sha256[..HashDigits], name);

    private static string? NewestCopy(string name, string programSha256, string nativeDirectory) =>
        Copies(name, programSha256, nativeDirectory).MaxBy(f => f.LastWriteTimeUtc)?.FullName;

    /// <summary>The copies that Ghidra has loaded for this program, the last one first.</summary>
    private static IEnumerable<FileInfo> LoadedCopies(string name, string programSha256, string nativeDirectory) =>
        Copies(name, programSha256, nativeDirectory)
            .Select(copy => (Copy: copy, Marker: new FileInfo(Path.Combine(copy.DirectoryName!, Marker))))
            .Where(c => c.Marker is { Exists: true, LinkTarget: null })
            .OrderByDescending(c => c.Marker.LastWriteTimeUtc)
            .Select(c => c.Copy);

    private static List<FileInfo> Copies(string name, string programSha256, string nativeDirectory)
    {
        try
        {
            var folder = new DirectoryInfo(Path.Combine(nativeDirectory, Folder, programSha256[..HashDigits]));
            return !folder.Exists ? [] : folder.EnumerateDirectories()
                .Select(d => PlainFile(Path.Combine(d.FullName, name))).OfType<FileInfo>().Where(f => !HasLinkedFolder(f.FullName)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Whether a copy still has the content that its folder is named after.</summary>
    private static async Task<bool> FitsFolderAsync(FileInfo copy, CancellationToken ct)
    {
        try
        {
            return await HashAsync(copy.FullName, MaxBytes, ct).ConfigureAwait(false) is { } sha && sha[..HashDigits] == copy.Directory!.Name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Remembers for the copy in the project with this content whether Ghidra loaded it, so that later runs take it
    /// before any other. The path is made here from the project's own folder, and no link is followed.
    /// </summary>
    internal static void SetLoaded(ProvidedDebugFile file, string name, string sha256, string programSha256, bool loaded)
    {
        // Another path means that the content changed after the copy was made.
        if (file.NativeDirectory is not { } native || PathInProject(name, programSha256, sha256, native) is var copy && copy != file.Path)
            return;
        try
        {
            var marker = new FileInfo(Path.Combine(Path.GetDirectoryName(copy)!, Marker));
            if (HasLinkedFolder(copy) || marker.LinkTarget is not null)
                return;
            if (loaded && marker.Exists)
            {
                marker.LastWriteTimeUtc = DateTime.UtcNow;
            }
            else if (loaded)
            {
                using var created = new FileStream(marker.FullName, FileMode.CreateNew, FileAccess.Write);
            }
            else if (marker.Exists)
            {
                // A read-only file could not be deleted on Windows.
                marker.Attributes = FileAttributes.Normal;
                marker.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another run does the same, or the folder is read-only. Then the copy is only not preferred.
        }
    }

    /// <summary>Whether one of the folders between <c>native/</c> and this copy leads to another place.</summary>
    private static bool HasLinkedFolder(string copy)
    {
        var content = new FileInfo(copy).Directory!;
        return content.LinkTarget is not null || content.Parent!.LinkTarget is not null || content.Parent.Parent!.LinkTarget is not null;
    }

    private static bool CanRead(FileInfo file)
    {
        try
        {
            using var stream = file.OpenRead();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>False also when the file is not there or cannot be read.</summary>
    private static async Task<bool> HasHashAsync(string path, string sha256, CancellationToken ct)
    {
        try
        {
            return PlainFile(path) is not null && await HashAsync(path, MaxBytes, ct).ConfigureAwait(false) == sha256;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Returns the hash; null when the file has more bytes than the limit.</summary>
    internal static async Task<string?> HashAsync(string path, long maxBytes, CancellationToken ct)
    {
        var source = File.OpenRead(path);
        await using (source.ConfigureAwait(false))
            return await CopyAsync(source, Stream.Null, maxBytes, ct).ConfigureAwait(false);
    }

    /// <summary>Writes a new file and returns the hash of what is in it; null when the source has more bytes than the limit.</summary>
    internal static async Task<string?> CopyAsync(string path, string newPath, long maxBytes, CancellationToken ct)
    {
        var source = File.OpenRead(path);
        await using (source.ConfigureAwait(false))
        {
            var target = new FileStream(newPath, FileMode.CreateNew, FileAccess.Write);
            await using (target.ConfigureAwait(false))
                return await CopyAsync(source, target, maxBytes, ct).ConfigureAwait(false);
        }
    }

    private static async Task<string?> CopyAsync(Stream source, Stream target, long maxBytes, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[256 * 1024];
        long total = 0;
        while (await source.ReadAsync(buffer, ct).ConfigureAwait(false) is var read and > 0)
        {
            if ((total += read) > maxBytes)
                return null;
            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}

/// <summary>A debug file for one analysis. Only <see cref="DebugFiles.ProvideAsync"/> can say that it is a copy in the project.</summary>
/// <param name="Path">Where it is; that can be beside the user's own files.</param>
public sealed record ProvidedDebugFile(string Path)
{
    /// <summary>The folder <c>native</c> of the project when Prybar made this copy in it; null for any other file.</summary>
    internal string? NativeDirectory { get; init; }
}

/// <summary>The debug file that a program names, as far as one analysis can use it.</summary>
/// <param name="Name">Its name, without the recorded folder.</param>
/// <param name="Path">Where it is; null when it was not found.</param>
/// <param name="Sha256">Its content; null when it was not found or could not be read.</param>
/// <param name="Problem">Why a file that was found cannot be used, as the end of a sentence.</param>
internal sealed record RecordedDebugFile(string Name, string? Path, string? Sha256, string? Problem)
{
    // These two starts are stored in knowledge and compared later; do not reword.
    internal const string NoteStart = "The debug file ";
    internal const string NotFoundStart = "The program names a debug file (";

    /// <summary>Returns null when the program names none, or none with a plain name.</summary>
    public static async Task<RecordedDebugFile?> ReadAsync(byte[] program, string? path, CancellationToken ct, long maxBytes = DebugFiles.MaxBytes)
    {
        using var stream = new MemoryStream(program, writable: false);
        if (DebugFiles.NameOf(DebugFiles.RecordedPath(stream)) is not { } name)
            return null;
        if (path is null || !DebugFiles.HasContent(new FileInfo(path)))
            return new RecordedDebugFile(name, null, null, null);
        try
        {
            var sha = await DebugFiles.HashAsync(path, maxBytes, ct).ConfigureAwait(false);
            return new RecordedDebugFile(name, path, sha, sha is null ? "is larger than 2 GB"
                : await IsOfDotNetAsync(path, ct).ConfigureAwait(false) ? "is a debug file of .NET, which Ghidra cannot read," : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new RecordedDebugFile(name, path, null, null).Unreadable();
        }
    }

    /// <summary>A portable PDB, which has nothing but the name in common with those of Windows programs.</summary>
    private static async Task<bool> IsOfDotNetAsync(string path, CancellationToken ct)
    {
        var start = new byte[4];
        var file = File.OpenRead(path);
        await using (file.ConfigureAwait(false))
            await file.ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        return start.AsSpan().SequenceEqual("BSJB"u8);
    }

    /// <summary>The file, when it can be given to Ghidra.</summary>
    public RecordedDebugFile? Usable => Path is not null && Problem is null ? this : null;

    public RecordedDebugFile Unreadable() => this with { Sha256 = null, Problem = "could not be read" };

    /// <summary>Ghidra gave no useful result with it.</summary>
    public RecordedDebugFile Harmful() => this with { Problem = "made Ghidra fail" };

    /// <summary>Remembers for later runs how Ghidra got on with the file. One that could not be read says nothing about that.</summary>
    public void Remember(ProvidedDebugFile file, string programSha256, bool loaded)
    {
        if (Sha256 is not null)
            DebugFiles.SetLoaded(file, Name, Sha256, programSha256, loaded && Problem is null);
    }

    /// <param name="loaded">Whether Ghidra loaded a debug file; null when the functions are not from Ghidra.</param>
    public DebugFileInfo InfoFor(bool? loaded) => new(Name, StateFor(loaded), Sha256);

    private DebugFileState StateFor(bool? loaded) =>
        loaded == true ? DebugFileState.Used // Also one that Ghidra found by itself, where its user told it to look.
        : Path is null ? DebugFileState.NotFound
        : loaded is null || Problem is not null ? DebugFileState.NotUsed
        : DebugFileState.Refused;

    /// <summary>What a reader of the functions must know about it; null when there is nothing to say.</summary>
    /// <param name="loaded">As for <see cref="InfoFor"/>.</param>
    public string? NoteFor(bool? loaded) => StateFor(loaded) switch
    {
        DebugFileState.NotFound => $"{NotFoundStart}{Name}) that was not found; function names are made up by the engine.",
        DebugFileState.Refused => $"{NoteStart}{Name} could not be loaded by Ghidra, because it belongs to another build or is damaged, and was not used.",
        DebugFileState.NotUsed when Problem is not null => $"{NoteStart}{Name} {Problem} and was not used.",
        _ => null,
    };
}
