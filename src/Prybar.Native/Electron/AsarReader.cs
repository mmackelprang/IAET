using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;

namespace Prybar.Native.Electron;

/// <summary>A file in an archive. The path is only a label: it comes from the archive and is never used to write a file.</summary>
/// <param name="Path">Path in the archive, with forward slashes.</param>
/// <param name="Offset">Position in the archive file.</param>
/// <param name="Size">Length in bytes, inside the archive file.</param>
internal sealed record AsarEntry(string Path, long Offset, int Size);

/// <summary>The files of an archive that can be read, and how many entries cannot, by reason.</summary>
internal sealed record AsarContent(IReadOnlyList<AsarEntry> Entries, IReadOnlyDictionary<string, int> Skipped, int TotalFiles);

/// <summary>
/// Reads the file table of an Electron <c>.asar</c> archive: a JSON tree behind a 16-byte head, followed by the data of the
/// files. Every number and name in it is untrusted.
/// </summary>
internal static class AsarReader
{
    public const string UnsafeName = "a name with path parts or control characters";
    public const string Link = "a link";
    public const string OutsideArchive = "a script stored next to the archive (.unpacked)";
    public const string Damaged = "a wrong place, size or type";
    public const string Overlapping = "a place that overlaps another file";
    public const string Duplicate = "the path of another file";
    public const string TooDeep = "too many folders above it";
    public const string TooMany = "over the limit of entries";

    internal const int MaxHeader = 64 * 1024 * 1024;
    internal const int MaxEntries = 200_000;
    internal const int MaxDepth = 100;
    private const int MaxPath = 1_000;

    /// <exception cref="InvalidDataException">The head or the JSON is damaged.</exception>
    public static AsarContent Read(Stream archive)
    {
        archive.Position = 0;
        var head = new byte[16];
        if (archive.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length)
            throw new InvalidDataException("The archive ends inside its head.");
        // Two pickles: the length of the header, and the header with the length of its JSON.
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
        var jsonSize = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12));
        if (BinaryPrimitives.ReadUInt32LittleEndian(head) != 4 || headerSize < 8 || jsonSize > headerSize - 8 || 8 + (long)headerSize > archive.Length)
            throw new InvalidDataException("The lengths in the head of the archive do not fit the file.");
        if (jsonSize > MaxHeader)
            throw new InvalidDataException($"The file table is larger than {MaxHeader / (1024 * 1024)} MB.");

        var json = new byte[jsonSize];
        archive.ReadExactly(json);
        try
        {
            // Each folder is two levels of JSON.
            using var table = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = (2 * MaxDepth) + 10 });
            return new Reading(8 + (long)headerSize, archive.Length).Read(table.RootElement);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The file table is not valid JSON, or has too many folders in each other.", ex);
        }
    }

    private sealed class Reading(long dataStart, long archiveLength)
    {
        private readonly List<AsarEntry> _entries = [];
        private readonly Dictionary<string, int> _skipped = new(StringComparer.Ordinal);
        private readonly HashSet<string> _paths = new(StringComparer.Ordinal);
        private int _files;
        private int _seen;

        public AsarContent Read(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The file table has no list of files.");
            ReadFolder(files, string.Empty, 0);
            return new AsarContent(WithoutOverlaps(), _skipped, _files);
        }

        private void ReadFolder(JsonElement files, string prefix, int depth)
        {
            foreach (var item in files.EnumerateObject())
            {
                if (++_seen > MaxEntries)
                {
                    Skip(TooMany);
                    return;
                }
                var isFolder = item.Value.ValueKind == JsonValueKind.Object && item.Value.TryGetProperty("files", out _);
                if (!isFolder)
                    _files++;
                if (!IsPlainName(item.Name) || prefix.Length + item.Name.Length > MaxPath)
                    Skip(UnsafeName);
                else if (item.Value.ValueKind != JsonValueKind.Object)
                    Skip(Damaged);
                else if (item.Value.TryGetProperty("link", out _))
                    Skip(Link);
                else if (isFolder && depth >= MaxDepth)
                    Skip(TooDeep);
                else if (isFolder && item.Value.GetProperty("files") is { ValueKind: JsonValueKind.Object } children)
                    ReadFolder(children, prefix + item.Name + "/", depth + 1);
                else
                    ReadFile(item.Value, prefix + item.Name);
            }
        }

        private void ReadFile(JsonElement entry, string path)
        {
            if (entry.TryGetProperty("unpacked", out var unpacked) && unpacked.ValueKind == JsonValueKind.True)
            {
                // Native modules lie there too. The inventory lists all of these files on their own.
                if (ElectronAnalyzer.IsScript(path) && !ElectronAnalyzer.IsPackage(path))
                    Skip(OutsideArchive);
                return;
            }
            // The place is a text, because it can be too large for a number in JavaScript.
            if (!entry.TryGetProperty("size", out var sizeValue) || sizeValue.ValueKind != JsonValueKind.Number || !sizeValue.TryGetInt32(out var size) || size < 0
                || !entry.TryGetProperty("offset", out var offsetValue) || offsetValue.ValueKind != JsonValueKind.String
                || !long.TryParse(offsetValue.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
                || offset > archiveLength - dataStart - size)
            {
                Skip(Damaged);
                return;
            }
            if (!_paths.Add(path))
                Skip(Duplicate);
            else
                _entries.Add(new AsarEntry(path, dataStart + offset, size));
        }

        /// <summary>Files with the same content can share one place. A place that only partly overlaps is made up.</summary>
        private List<AsarEntry> WithoutOverlaps()
        {
            var kept = new List<AsarEntry>();
            long end = 0;
            AsarEntry? last = null;
            foreach (var entry in _entries.OrderBy(e => e.Offset).ThenByDescending(e => e.Size))
            {
                if (entry.Size > 0 && entry.Offset < end && (entry.Offset != last!.Offset || entry.Size != last.Size))
                {
                    Skip(Overlapping);
                    continue;
                }
                kept.Add(entry);
                if (entry.Size == 0)
                    continue;
                last = entry;
                end = entry.Offset + entry.Size;
            }
            return kept;
        }

        private void Skip(string reason) => _skipped[reason] = _skipped.GetValueOrDefault(reason) + 1;

        private static bool IsPlainName(string name) =>
            name is not ("" or "." or "..") && !name.AsSpan().ContainsAny("/\\:") && !name.Any(char.IsControl);
    }
}
