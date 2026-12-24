namespace Prybar.Core.Utilities;

/// <summary>Tells a file that another program has open, which can be over in a moment, from one that is damaged or not allowed.</summary>
public static class FileInUse
{
    private const int SharingViolation = unchecked((int)0x80070020);

    /// <summary>How often, and with which pause, an operation on such a file is tried: two seconds in all.</summary>
    internal const int Attempts = 40;
    internal static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);

    /// <summary>Whether the file is open elsewhere, and not, for example, the disk full or the path too long.</summary>
    public static bool Is(Exception exception) => exception is IOException && (exception.HResult == SharingViolation || (OperatingSystem.IsWindows()
        ? (exception.HResult & 0xFFFF) is 32 or 33 // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        : exception.HResult is 11 or 35)); // EWOULDBLOCK on Linux and on macOS

    /// <summary>An error for which <see cref="Is"/> is true.</summary>
    public static IOException Error(string message, Exception? inner = null) => new(message, inner) { HResult = SharingViolation };

    /// <summary>Opens a file for reading, and waits a moment for a program that has it open.</summary>
    public static async Task<FileStream> OpenReadAsync(string path, CancellationToken ct = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.OpenRead(path);
            }
            catch (IOException ex) when (attempt < Attempts && Is(ex))
            {
                await Task.Delay(Pause, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Holds a file open as a lock for one run at a time, and waits for another run that has it. The lock ends with the
    /// process. The file itself stays: on Linux, deleting it would let two runs lock two different files.
    /// </summary>
    /// <param name="path">The file to hold open; its folder must exist.</param>
    /// <param name="patience">How long to wait. After that the error is one for which <see cref="Is"/> is true.</param>
    /// <param name="ct">Cancels the wait.</param>
    public static async Task<IDisposable> LockAsync(string path, TimeSpan patience, CancellationToken ct = default)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (Is(ex) && TimeProvider.System.GetElapsedTime(started) < patience)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Windows reports "access denied" for replacing an open file, so this looks for the cause.</summary>
    internal static bool IsOpenElsewhere(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Is(ex);
        }
    }
}
