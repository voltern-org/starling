// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.CounterStyle;

// CSS Counter Styles 3 §3.1. The same symbol runs drive both textual and
// image counters. The non-additive algorithms need at most 32 binary digits.
internal static class CounterSymbolRuns
{
    internal const int MaxRepetitions = 4096;
    internal const int DigitSlots = 64;

    internal static int Write(Span<int> slots, CounterSystem system, int value, int count, int first, CounterNumbering numbering = default)
        =>
#if STARLING_BLOOD_ENGINE
            Starling.Codecs.BloodNative.CssCounterSymbols(slots, numbering == default ? (int)system : (int)numbering, value, count, first) ??
#endif
            numbering switch
            {
                CounterNumbering.Ethiopic => Ethiopic(slots, Math.Abs((long)value)),
                CounterNumbering.NkoOrdinal => NkoOrdinal(slots, value),
                _ => WriteManaged(slots, system, value, count, first),
            };

    private static int WriteManaged(Span<int> slots, CounterSystem system, int value, int count, int first)
    {
        if (count < 1 || system is < CounterSystem.Cyclic or > CounterSystem.Additive)
        {
            return -1;
        }

        var magnitude = Math.Abs((long)value);
        if (system == CounterSystem.Additive)
        {
            return Additive(slots, count, magnitude);
        }

        if (slots.Length < 2)
        {
            return -1;
        }

        switch (system)
        {
            case CounterSystem.Cyclic:
                slots[0] = (int)((((long)value - 1) % count + count) % count);
                slots[1] = 1;
                return 2;
            case CounterSystem.Fixed:
                var index = (long)value - first;
                if (index < 0 || index >= count)
                {
                    return -1;
                }
                slots[0] = (int)index;
                slots[1] = 1;
                return 2;
            case CounterSystem.Symbolic:
                if (magnitude < 1 || (magnitude - 1) / count >= MaxRepetitions)
                {
                    return -1;
                }
                slots[0] = (int)((magnitude - 1) % count);
                slots[1] = (int)((magnitude - 1) / count + 1);
                return 2;
        }

        if (count < 2 || system == CounterSystem.Alphabetic && magnitude == 0)
        {
            return -1;
        }

        var used = 0;
        do
        {
            if (used + 2 > slots.Length)
            {
                return -1;
            }
            if (system == CounterSystem.Alphabetic)
            {
                magnitude--;
            }
            slots[used++] = (int)(magnitude % count);
            slots[used++] = 1;
            magnitude /= count;
        }
        while (magnitude > 0);

        for (int start = 0, end = used - 2; start < end; start += 2, end -= 2)
        {
            (slots[start], slots[end]) = (slots[end], slots[start]);
        }
        return used;
    }

    // Each weight is replaced with its number of occurrences.
    private static int Additive(Span<int> slots, int count, long magnitude)
    {
        if (count > slots.Length)
        {
            return -1;
        }

        var remaining = magnitude;
        var repetitions = 0L;
        var previous = (long)int.MaxValue + 1;
        for (var i = 0; i < count; i++)
        {
            var weight = slots[i];
            if (weight < 0 || weight >= previous)
            {
                return -1;
            }
            previous = weight;
            var copies = 0L;
            if (weight > 0)
            {
                copies = remaining / weight;
                remaining %= weight;
            }
            else if (magnitude == 0)
            {
                copies = 1;
            }
            repetitions += copies;
            if (repetitions > MaxRepetitions)
            {
                return -1;
            }
            slots[i] = (int)copies;
        }

        return remaining == 0 && repetitions > 0 ? count : -1;
    }

    private static int NkoOrdinal(Span<int> slots, int value)
    {
        var used = WriteManaged(slots, CounterSystem.Numeric, value, 10, 1);
        if (used < 0 || used + 2 > slots.Length)
        {
            return -1;
        }
        slots[used] = value % 10 is 1 or -1 ? 10 : 11;
        slots[used + 1] = 1;
        return used + 2;
    }

    private static int Ethiopic(Span<int> slots, long magnitude)
    {
        if (magnitude == 0 || slots.Length < 30)
        {
            return -1;
        }

        var used = 0;
        for (int divisor = 100_000_000, group = 4; divisor > 0; divisor /= 100, group--)
        {
            var pair = (int)(magnitude / divisor % 100);
            if (pair == 0 && used == 0)
            {
                continue;
            }
            var odd = group % 2 == 1;
            if (pair > 1 || pair == 1 && (magnitude == 1 || used > 0 && !odd))
            {
                if (pair >= 10)
                {
                    slots[used++] = 8 + pair / 10;
                    slots[used++] = 1;
                }
                if (pair % 10 > 0)
                {
                    slots[used++] = pair % 10 - 1;
                    slots[used++] = 1;
                }
            }
            if (group > 0 && (!odd || pair != 0))
            {
                slots[used++] = 19 - group % 2;
                slots[used++] = 1;
            }
        }
        return used;
    }
}
