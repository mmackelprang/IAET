namespace Prybar.Core.Utilities;

/// <summary>Replaces a file in one step, so an interrupted write leaves the previous version and never half a file.</summary>
public static class AtomicFile
{
    public static Task WriteAllTextAsync(string path, string content, CancellationToken ct = default) =>
        WriteAsync(path, temporary => File.WriteAllTextAsync(temporary, content, ct), ct);

    public static Task WriteAllBytesAsync(string path, ReadOnlyMemory<byte> content, CancellationToken ct = default) =>
        WriteAsync(path, temporary => File.WriteAllBytesAsync(temporary, content, ct), ct);

    /// <summary>
    /// Replaces files that belong together: all of them, or none when one cannot be written. A process that is killed in
    /// between can still leave some new and some old ones, and files that end with <c>.tmp</c>.
    /// </summary>
    /// <param name="files">The files, whose folders must exist.</param>
    /// <param name="ct">Cancels the run as long as no file is replaced.</param>
    public static Task WriteAllTextsAsync(IReadOnlyList<(string Path, string Content)> files, CancellationToken ct = default) =>
        WriteAllTextsAsync(files, (from, to) => ReplaceAsync(from, to, CancellationToken.None), ct);

    /// <param name="files">The files.</param>
    /// <param name="replace">Moves the first file over the second one.</param>
    /// <param name="ct">Cancels the run.</param>
    internal static async Task WriteAllTextsAsync(IReadOnlyList<(string Path, string Content)> files, Func<string, string, Task> replace, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(files);
        var run = Guid.NewGuid().ToString("N");
        var staged = files.Select(f => new StagedFile(f.Path, f.Content, $"{f.Path}.{run}.new.tmp", $"{f.Path}.{run}.old.tmp")).ToList();
        var replaced = new List<StagedFile>();
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var current = "";
        try
        {
            foreach (var (path, _, _, _) in staged.Where(f => File.Exists(f.Path) && new FileInfo(f.Path).IsReadOnly))
                throw new IOException($"{path} is read-only. Allow writing to it, and run this again. {Unchanged}");
            foreach (var file in staged)
            {
                current = file.Path;
                await WriteNewAsync(file.New, file.Path, temporary => File.WriteAllTextAsync(temporary, file.Content, ct)).ConfigureAwait(false);
                if (File.Exists(file.Path))
                    File.Copy(file.Path, file.Old);
            }
            ct.ThrowIfCancellationRequested();
            foreach (var file in staged)
            {
                current = file.Path;
                await replace(file.New, file.Path).ConfigureAwait(false);
                replaced.Add(file);
            }
        }
        catch (Exception ex) when (current.Length > 0 && ex is IOException or UnauthorizedAccessException)
        {
            var message = $"{current} could not be written: {ex.Message} {await UndoAsync(staged, replaced, kept, replace).ConfigureAwait(false)}";
            throw FileInUse.Is(ex) ? FileInUse.Error(message, ex) : new IOException(message, ex);
        }
        finally
        {
            foreach (var file in staged)
            {
                TryDelete(file.New);
                if (!kept.Contains(file.Old))
                    TryDelete(file.Old);
            }
        }
    }

    private const string Unchanged = "Every file is as it was before.";

    private sealed record StagedFile(string Path, string Content, string New, string Old);

    /// <summary>Puts back every file that it can, and says how each one is now.</summary>
    /// <param name="staged">All files.</param>
    /// <param name="replaced">Those that have the new content.</param>
    /// <param name="kept">Receives the copies that must stay, because they are the only earlier version.</param>
    /// <param name="replace">Moves the first file over the second one.</param>
    private static async Task<string> UndoAsync(List<StagedFile> staged, List<StagedFile> replaced, HashSet<string> kept, Func<string, string, Task> replace)
    {
        var states = new List<string>();
        foreach (var file in replaced)
        {
            var hadEarlier = File.Exists(file.Old);
            try
            {
                if (hadEarlier)
                    await replace(file.Old, file.Path).ConfigureAwait(false);
                else
                    File.Delete(file.Path);
                states.Add($"{file.Path} {(hadEarlier ? "was put back" : "was removed again")}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (hadEarlier)
                    kept.Add(file.Old);
                states.Add($"{file.Path} has the new content{(hadEarlier ? $", and its earlier content is in {file.Old}" : "; it did not exist before")} ({ex.Message.TrimEnd('.')}).");
            }
        }
        // Without a new content that stayed, there is nothing to tell per file.
        return states.Exists(s => s.Contains(" has the new content", StringComparison.Ordinal))
            ? string.Join(' ', states.Concat(staged.Except(replaced).Select(f => $"{f.Path} was not changed.")))
            : Unchanged;
    }

    /// <summary>A file that is left over is no reason to hide the error that came first.</summary>
    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task WriteAsync(string path, Func<string, Task> write, CancellationToken ct)
    {
        // In the same folder, because a move is only one step within a volume.
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await WriteNewAsync(temporary, path, write).ConfigureAwait(false);
            await ReplaceAsync(temporary, path, ct).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(temporary); // Does nothing after a successful move.
        }
    }

    /// <summary>
    /// Writes the file that will replace another one, with the mode of that one. It has the mode before it has content, so
    /// that nobody can read in between what only its owner may read. On Windows, files have no mode.
    /// </summary>
    private static async Task WriteNewAsync(string temporary, string path, Func<string, Task> write)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path))
        {
            await write(temporary).ConfigureAwait(false);
            return;
        }
        var mode = File.GetUnixFileMode(path);
        await using (new FileStream(temporary, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }).ConfigureAwait(false))
        {
        }
        await write(temporary).ConfigureAwait(false);
        try
        {
            File.SetUnixFileMode(temporary, mode);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Some file systems have no modes. The file is then readable for its owner only, or as the system sets it.
        }
    }

    /// <summary>Windows refuses to replace a file while another program reads it, which is over in a moment.</summary>
    private static async Task ReplaceAsync(string temporary, string path, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temporary, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < FileInUse.Attempts && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(FileInUse.Pause, ct).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException ex) when (FileInUse.IsOpenElsewhere(path))
            {
                throw FileInUse.Error($"{path} could not be replaced, because another program has it open.", ex);
            }
        }
    }
}
