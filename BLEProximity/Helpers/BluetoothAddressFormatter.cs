using System.Globalization;

namespace BLEProximity.Helpers;

/// <summary>
/// Converts a 48-bit Bluetooth address (ulong) to a formatted string representation.
/// </summary>
public static class BluetoothAddressFormatter
{
    /// <summary>
    /// Formats a Bluetooth address as a 12-digit uppercase hexadecimal string with no separators.
    /// </summary>
    /// <param name="bluetoothAddress">The 48-bit Bluetooth address as a ulong.</param>
    /// <returns>A 12-character uppercase hex string, e.g. "AABBCCDDEEFF".</returns>
    public static string Format(ulong bluetoothAddress)
    {
        return (bluetoothAddress & 0xFFFFFFFFFFFF).ToString("X12");
    }

    public static bool TryParse(string? value, out ulong address)
    {
        address = 0;
        var text = value.AsSpan().Trim();
        if (text.Length == 12)
            return TryParseHex(text, out address);
        if (text.Length != 17 || text[2] is not (':' or '-'))
            return false;

        var separator = text[2];
        Span<char> compact = stackalloc char[12];
        for (var octet = 0; octet < 6; octet++)
        {
            if (octet != 0 && text[octet * 3 - 1] != separator)
                return false;
            text.Slice(octet * 3, 2).CopyTo(compact[(octet * 2)..]);
        }
        return TryParseHex(compact, out address);
    }

    private static bool TryParseHex(ReadOnlySpan<char> text, out ulong address)
    {
        foreach (var digit in text)
        {
            if (!char.IsAsciiHexDigit(digit))
            {
                address = 0;
                return false;
            }
        }
        return ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out address);
    }
}
