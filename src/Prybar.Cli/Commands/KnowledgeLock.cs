using Prybar.Core.Utilities;

namespace Prybar.Cli.Commands;

/// <summary>
/// Lets one run at a time read, merge and write the knowledge files of a project. The lock is an open file, so it ends
/// with the process. The file itself stays: on Linux, deleting it would let two runs lock two different files.
/// </summary>
internal static class KnowledgeLock
{
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Held for a whole <c>--app</c> run. Such a run replaces the copies of the application before it analyzes them, so
    /// a second one at the same time would exchange the files under the first.
    /// </summary>
    public static IDisposable AcquireForApp(string nativeDirectory)
    {
        try
        {
            return new FileStream(Path.Combine(nativeDirectory, "app-run.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!FileInUse.Is(ex))
                throw new CliException($"The lock of this project cannot be set: {ex.Message} Nothing was analyzed.", ex);
            throw new CliException("Another --app run is working on this project, which holds one application. Run this again when it has finished. Nothing was analyzed.", ex);
        }
    }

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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!FileInUse.Is(ex))
                    throw new CliException($"{knowledgePath} was not updated, because its lock cannot be set: {ex.Message}", ex);
                if (TimeProvider.System.GetElapsedTime(started) >= patience)
                    throw new CliException($"{knowledgePath} was not updated, because another run of prybar kept it locked for {patience.TotalSeconds:0} seconds ({lockPath}). Run this again when the other run has finished.", ex);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
        }
    }
}
