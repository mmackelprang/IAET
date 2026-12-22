namespace Iaet.Cli.Commands;

/// <summary>
/// Lets one run at a time read, merge and write the knowledge files of a project. The lock is an open file, so it ends
/// with the process. The file itself stays: on Linux, deleting it would let two runs lock two different files.
/// </summary>
internal static class KnowledgeLock
{
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <param name="knowledgePath">The file that is about to be merged, named in the error.</param>
    /// <param name="lockPath">The file to hold open; its folder must exist.</param>
    /// <param name="patience">How long to wait for another run.</param>
    /// <param name="ct">Cancels the wait.</param>
    public static async Task<IDisposable> AcquireAsync(string knowledgePath, string lockPath, TimeSpan patience, CancellationToken ct)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                if (TimeProvider.System.GetElapsedTime(started) >= patience)
                    throw new CliException($"{knowledgePath} was not updated, because another run of iaet kept it locked for {patience.TotalSeconds:0} seconds ({lockPath}). Run this again when the other run has finished.", ex);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
        }
    }
}
