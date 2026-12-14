// SPDX-License-Identifier: Apache-2.0

namespace Starling.Js.Runtime;

/// <summary>Decimal parsing shared by JSON, parseInt, parseFloat and StringToNumber.</summary>
internal static class NumberConversion
{
    // 10^0 to 10^22 are exact doubles.
    private static ReadOnlySpan<double> ExactPowersOfTen =>
    [
        1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11,
        1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22,
    ];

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
