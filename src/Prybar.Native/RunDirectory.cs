namespace Prybar.Native;

/// <summary>
/// Temporary folder of one run of zword, or of one debug file while it is copied into the project. A lock file stays open while the run lives, so a later run can tell folders
/// left by a killed process from those still in use, and removes only the former.
/// </summary>
internal sealed class RunDirectory : IDisposable
{
    private const string Prefix = "run-";
    private const string LockName = ".lock";
    private static readonly TimeSpan OldEnough = TimeSpan.FromDays(1);

    private readonly FileStream _lock;

    public RunDirectory(string workDirectory)
    {
        RemoveAbandoned(workDirectory);
        FullPath = Path.Combine(workDirectory, Prefix + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(FullPath);
        _lock = new FileStream(Path.Combine(FullPath, LockName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    }

    public string FullPath { get; }

    /// <summary>A folder that cannot be deleted now is removed by a later run.</summary>
    public void Dispose()
    {
        _lock.Dispose();
        TryDelete(FullPath);
    }

    private static void RemoveAbandoned(string workDirectory)
    {
        if (!Directory.Exists(workDirectory))
            return;
        foreach (var directory in Directory.EnumerateDirectories(workDirectory, Prefix + "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }).Where(d => !IsInUse(d)))
            TryDelete(directory);

        // Earlier versions let zword write next to the cache. Nothing marks those files as in use, so only old ones go.
        var cache = Path.Combine(workDirectory, "cache");
        if (!Directory.Exists(cache))
            return;
        foreach (var file in Directory.EnumerateFiles(cache, "*.tmp").Where(f => IsOld(File.GetLastWriteTimeUtc(f))))
            TryDeleteFile(file);
    }

    private static bool IsInUse(string directory)
    {
        var lockPath = Path.Combine(directory, LockName);
        // Without a lock file the folder was either just created or only partly deleted.
        if (!File.Exists(lockPath))
            return !IsOld(Directory.GetCreationTimeUtc(directory));
        try
        {
            using var stream = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool IsOld(DateTime utc) => DateTime.UtcNow - utc > OldEnough;

    private static void TryDelete(string directory)
    {
        try
        {
            PrepareDelete(new DirectoryInfo(directory));
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still open somewhere; a later run tries again.
        }
    }

    /// <summary>
    /// Zword marks its copy of the binary read-only, which blocks deletion on Windows. Links are removed first, because
    /// what they point to is not ours and .NET cannot delete a folder with a junction in one step.
    /// </summary>
    private static void PrepareDelete(DirectoryInfo directory)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos().ToList())
        {
            if (entry.LinkTarget is not null)
                entry.Delete();
            else if (entry is DirectoryInfo child)
                PrepareDelete(child);
            else if (entry is FileInfo { IsReadOnly: true } file)
                file.IsReadOnly = false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still open somewhere; a later run tries again.
        }
    }
}
