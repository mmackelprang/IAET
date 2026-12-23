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
    public const string TooDeep = "too many folders above it (counted once for a whole folder)";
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
            return new Reading(8 + (long)headerSize, archive.Length).Read(json);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("The file table is not valid JSON.", ex);
        }
    }

    /// <summary>Reads the table in one pass, so that one bad entry costs only itself and depth costs no stack.</summary>
    private sealed class Reading(long dataStart, long archiveLength)
    {
        private readonly List<AsarEntry> _entries = [];
        private readonly Dictionary<string, int> _skipped = new(StringComparer.Ordinal);
        private readonly HashSet<string> _paths = new(StringComparer.Ordinal);
        private int _files;
        private int _seen;

        /// <summary>An entry whose object is being read, and the entries that were found before it.</summary>
        private sealed class Entry(string? path, int found, bool isOver)
        {
            public string? Path { get; } = path;
            public int Found { get; } = found;
            public bool IsOver { get; } = isOver;
            public bool HasFiles { get; set; }
            public bool HasBadFiles { get; set; }
            public bool IsLink { get; set; }
            public bool IsUnpacked { get; set; }
            public int Size { get; set; } = -1;
            public long Offset { get; set; } = -1;
        }

        public AsarContent Read(byte[] json)
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = int.MaxValue });
            var root = new Entry(string.Empty, 0, false);
            // Folders whose list of files is open. The one on top holds the next name.
            var folders = new Stack<Entry>();
            var current = reader.Read() && reader.TokenType == JsonTokenType.StartObject ? root : null;
            while (current is not null || folders.Count > 0)
            {
                reader.Read();
                if (current is not null)
                {
                    if (reader.TokenType == JsonTokenType.EndObject)
                    {
                        if (current != root)
                            Finish(current);
                        current = null;
                    }
                    else if (ReadProperty(ref reader, current))
                    {
                        folders.Push(current);
                        current = null;
                    }
                }
                else if (reader.TokenType == JsonTokenType.EndObject)
                {
                    current = folders.Pop();
                }
                else
                {
                    current = StartEntry(ref reader, folders);
                }
            }
            // Behind the end there may only be space.
            while (reader.Read())
            {
            }
            if (!root.HasFiles)
                throw new InvalidDataException("The file table has no list of files.");
            return new AsarContent(WithoutOverlaps(), _skipped, _files);
        }

        /// <summary>Starts at the name of an entry. Null when the entry has no object or is passed over as a whole.</summary>
        private Entry? StartEntry(ref Utf8JsonReader reader, Stack<Entry> folders)
        {
            var name = Text(ref reader);
            reader.Read();
            var isOver = ++_seen > MaxEntries;
            var prefix = folders.Count == 1 ? string.Empty : folders.Peek().Path + "/";
            if (!isOver && reader.TokenType == JsonTokenType.StartObject && folders.Count <= MaxDepth && name is not null && IsPlainName(name) && prefix.Length + name.Length <= MaxPath)
                return new Entry(prefix + name, _entries.Count, false);
            // Entries over the limit are only counted, but each of them.
            if (isOver && reader.TokenType == JsonTokenType.StartObject && folders.Count <= MaxDepth)
                return new Entry(null, _entries.Count, true);
            var isObject = reader.TokenType == JsonTokenType.StartObject;
            reader.Skip();
            _files++;
            Skip(isOver ? TooMany : name is null || !IsPlainName(name) || prefix.Length + name.Length > MaxPath ? UnsafeName : isObject ? TooDeep : Damaged);
            return null;
        }

        /// <summary>Starts at the name of a property. True when the list of files of a folder was opened.</summary>
        private static bool ReadProperty(ref Utf8JsonReader reader, Entry entry)
        {
            var name = Text(ref reader);
            reader.Read();
            switch (name)
            {
                case "files" when reader.TokenType == JsonTokenType.StartObject:
                    entry.HasFiles = true;
                    return true;
                case "files":
                    entry.HasBadFiles = true;
                    break;
                case "link":
                    entry.IsLink = true;
                    break;
                case "unpacked":
                    entry.IsUnpacked = reader.TokenType == JsonTokenType.True;
                    break;
                case "size":
                    entry.Size = reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var size) ? size : -1;
                    break;
                // The place is a text, because it can be too large for a number in JavaScript.
                case "offset":
                    entry.Offset = reader.TokenType == JsonTokenType.String && long.TryParse(Text(ref reader), NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ? offset : -1;
                    break;
            }
            reader.Skip();
            return false;
        }

        private void Finish(Entry entry)
        {
            if (!entry.HasFiles)
                _files++;
            if (entry.IsOver)
            {
                Skip(TooMany);
            }
            else if (entry.IsLink)
            {
                // What the link says it holds is somewhere else.
                foreach (var inside in _entries.Skip(entry.Found))
                    _paths.Remove(inside.Path);
                _entries.RemoveRange(entry.Found, _entries.Count - entry.Found);
                Skip(Link);
            }
            else if (entry.HasFiles)
            {
                return;
            }
            else if (entry.IsUnpacked)
            {
                // Native modules lie there too. The inventory lists all of these files on their own.
                if (ElectronAnalyzer.IsScript(entry.Path!) && !ElectronAnalyzer.IsPackage(entry.Path!))
                    Skip(OutsideArchive);
            }
            else if (entry.HasBadFiles || entry.Size < 0 || entry.Offset < 0 || entry.Offset > archiveLength - dataStart - entry.Size)
            {
                Skip(Damaged);
            }
            else if (!_paths.Add(entry.Path!))
            {
                Skip(Duplicate);
            }
            else
            {
                _entries.Add(new AsarEntry(entry.Path!, dataStart + entry.Offset, entry.Size));
            }
        }

        /// <summary>Null for a text that is not valid Unicode.</summary>
        private static string? Text(ref Utf8JsonReader reader)
        {
            try
            {
                return reader.GetString();
            }
            catch (InvalidOperationException)
            {
                return null;
            }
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
