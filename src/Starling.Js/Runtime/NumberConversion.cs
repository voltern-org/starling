// SPDX-License-Identifier: Apache-2.0
using System.Globalization;

namespace Starling.Js.Runtime;

/// <summary>Allocation-free number formatting and parsing shared by
/// Number::toString, JSON, parseInt, parseFloat and StringToNumber.</summary>
internal static class NumberConversion
{
    /// <summary>The longest text <see cref="FormatNumber"/> writes is 25 chars,
    /// such as <c>-0.000001234567890123456</c>.</summary>
    public const int MaxFormattedLength = 32;

    // 10^0 to 10^22 are exact doubles.
    private static ReadOnlySpan<double> ExactPowersOfTen =>
    [
        1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11,
        1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22,
    ];

    /// <summary>§6.1.6.1.20 Number::toString(x, 10) into <paramref name="dest"/>,
    /// which holds at least <see cref="MaxFormattedLength"/> chars. Returns the
    /// count written.</summary>
    public static int FormatNumber(double d, Span<char> dest)
    {
        if (double.IsNaN(d))
        {
            return Copy("NaN", dest);
        }

        if (double.IsPositiveInfinity(d))
        {
            return Copy("Infinity", dest);
        }

        if (double.IsNegativeInfinity(d))
        {
            return Copy("-Infinity", dest);
        }

        if (d == 0)
        {
            dest[0] = '0';
            return 1;
        }

        var pos = 0;
        if (d < 0)
        {
            dest[pos++] = '-';
            d = -d;
        }

        // Integers up to 2^53 are exact, so all their digits are the shortest round-trip form.
        // Larger ones take the "R" path, which prints 1000000000000000128 as 1000000000000000100.
        int written;
        if (d == Math.Truncate(d) && d <= 9007199254740992d)
        {
            ((long)d).TryFormat(dest[pos..], out written, default, CultureInfo.InvariantCulture);
            return pos + written;
        }

        Span<char> raw = stackalloc char[MaxFormattedLength];
        d.TryFormat(raw, out written, "R", CultureInfo.InvariantCulture);
        raw = raw[..written];
        var exponentPos = raw.IndexOfAny('E', 'e');
        if (exponentPos < 0)
        {
            raw.CopyTo(dest[pos..]);
            return pos + raw.Length;
        }

        return pos + FormatScientific(raw, exponentPos, dest[pos..]);
    }

    /// <summary>Rewrites .NET's d.dddE±x as ECMAScript text.</summary>
    private static int FormatScientific(ReadOnlySpan<char> raw, int exponentPos, Span<char> dest)
    {
        var exponent = int.Parse(raw[(exponentPos + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        Span<char> digits = stackalloc char[MaxFormattedLength];
        var digitCount = 0;
        foreach (var c in raw[..exponentPos])
        {
            if (c != '.')
            {
                digits[digitCount++] = c;
            }
        }

        digits = digits[..digitCount];
        var decimalPoint = exponent + 1;
        var pos = 0;
        if (decimalPoint is > 0 and <= 21)
        {
            if (digitCount <= decimalPoint)
            {
                digits.CopyTo(dest);
                dest.Slice(digitCount, decimalPoint - digitCount).Fill('0');
                return decimalPoint;
            }

            digits[..decimalPoint].CopyTo(dest);
            dest[decimalPoint] = '.';
            digits[decimalPoint..].CopyTo(dest[(decimalPoint + 1)..]);
            return digitCount + 1;
        }

        if (decimalPoint is <= 0 and > -6)
        {
            dest[0] = '0';
            dest[1] = '.';
            dest.Slice(2, -decimalPoint).Fill('0');
            pos = 2 - decimalPoint;
            digits.CopyTo(dest[pos..]);
            return pos + digitCount;
        }

        dest[pos++] = digits[0];
        if (digitCount > 1)
        {
            dest[pos++] = '.';
            digits[1..].CopyTo(dest[pos..]);
            pos += digitCount - 1;
        }

        dest[pos++] = 'e';
        dest[pos++] = exponent >= 0 ? '+' : '-';
        Math.Abs(exponent).TryFormat(dest[pos..], out var written, default, CultureInfo.InvariantCulture);
        return pos + written;
    }

    private static int Copy(string text, Span<char> dest)
    {
        text.CopyTo(dest);
        return text.Length;
    }

    /// <summary>Parses <c>[+-] digits [. digits] [(e|E) [+-] digits]</c>, with
    /// digits before or after the point, when at most 15 significant digits
    /// and a power-of-ten scale within ±22 make the result one correctly
    /// rounded IEEE operation on exact operands (Clinger's fast path). Returns
    /// false for any other input; the caller then uses the general parser.</summary>
    public static bool TryParseDecimalFast(ReadOnlySpan<char> s, out double value)
    {
        value = 0;
        var i = 0;
        var negative = false;
        if (i < s.Length && s[i] is '+' or '-')
        {
            negative = s[i] == '-';
            i++;
        }

        ulong mantissa = 0;
        var significant = 0;
        var scale = 0;
        var anyDigit = false;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            if (!Accumulate(s[i], ref mantissa, ref significant))
            {
                return false;
            }

            anyDigit = true;
            i++;
        }

        if (i < s.Length && s[i] == '.')
        {
            i++;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                if (!Accumulate(s[i], ref mantissa, ref significant))
                {
                    return false;
                }

                anyDigit = true;
                scale--;
                i++;
            }
        }

        if (!anyDigit)
        {
            return false;
        }

        if (i < s.Length && s[i] is 'e' or 'E')
        {
            i++;
            var expNegative = false;
            if (i < s.Length && s[i] is '+' or '-')
            {
                expNegative = s[i] == '-';
                i++;
            }

            var expStart = i;
            var exponent = 0;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                if (exponent < 100_000)
                {
                    exponent = (exponent * 10) + (s[i] - '0');
                }

                i++;
            }

            if (i == expStart)
            {
                return false;
            }

            scale += expNegative ? -exponent : exponent;
        }

        if (i != s.Length)
        {
            return false;
        }

        double result = mantissa;
        if (mantissa != 0 && scale != 0)
        {
            if (scale is < -22 or > 22)
            {
                return false;
            }

            result = scale < 0 ? result / ExactPowersOfTen[-scale] : result * ExactPowersOfTen[scale];
        }

        value = negative ? -result : result;
        return true;
    }

    // Leading zeros are not significant; 15 digits stay below 2^53.
    private static bool Accumulate(char c, ref ulong mantissa, ref int significant)
    {
        if (mantissa == 0 && c == '0')
        {
            return true;
        }

        if (++significant > 15)
        {
            return false;
        }

        mantissa = (mantissa * 10) + (ulong)(c - '0');
        return true;
    }
}
