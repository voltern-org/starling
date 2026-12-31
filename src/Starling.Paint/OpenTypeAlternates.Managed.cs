// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;

namespace Starling.Paint;

internal sealed partial class OpenTypeAlternates
{
    // Managed fallback for the GSUB type 3 and 7 selector in alternates.blood.
    // Keep reads on the original table even if two features share an offset.
    private ref struct Selector(ReadOnlySpan<byte> source, Span<byte> result)
    {
        private readonly ReadOnlySpan<byte> _table = source;
        private readonly Span<byte> _output = result;
        private int _budget = source.Length;
        private bool _applied;

        private readonly int Word(int pos) => BinaryPrimitives.ReadUInt16BigEndian(_table[pos..]);

        private readonly uint Long(int pos) => BinaryPrimitives.ReadUInt32BigEndian(_table[pos..]);

        public bool Select(ReadOnlySpan<uint> settings)
        {
            if (_table.Length < 10 || _output.Length != _table.Length || settings.Length % 2 != 0 || Word(0) != 1)
            {
                return false;
            }

            int features = Word(6), lookups = Word(8);
            if (features < 10 || features + 2 > _table.Length || lookups < 10 || lookups + 2 > _table.Length)
            {
                return false;
            }

            var end = features + 2 + Word(features) * 6;
            var lookupEnd = lookups + 2 + Word(lookups) * 2;
            if (end > _table.Length || lookupEnd > _table.Length)
            {
                return false;
            }

            var s = 0;
            for (var record = features + 2; record < end; record += 6)
            {
                var tag = Long(record);
                while (s < settings.Length && settings[s] < tag)
                {
                    s += 2;
                }

                if (s == settings.Length)
                {
                    break;
                }
                if (tag != settings[s] || settings[s + 1] <= 1)
                {
                    continue;
                }

                var feature = features + Word(record + 4);
                if (feature < end || feature + 4 > _table.Length)
                {
                    return false;
                }

                var count = Word(feature + 2);
                if ((_budget -= count) < 0 || feature + 4 + count * 2 > _table.Length)
                {
                    return false;
                }

                for (var i = 0; i < count; i++)
                {
                    var pos = lookups + 2 + Word(feature + 4 + i * 2) * 2;
                    if (pos >= lookupEnd || !Lookup(lookups + Word(pos), lookupEnd, settings[s + 1]))
                    {
                        return false;
                    }
                }
            }

            return _applied;
        }

        private bool Lookup(int lookup, int minimum, uint index)
        {
            if (lookup < minimum || lookup + 6 > _table.Length)
            {
                return false;
            }

            var kind = Word(lookup);
            if (kind is not (3 or 7))
            {
                return true;
            }

            var count = Word(lookup + 4);
            var end = lookup + 6 + count * 2;
            if ((_budget -= count) < 0 || end > _table.Length)
            {
                return false;
            }

            for (var i = lookup + 6; i < end; i += 2)
            {
                var sub = lookup + Word(i);
                if (sub < end)
                {
                    return false;
                }

                if (kind == 7)
                {
                    if (sub + 8 > _table.Length || Word(sub) != 1)
                    {
                        return false;
                    }
                    if (Word(sub + 2) != 3)
                    {
                        continue;
                    }

                    var offset = Long(sub + 4);
                    if (offset < 8 || offset > _table.Length - sub)
                    {
                        return false;
                    }
                    sub += (int)offset;
                }

                if (!Substitute(sub, index))
                {
                    return false;
                }
            }

            return true;
        }

        private bool Substitute(int sub, uint index)
        {
            if (sub + 6 > _table.Length || Word(sub) != 1)
            {
                return false;
            }

            var coverage = sub + Word(sub + 2);
            var count = Word(sub + 4);
            var end = sub + 6 + count * 2;
            if ((_budget -= count) < 0 || end > _table.Length || coverage < end)
            {
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                var set = sub + Word(sub + 6 + i * 2);
                if (set < end || set + 2 > _table.Length)
                {
                    return false;
                }

                var size = Word(set);
                var input = InputGlyph(coverage, i, count);
                if (size == 0 || set + 2 + size * 2 > _table.Length || input < 0)
                {
                    return false;
                }

                var glyph = index > size ? input : Word(set + (int)index * 2);
                BinaryPrimitives.WriteUInt16BigEndian(_output[(set + 2)..], (ushort)glyph);
                _applied = true;
            }

            return true;
        }

        private readonly int InputGlyph(int coverage, int index, int count)
        {
            if (coverage + 4 > _table.Length)
            {
                return -1;
            }

            var format = Word(coverage);
            var n = Word(coverage + 2);
            var start = coverage + 4;
            if (format == 1 && n == count && start + n * 2 <= _table.Length)
            {
                return Word(start + index * 2);
            }
            if (format != 2 || n > count || start + n * 6 > _table.Length)
            {
                return -1;
            }

            int low = 0, high = n;
            while (low < high)
            {
                var mid = (low + high) / 2;
                var entry = start + mid * 6;
                int first = Word(entry), last = Word(entry + 2), from = Word(entry + 4);
                if (last < first || from + last - first >= count)
                {
                    return -1;
                }
                if (index < from)
                {
                    high = mid;
                }
                else if (index > from + last - first)
                {
                    low = mid + 1;
                }
                else
                {
                    return first + index - from;
                }
            }

            return -1;
        }
    }
}
