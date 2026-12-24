using System.Security.Cryptography;
using System.Text;
using Prybar.Core.Utilities;

namespace Prybar.Specification;

/// <summary>Reads the copies for a run that does not make them. It changes nothing, and says what does not fit. Call it under <see cref="SpecStore.LockAsync"/>.</summary>
internal static class EvidenceReader
{
    public const string IndexName = "evidence/" + EvidenceCopies.IndexFile;
    public const string MakeAgain = "Run `prybar spec facts` again.";

    /// <returns>The files, and why they cannot be trusted; null when they can.</returns>
    public static async Task<(IReadOnlyList<EvidenceFile> Files, string? Problem)> ReadIndexAsync(string specFolder, string? sha256, CancellationToken ct)
    {
        var path = Path.Combine(specFolder, EvidenceCopies.FolderName, EvidenceCopies.IndexFile);
        try
        {
            if (!File.Exists(path))
                return ([], $"the copies of the evidence are missing. {MakeAgain}");
            var isOther = !HashOf(await ReadBytesAsync(path, ct).ConfigureAwait(false)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
            var files = await EvidenceCopies.ReadIndexAsync(specFolder, ct).ConfigureAwait(false);
            return (files, isOther ? $"the copies of the evidence are not those from which the facts in spec.json were read. {MakeAgain}" : null);
        }
        catch (InvalidDataException ex)
        {
            return ([], ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], $"it cannot be read: {ex.Message}");
        }
    }

    /// <returns>The text of a copy; null with the reason when it is missing or is not the one in the index.</returns>
    public static async Task<(string? Text, string? Problem)> ReadAsync(string specFolder, EvidenceFile file, CancellationToken ct)
    {
        var path = Path.Combine(specFolder, EvidenceCopies.FolderName, file.File);
        try
        {
            if (!File.Exists(path))
                return (null, $"the copy is missing. {MakeAgain}");
            var bytes = await ReadBytesAsync(path, ct).ConfigureAwait(false);
            return HashOf(bytes) == file.CopySha256 ? (Encoding.UTF8.GetString(bytes), null) : (null, $"the copy was changed after it was made. {MakeAgain}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"the copy cannot be read: {ex.Message}");
        }
    }

    private static async Task<byte[]> ReadBytesAsync(string path, CancellationToken ct)
    {
        var stream = await FileInUse.OpenReadAsync(path, ct).ConfigureAwait(false);
        await using var closing = stream.ConfigureAwait(false);
        using var content = new MemoryStream();
        await stream.CopyToAsync(content, ct).ConfigureAwait(false);
        return content.ToArray();
    }

    private static string HashOf(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));
}
