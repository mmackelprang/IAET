using System.Globalization;
using System.Text;

namespace Prybar.Core.Utilities;

/// <summary>Reads the escape sequences of C string literals, which decompilers use when they print a text.</summary>
public static class CStringEscapes
{
    /// <summary>
    /// The text that an escaped text stands for. Bytes from 0x80 on are read as UTF-8 where they form a valid character
    /// and as Latin-1 otherwise. An unknown escape stays as it is.
    /// </summary>
    public static string Decode(string escaped)
    {
        ArgumentNullException.ThrowIfNull(escaped);
        if (!escaped.Contains('\\', StringComparison.Ordinal))
            return escaped;
        var text = new StringBuilder(escaped.Length);
        Decode(escaped, 0, escaped.Length, text, null);
        return text.ToString();
    }

    /// <summary>The text on one line, as it would stand in C source.</summary>
    public static string Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal);
    }

    /// <summary>Decodes a part of <paramref name="source"/> and appends the result.</summary>
    /// <param name="source">Text that holds the escaped part.</param>
    /// <param name="start">Start of the part.</param>
    /// <param name="end">End of the part.</param>
    /// <param name="text">Receives the decoded characters.</param>
    /// <param name="positions">Receives, for each decoded character, where its escape begins in <paramref name="source"/>.</param>
    public static void Decode(string source, int start, int end, StringBuilder text, ICollection<int>? positions)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(text);
        for (var i = start; i < end;)
        {
            var length = ReadEscape(source, i, end, out var value, out var isByte);
            if (isByte && value >= 0x80)
            {
                i = ReadUtf8(source, i, end, text, positions);
                continue;
            }
            if (value > 0xFFFF)
            {
                text.Append(char.ConvertFromUtf32(value));
                positions?.Add(i);
            }
            else
            {
                text.Append((char)value);
            }
            positions?.Add(i);
            i += length;
        }
    }

    /// <summary>Reads one character or escape at <paramref name="i"/> and returns its length in the source.</summary>
    private static int ReadEscape(string source, int i, int end, out int value, out bool isByte)
    {
        value = source[i];
        isByte = false;
        if (value != '\\' || i + 1 >= end)
            return 1;
        var kind = source[i + 1];
        switch (kind)
        {
            case >= '0' and <= '7':
                var digits = 1;
                while (digits < 3 && i + 1 + digits < end && source[i + 1 + digits] is >= '0' and <= '7')
                    digits++;
                value = Convert.ToInt32(source.Substring(i + 1, digits), 8) & 0xFF;
                isByte = true;
                return 1 + digits;
            // C reads any number of digits after \x. Decompilers mean a byte, and end the literal where that is unclear.
            case 'x' when TryHex(source, i + 2, 1, 2, end, out var hex, out var used):
                value = hex;
                isByte = true;
                return 2 + used;
            case 'u' when TryHex(source, i + 2, 4, 4, end, out var unit, out _):
                value = unit;
                return 6;
            case 'U' when TryHex(source, i + 2, 8, 8, end, out var rune, out _) && Rune.IsValid(rune):
                value = rune;
                return 10;
        }
        var simple = kind switch
        {
            'n' => '\n', 'r' => '\r', 't' => '\t', 'a' => '\a', 'b' => '\b', 'f' => '\f', 'v' => '\v',
            '\\' or '"' or '\'' or '?' => kind,
            _ => '\0',
        };
        if (simple == '\0')
            return 1;
        value = simple;
        return 2;
    }

    /// <summary>Reads one character written as up to four byte escapes and returns the position after it.</summary>
    private static int ReadUtf8(string source, int start, int end, StringBuilder text, ICollection<int>? positions)
    {
        Span<byte> bytes = stackalloc byte[4];
        var count = 0;
        var i = start;
        var afterFirst = start;
        while (count < bytes.Length && i < end)
        {
            var length = ReadEscape(source, i, end, out var value, out var isByte);
            if (!isByte || value < 0x80)
                break;
            bytes[count++] = (byte)value;
            i += length;
            if (count == 1)
                afterFirst = i;
            if (Rune.DecodeFromUtf8(bytes[..count], out var rune, out var consumed) == System.Buffers.OperationStatus.Done && consumed == count)
            {
                var characters = rune.ToString();
                text.Append(characters);
                for (var n = 0; n < characters.Length; n++)
                    positions?.Add(start);
                return i;
            }
        }
        text.Append((char)bytes[0]);
        positions?.Add(start);
        return afterFirst;
    }

    private static bool TryHex(string source, int start, int least, int most, int end, out int value, out int used)
    {
        value = 0;
        used = 0;
        while (used < most && start + used < end && char.IsAsciiHexDigit(source[start + used]))
            used++;
        return used >= least && int.TryParse(source.AsSpan(start, used), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }
}
