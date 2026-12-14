// SPDX-License-Identifier: Apache-2.0
using System.Globalization;

namespace Starling.Common.Text;

/// <summary>ECMAScript Number::toString in base 10 for script, HTML and CSS geometry.</summary>
public static class EcmaNumber
{
    /// <summary>Space for the longest decimal or exponential representation, including its sign.</summary>
    public const int MaxFormattedLength = 32;

    public static string ToString(double value)
    {
        // The integer formatter reuses strings for small index keys. It also
        // prints negative zero as "0".
        if (value == Math.Truncate(value) && Math.Abs(value) <= 9007199254740992d)
        {
            return ((long)value).ToString(CultureInfo.InvariantCulture);
        }

        Span<char> buffer = stackalloc char[MaxFormattedLength];
        return new string(buffer[..Format(value, buffer)]);
    }

    /// <summary>Writes a number to a buffer of at least <see cref="MaxFormattedLength"/>
    /// characters. Returns the number of characters written.</summary>
    public static int Format(double value, Span<char> destination)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(destination.Length, MaxFormattedLength);

        // Larger integers need the shortest round-trip digits. For example,
        // 1000000000000000128 becomes 1000000000000000100.
        if (value == Math.Truncate(value) && Math.Abs(value) <= 9007199254740992d)
        {
            ((long)value).TryFormat(destination, out var length, default, CultureInfo.InvariantCulture);
            return length;
        }

        value.TryFormat(destination, out var written, "R", CultureInfo.InvariantCulture);
        var marker = destination[..written].IndexOf('E');
        if (marker < 0)
        {
            return written;
        }

        var sign = value < 0 ? 1 : 0;
        return sign + ExpandExponent(destination[sign..], written - sign, marker - sign);
    }

    private static int ExpandExponent(Span<char> text, int length, int marker)
    {
        var exponent = int.Parse(text[(marker + 1)..length], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        if (exponent is < -6 or >= 21)
        {
            // The invariant round-trip format already has the mantissa and
            // sign. ECMAScript omits the leading zero in a one-digit exponent.
            text[marker] = 'e';
            var digits = text[(marker + 2)..length].TrimStart('0');
            digits.CopyTo(text[(marker + 2)..]);
            return marker + 2 + digits.Length;
        }

        // Move the fractional digits before overwriting the decimal point.
        var fraction = marker > 1 ? text[2..marker] : default;
        if (exponent < 0)
        {
            var first = text[0];
            var start = 1 - exponent;
            fraction.CopyTo(text[(start + 1)..]);
            text[0] = '0';
            text[1] = '.';
            text[2..start].Fill('0');
            text[start] = first;
            return start + 1 + fraction.Length;
        }

        if (fraction.Length <= exponent)
        {
            fraction.CopyTo(text[1..]);
            text[(1 + fraction.Length)..(1 + exponent)].Fill('0');
            return 1 + exponent;
        }

        fraction[..exponent].CopyTo(text[1..]);
        text[exponent + 1] = '.';
        return marker;
    }
}
