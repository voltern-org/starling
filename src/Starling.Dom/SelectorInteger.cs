// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>Reads nonnegative integer magnitudes. Negative one indicates a parse error.</summary>
internal static class SelectorInteger
{
    // Keep the full magnitude until the caller applies a negative sign.
    private const long Limit = 1L + int.MaxValue;

    internal static long ParseDigits(ReadOnlySpan<char> digits)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.SelectorInteger(digits, html: false) is { } magnitude)
        {
            return magnitude;
        }
#endif
        long value = 0;
        foreach (var c in digits)
        {
            if (!char.IsAsciiDigit(c))
            {
                return -1;
            }
            value = Math.Min(Limit, value * 10 + (c - '0'));
        }
        return digits.IsEmpty ? -1 : value;
    }

    internal static long ParseHtml(string text)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.SelectorInteger(text, html: true) is { } magnitude)
        {
            return magnitude;
        }
#endif
        return ReflectedAttributes.ParseInteger(text) is >= 0 and var value
            ? (long)Math.Min(Limit, value) : -1;
    }
}
