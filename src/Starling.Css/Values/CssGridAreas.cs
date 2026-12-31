// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using System.Text;

namespace Starling.Css.Values;

/// <summary>Named grid areas validated at declaration time (CSS Grid §7.3).</summary>
public sealed record CssGridAreas : CssValue
{
    /// <summary>Zero-based grid line indexes. The ending edges are exclusive.</summary>
    public readonly record struct Area(int RowStart, int ColumnStart, int RowEnd, int ColumnEnd)
    {
        internal int Cells { get; init; }
    }

    private readonly string _text;

    private CssGridAreas(string text, int rows, int columns, Dictionary<string, Area> areas)
    {
        _text = text;
        Rows = rows;
        Columns = columns;
        Areas = areas.AsReadOnly();
    }

    public int Rows { get; }
    public int Columns { get; }
    public IReadOnlyDictionary<string, Area> Areas { get; }

    public bool Equals(CssGridAreas? other) => other is not null && _text == other._text;
    public override int GetHashCode() => _text.GetHashCode(StringComparison.Ordinal);
    public override string ToString() => _text;

    internal static bool TryParse(List<CssValue> values, bool transpose, out CssGridAreas? result)
    {
        result = null;
        var first = values.FindIndex(static v => v is CssString);
        if (first < 0)
        {
            return true;
        }

        var names = new Dictionary<string, Area>(StringComparer.Ordinal);
        var lookup = names.GetAlternateLookup<ReadOnlySpan<char>>();
        var text = new StringBuilder();
        var rows = 0;
        var columns = 0;
        // A row can alternate one-character names and dots without spaces.
        Span<int> bounds = stackalloc int[128];
        for (int index = first; index < values.Count; index++)
        {
            if (values[index] is not CssString row)
            {
                continue;
            }

            var source = row.Value.AsSpan();
            var count = ReadCells(source, ref bounds);
            if (count <= 0 || rows != 0 && count != columns)
            {
                return false;
            }

            columns = count;
            if (rows != 0)
            {
                text.Append(' ');
            }
            text.Append('"');
            for (int i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    text.Append(transpose ? "\" \"" : " ");
                }
                var name = source[bounds[i * 2]..bounds[i * 2 + 1]];
                if (name[0] == '.')
                {
                    text.Append('.');
                    continue;
                }
                text.Append(name);
                var r = transpose ? i : rows;
                var c = transpose ? rows : i;
                ref var area = ref CollectionsMarshal.GetValueRefOrAddDefault(lookup, name, out var exists);
                area = exists
                    ? new Area(area.RowStart, Math.Min(area.ColumnStart, c), r + 1, Math.Max(area.ColumnEnd, c + 1)) { Cells = area.Cells + 1 }
                    : new Area(r, c, r + 1, c + 1) { Cells = 1 };
            }
            text.Append('"');
            rows++;
        }

        // Each cell inside the bounding rectangle must bear the same name.
        foreach (var area in names.Values)
        {
            if ((long)(area.RowEnd - area.RowStart) * (area.ColumnEnd - area.ColumnStart) != area.Cells)
            {
                return false;
            }
        }
        result = new CssGridAreas(text.ToString(), transpose ? columns : rows, transpose ? rows : columns, names);
        return true;
    }

    private static int ReadCells(ReadOnlySpan<char> text, ref Span<int> bounds)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.GridAreaCells(text, bounds) is { } cells)
        {
            return cells;
        }
#endif
        int count = 0;
        int i = 0;
        while (i < text.Length)
        {
            var start = i;
            var c = text[i++];
            if (c is ' ' or '\t' or '\r' or '\n' or '\f')
            {
                continue;
            }
            if (c == '.')
            {
                while (i < text.Length && text[i] == '.')
                {
                    i++;
                }
            }
            else if (IsName(c))
            {
                while (i < text.Length && IsName(text[i]))
                {
                    i++;
                }
            }
            else
            {
                return -1;
            }
            if (count == bounds.Length / 2)
            {
                var larger = new int[checked(bounds.Length * 2)];
                bounds.CopyTo(larger);
                bounds = larger;
            }
            bounds[count * 2] = start;
            bounds[count * 2 + 1] = i;
            count++;
        }
        return count;

        static bool IsName(char c) => c is >= '\u0080' or '-' or '_' || char.IsAsciiLetterOrDigit(c);
    }
}
