namespace Iaet.Core.Utilities;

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
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary); // Does nothing after a successful move.
        }
    }
}
