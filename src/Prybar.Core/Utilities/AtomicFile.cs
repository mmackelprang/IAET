namespace Prybar.Core.Utilities;

/// <summary>Replaces a file in one step, so an interrupted write leaves the previous version and never half a file.</summary>
public static class AtomicFile
{
    public static async Task WriteAllTextAsync(string path, string content, CancellationToken ct = default)
    {
        // In the same folder, because a move is only one step within a volume.
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, content, ct).ConfigureAwait(false);
            await ReplaceAsync(temporary, path, ct).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(temporary); // Does nothing after a successful move.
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
