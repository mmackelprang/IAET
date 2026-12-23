using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace Prybar.Native.DotNet;

/// <summary>
/// Reads the libraries that Costura packs into a .NET program: resources with names like
/// <c>costura.newtonsoft.json.dll.compressed</c>. Names, places and sizes in the file are untrusted.
/// </summary>
internal static partial class CosturaReader
{
    private const int MaxLibraries = 500;
    private const int MaxLibrary = 64 * 1024 * 1024;
    private const long MaxTotal = 256 * 1024 * 1024;

    /// <summary>The names of the packed libraries, each once. Empty for a file without any or with damaged tables.</summary>
    public static IReadOnlyList<string> Names(byte[] image) => Read(image, null);

    /// <summary>Writes the packed libraries into a folder and returns the names of those that could not be read.</summary>
    public static IReadOnlyList<string> Unpack(byte[] image, string folder, CancellationToken ct)
    {
        long total = 0;
        return Read(image, (name, resource) =>
        {
            ct.ThrowIfCancellationRequested();
            // The name becomes a file, so only the simplest ones are taken.
            if (!SimpleName().IsMatch(name) || AppInventoryScanner.IsDeviceName(name))
                return false;
            var length = resource.ReadInt32();
            if (length is < 0 or > MaxLibrary || (total += length) > MaxTotal)
                return false;
            var data = resource.ReadBytes(length);
            if (data is not [(byte)'M', (byte)'Z', ..])
            {
                using var unpacked = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress);
                var most = (int)Math.Min(MaxLibrary, MaxTotal - total);
                using var result = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                while ((read = unpacked.Read(buffer)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if (result.Length + read > most)
                        return false;
                    result.Write(buffer, 0, read);
                }
                data = result.ToArray();
                total += data.Length;
            }
            File.WriteAllBytes(Path.Combine(folder, name), data);
            return true;
        });
    }

    /// <summary>Returns the names that <paramref name="use"/> did not accept, or all without it.</summary>
    private static List<string> Read(byte[] image, Func<string, BlobReader, bool>? use)
    {
        var left = new List<string>();
        try
        {
            using var pe = new PEReader(new MemoryStream(image, writable: false));
            if (!pe.HasMetadata)
                return left;
            var tables = new AssemblyFacts.Tables(pe);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var data = pe.PEHeaders.CorHeader?.ResourcesDirectory is { RelativeVirtualAddress: > 0 } place ? pe.GetSectionData(place.RelativeVirtualAddress) : default;
            foreach (var handle in tables.Reader.ManifestResources.Take(100_000))
            {
                var resource = tables.Reader.GetManifestResource(handle);
                if (!resource.Implementation.IsNil || PackedName().Match(tables.Name(resource.Name)) is not { Success: true } match)
                    continue;
                var name = match.Groups["name"].Value;
                if (seen.Count == MaxLibraries || !seen.Add(name))
                    continue;
                if (use is null || !TryUse(name, resource.Offset))
                    left.Add(name);
            }

            bool TryUse(string name, long offset)
            {
                try
                {
                    return offset >= 0 && offset + 4 <= data.Length && use(name, data.GetReader((int)offset, data.Length - (int)offset));
                }
                catch (Exception ex) when (ex is BadImageFormatException or InvalidDataException or IOException or ArgumentException)
                {
                    return false;
                }
            }
        }
#pragma warning disable CA1031 // As for the other tables: the reader throws many kinds of errors, and what was read still counts.
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
#pragma warning restore CA1031
        {
            // The analysis of the metadata reports the damage.
        }
        return left;
    }

    /// <summary>Newer versions put the system into the first part: <c>costura-win-x64.</c>, <c>costura64.</c>.</summary>
    [GeneratedRegex(@"^costura(?:[\w-]{1,30})?\.(?<name>.{1,200}\.(?:dll|exe))(?:\.compressed)?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex PackedName();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.+-]{0,199}$", RegexOptions.CultureInvariant)]
    private static partial Regex SimpleName();
}
