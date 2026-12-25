using System.Buffers;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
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
    private const int MaxNameLength = 200;
    private const int MaxEntryBytes = 4096;
    private const string Extension = ".pdb";
    private static readonly SearchValues<char> NotInFolders = SearchValues.Create("<>:\"|?*");

    /// <summary>Windows opens a device for these names, whatever the folder and the extension.</summary>
    private static readonly HashSet<string> Devices = new(
        ["CON", "PRN", "AUX", "NUL", .. "0123456789¹²³".SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })], StringComparer.OrdinalIgnoreCase);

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
            return pe.ReadDebugDirectory().FirstOrDefault(e => e.Type == DebugDirectoryEntryType.CodeView) is { Type: DebugDirectoryEntryType.CodeView, DataSize: <= MaxEntryBytes } entry
                ? pe.ReadCodeViewDebugDirectoryData(entry).Path : null;
        }
#pragma warning disable CA1031 // The reader throws many kinds of errors for damaged files.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>The last part of a recorded path; null when it is not a plain name of a PDB file.</summary>
    internal static string? NameOf(string? recordedPath)
    {
        if (recordedPath is null)
            return null;
        var name = recordedPath[(recordedPath.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.Length <= MaxNameLength
            && name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)
            && name.All(c => char.IsLetterOrDigit(c) || " ._-+".Contains(c, StringComparison.Ordinal))
            && !Devices.Contains(name[..name.IndexOf('.', StringComparison.Ordinal)].TrimEnd())
            ? name : null;
    }

    /// <summary>
    /// Looks for the debug file under its recorded name, first in <paramref name="sourceFolder"/>, then in the recorded
    /// folder when that is on a fixed drive of this computer. Whether it belongs to the program is left to Ghidra.
    /// </summary>
    /// <param name="programPath">The program, or a copy of it.</param>
    /// <param name="sourceFolder">The folder the program came from; null for the one it is in.</param>
    public static FileInfo? Find(string programPath, string? sourceFolder) => Find(programPath, sourceFolder, FixedDrive);

    /// <param name="programPath">The program.</param>
    /// <param name="sourceFolder">The folder it came from.</param>
    /// <param name="fixedDrive">Gives the root folder of a drive; null when it is not a fixed one.</param>
    internal static FileInfo? Find(string programPath, string? sourceFolder, Func<char, string?> fixedDrive)
    {
        if (RecordedPath(programPath) is not { } recorded || NameOf(recorded) is not { } name)
            return null;
        try
        {
            if ((sourceFolder ?? Path.GetDirectoryName(Path.GetFullPath(programPath))) is { } folder && PlainFile(Path.Combine(folder, name)) is { } beside)
                return beside;
            return InRecordedFolder(recorded, name, fixedDrive);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static FileInfo? PlainFile(string path) => new FileInfo(path) is { Exists: true, LinkTarget: null } file ? file : null;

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
        return IsPlain(file) ? file : null;

        static bool IsPlain(FileSystemInfo entry) => entry.Exists && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    /// <summary>The folders of a path like <c>C:\work\shop\shop.pdb</c>; null when it has another form or could lead out of them.</summary>
    private static string[]? LocalFolders(string recorded)
    {
        if (recorded.Length < 3 || !char.IsAsciiLetter(recorded[0]) || recorded[1] != ':' || recorded[2] != '\\')
            return null;
        var folders = recorded[3..].Split('\\', '/')[..^1];
        // Windows drops dots and spaces at the end, so ".. " would be "..".
        return folders.All(f => f.Length > 0 && f[^1] is not ('.' or ' ') && !f.AsSpan().ContainsAny(NotInFolders) && !f.Any(char.IsControl)) ? folders : null;
    }

    /// <summary>
    /// Copies the debug file to <c>native/debug-files/&lt;program&gt;/&lt;name&gt;</c>, so that later runs do not need the
    /// original. Returns the copy, or null when that was not possible.
    /// </summary>
    public static string? CopyIntoProject(FileInfo pdb, string programSha256, string nativeDirectory)
    {
        ArgumentNullException.ThrowIfNull(pdb);
        ArgumentNullException.ThrowIfNull(programSha256);
        ArgumentNullException.ThrowIfNull(nativeDirectory);
        var target = new FileInfo(PathInProject(pdb.Name, programSha256, nativeDirectory));
        try
        {
            if (pdb.Length > MaxBytes)
                return null;
            if (IsSame(pdb, target))
                return target.FullName;
            // What a stopped run leaves in this folder is removed by a later one.
            using var run = new RunDirectory(Path.Combine(nativeDirectory, "work"));
            var copy = pdb.CopyTo(Path.Combine(run.FullPath, pdb.Name));
            // Windows neither replaces nor deletes a read-only file.
            File.SetAttributes(copy.FullName, FileAttributes.Normal);
            target.Directory!.Create();
            target.Refresh();
            if (target.Exists)
                File.SetAttributes(target.FullName, FileAttributes.Normal);
            File.Move(copy.FullName, target.FullName, overwrite: true);
            return target.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another run can have stored the same file in the meantime.
            return IsSame(pdb, target) ? target.FullName : null;
        }
    }

    /// <summary>
    /// The path to give to the analysis: a copy in the project of the file that <see cref="Find(string, string?)"/>
    /// returns, else the copy that an earlier run made. When nothing could be copied it is the file itself, and the
    /// analysis says so if it cannot read it either. Null when there is no debug file.
    /// </summary>
    /// <param name="programPath">The program, or a copy of it.</param>
    /// <param name="sourceFolder">The folder the program came from; null for the one it is in.</param>
    /// <param name="nativeDirectory">The folder <c>native</c> of the project.</param>
    /// <param name="ct">Cancels the reading of the program.</param>
    public static async Task<string?> ProvideAsync(string programPath, string? sourceFolder, string nativeDirectory, CancellationToken ct = default)
    {
        if (NameOf(RecordedPath(programPath)) is not { } name)
            return null;
        var sha = await NativeAnalysisCache.HashFileAsync(programPath, ct).ConfigureAwait(false);
        var earlier = PlainFile(PathInProject(name, sha, nativeDirectory))?.FullName;
        if (Find(programPath, sourceFolder) is not { } found)
            return earlier;
        return CopyIntoProject(found, sha, nativeDirectory) ?? (earlier is null || CanRead(found) ? found.FullName : earlier);
    }

    private static string PathInProject(string name, string programSha256, string nativeDirectory) =>
        Path.Combine(nativeDirectory, Folder, programSha256[..12], name);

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

    private static bool IsSame(FileInfo a, FileInfo b)
    {
        try
        {
            b.Refresh();
            return b.Exists && a.Length == b.Length && Hash(a).AsSpan().SequenceEqual(Hash(b));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        static byte[] Hash(FileInfo file)
        {
            using var stream = file.OpenRead();
            return SHA256.HashData(stream);
        }
    }
}

/// <summary>The debug file that a program names, as far as one analysis can use it.</summary>
/// <param name="Name">Its name, without the recorded folder.</param>
/// <param name="Path">Where it is; null when it was not found.</param>
/// <param name="Sha256">Its content; null when it was not found or cannot be used.</param>
/// <param name="Problem">Why a file that was found cannot be used, as the end of a sentence.</param>
internal sealed record RecordedDebugFile(string Name, string? Path, string? Sha256, string? Problem)
{
    /// <summary>Returns null when the program names none, or none with a plain name.</summary>
    public static async Task<RecordedDebugFile?> ReadAsync(byte[] program, string? path, CancellationToken ct, long maxBytes = DebugFiles.MaxBytes)
    {
        using var stream = new MemoryStream(program, writable: false);
        if (DebugFiles.NameOf(DebugFiles.RecordedPath(stream)) is not { } name)
            return null;
        if (path is null || !File.Exists(path))
            return new RecordedDebugFile(name, null, null, null);
        try
        {
            return new FileInfo(path).Length > maxBytes
                ? new RecordedDebugFile(name, path, null, "is larger than 2 GB")
                : new RecordedDebugFile(name, path, await NativeAnalysisCache.HashFileAsync(path, ct).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new RecordedDebugFile(name, path, null, null).Unreadable();
        }
    }

    public RecordedDebugFile Unreadable() => this with { Sha256 = null, Problem = "could not be read" };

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
        DebugFileState.NotFound => $"The program names a debug file ({Name}) that was not found; function names are made up by the engine.",
        DebugFileState.Refused => $"The debug file {Name} belongs to another build and was not used.",
        DebugFileState.NotUsed when Problem is not null => $"The debug file {Name} {Problem} and was not used.",
        _ => null,
    };
}
