using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Iaet.Native.Zword;

/// <summary>
/// Completes texts that zword cut after 200 characters. It prints the address and full length, and the beginning
/// is searched for in the file. Text that is found this way is observed, like every other text.
/// </summary>
internal sealed class CutTexts(byte[] image)
{
    /// <summary>More than any usage text needs; the rest of a longer text is not stored.</summary>
    public const int MaxLength = 8_000;

    /// <summary>A search reads the whole file, so a file made to fail every search must not take forever.</summary>
    private const int MaxSearches = 200;

    /// <summary>Address minus position in the file. It is the same for a whole section, so few searches are needed.</summary>
    private readonly List<ulong> _distances = [];
    private int _searches;

    /// <returns>The whole text, or null when it was not found with exactly this length.</returns>
    public string? Complete(ulong address, string beginning, bool isWide, int length)
    {
        var encoding = isWide ? Encoding.Unicode : Encoding.UTF8;
        var wanted = encoding.GetBytes(beginning);
        if (wanted.Length < 16 || length <= 0)
            return null;
        foreach (var distance in _distances)
        {
            if (address >= distance && address - distance < (ulong)image.Length && Read((int)(address - distance), wanted, isWide, length) is { } text)
                return text;
        }
        for (var from = 0; _searches < MaxSearches; from++)
        {
            _searches++;
            var at = image.AsSpan(from).IndexOf(wanted);
            if (at < 0)
                return null;
            from += at;
            if (Read(from, wanted, isWide, length) is { } text)
            {
                _distances.Add(address - (ulong)from);
                return text;
            }
        }
        return null;
    }

    private string? Read(int at, byte[] beginning, bool isWide, int length)
    {
        var rest = image.AsSpan(at);
        if (!rest.StartsWith(beginning))
            return null;
        var end = 0;
        if (isWide)
        {
            while (end + 1 < rest.Length && BinaryPrimitives.ReadUInt16LittleEndian(rest[end..]) != 0)
                end += 2;
        }
        else
        {
            end = rest.IndexOf((byte)0);
        }
        // Zword counts bytes. The length proves that this is the text it means, not another one that begins the same.
        if (end < 0 || end != length)
            return null;
        var text = isWide ? Encoding.Unicode.GetString(rest[..end]) : Encoding.UTF8.GetString(rest[..end]);
        return text.Length <= MaxLength ? text
            : string.Create(CultureInfo.InvariantCulture, $"{text[..MaxLength]}... (cut by IAET, {text.Length} characters in the file)");
    }
}
