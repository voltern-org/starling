// SPDX-License-Identifier: Apache-2.0
namespace Starling.Layout.Flex;

/// <summary>CSS Flexbox 2 §9.7. Prefix sums and the limit include one trailing gap.</summary>
internal sealed class BalancedLines
{
    private readonly double[] _prefix;
    private readonly double _limit;
    private readonly int[] _latest;
    private readonly (double Cost, int Middle)[] _even;
    private readonly (double Cost, int Middle)[] _odd;
    private readonly List<(int Start, int Count)> _lines;

    private BalancedLines(double[] prefix, double limit, int count)
    {
        _prefix = prefix;
        _limit = limit;
        _latest = new int[count + 1];
        _even = new (double, int)[prefix.Length];
        _odd = new (double, int)[prefix.Length];
        _lines = new(count);
    }

    public static List<(int Start, int Count)> Partition(double[] prefix, double limit, int minimum)
    {
        int end = prefix.Length - 1;
        int count = 0;
        for (int i = 0; i < end; count++)
        {
            int start = i++;
            while (i < end && prefix[i + 1] - prefix[start] <= limit)
            {
                i++;
            }
        }

        count = Math.Clamp(minimum, count, end);
        if (count == 1)
        {
            return [(0, end)];
        }

        // For equal lengths, moving an item from a longer line to a shorter
        // one reduces squared error until counts differ by at most one.
        if (count == end || IsUniform(prefix))
        {
            var lines = new List<(int, int)>(count);
            int start = 0;
            for (int line = 0; line < count; line++)
            {
                int length = prefix[1] == 0
                    ? (line == 0 ? end - count + 1 : 1)
                    : (end / count) + (line < end % count ? 1 : 0);
                lines.Add((start, length));
                start += length;
            }

            return lines;
        }

        var layout = new BalancedLines(prefix, limit, count);
        layout.Split(0, end, count);
        return layout._lines;
    }

    private static bool IsUniform(double[] prefix)
    {
        for (int i = 2; i < prefix.Length; i++)
        {
            if (prefix[i] - prefix[i - 1] != prefix[1])
            {
                return false;
            }
        }

        return true;
    }

    // Carry the optimal middle break through two rolling cost rows. Reconstructing
    // the halves separately keeps storage linear even for an authored line count.
    private void Split(int start, int end, int count)
    {
        if (count == 1)
        {
            _lines.Add((start, end - start));
            return;
        }

        if (count == end - start)
        {
            for (int i = start; i < end; i++)
            {
                _lines.Add((i, 1));
            }

            return;
        }

        // Greedy packing from both ends bounds the feasible breaks at each depth.
        int right = start;
        for (int line = 0; line < count; line++)
        {
            _latest[line] = right;
            int origin = right++;
            while (right < end - (count - line - 1) && _prefix[right + 1] - _prefix[origin] <= _limit)
            {
                right++;
            }
        }

        _latest[count] = end;
        int left = end;
        int half = count / 2;
        var previous = _even;
        var current = _odd;
        previous[end] = (0, end);
        for (int line = count - 1; line >= 0; line--)
        {
            int next = left--;
            while (left > start + line && _prefix[next] - _prefix[left - 1] <= _limit)
            {
                left--;
            }

            Solve(left, _latest[line], next, _latest[line + 1], previous, current, line == half);
            (previous, current) = (current, previous);
        }

        int middle = previous[start].Middle;
        Split(start, middle, half);
        Split(middle, end, count - half);
    }

    // Squared lengths differ from squared slack by a constant for fixed line count.
    // Their optimal end indices are monotone: moving the start forward can only
    // favor a longer prefix. Equal costs favor the latest break (§9.7).
    private void Solve(int low, int high, int first, int last, (double Cost, int Middle)[] previous,
        (double Cost, int Middle)[] current, bool midpoint)
    {
        int start = low + ((high - low) / 2);
        int best = Math.Max(first, start + 1);
        double cost = double.PositiveInfinity;
        for (int end = best; end <= last; end++)
        {
            double width = _prefix[end] - _prefix[start];
            if (end > start + 1 && width > _limit)
            {
                break;
            }

            double candidate = (width * width) + previous[end].Cost;
            if (candidate <= cost)
            {
                cost = candidate;
                best = end;
            }
        }

        current[start] = (cost, midpoint ? start : previous[best].Middle);
        if (low < start)
        {
            Solve(low, start - 1, first, best, previous, current, midpoint);
        }

        if (start < high)
        {
            Solve(start + 1, high, best, last, previous, current, midpoint);
        }
    }
}
