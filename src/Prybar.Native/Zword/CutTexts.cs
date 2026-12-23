using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Prybar.Native.Zword;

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
        // Zword counts bytes. The length proves that this is the text it means, not another one that begins the same.
        // The end is tested first, because that takes no time when many texts lead to one place without an end.
        var unit = isWide ? 2 : 1;
        if (length % unit != 0 || rest.Length - unit < length || rest.Slice(length, unit).ContainsAnyExcept((byte)0))
            return null;
        var bytes = rest[..length];
        if (isWide ? MemoryMarshal.Cast<byte, char>(bytes).Contains('\0') : bytes.Contains((byte)0))
            return null;
        var encoding = isWide ? Encoding.Unicode : Encoding.UTF8;
        var text = encoding.GetString(bytes[..Math.Min(length, MaxLength * 4)]);
        return text.Length <= MaxLength ? text
            : string.Create(CultureInfo.InvariantCulture, $"{text[..MaxLength]}... (cut by Prybar, {encoding.GetCharCount(bytes)} characters in the file)");
    }
}
