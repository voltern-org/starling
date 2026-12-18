// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom.Editing;

/// <summary>The visual lines of a text control's value as layout placed them. Offsets count in
/// <see cref="HtmlFormControls.EditText"/>. Coordinates are CSS pixels from the content-box origin
/// of the box that holds the value run, before the control scrolls: the control's own content box,
/// or the anonymous block a blockified control wraps its run in. Paint, hit testing and caret
/// movement all read this one table, for a textarea and a single-line input alike.</summary>
public sealed class TextControlLines
{
    private readonly IReadOnlyList<TextControlLine> _lines;

    /// <summary><paramref name="lines"/> holds at least one line, in value order, together covering
    /// every offset of the value: a line starts where the previous one ends after a soft wrap, or
    /// one past it after a line feed. The table reads the list it is given, so a layout that edits
    /// the list in place updates the table.</summary>
    public TextControlLines(IReadOnlyList<TextControlLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (lines.Count == 0)
        {
            throw new ArgumentException("A text control has at least one line.", nameof(lines));
        }

        _lines = lines;
    }

    public IReadOnlyList<TextControlLine> Lines => _lines;

    /// <summary>The bottom of the last line.</summary>
    public double Height => _lines[_lines.Count - 1].Top + _lines[_lines.Count - 1].Height;

    /// <summary>The line that draws the caret at <paramref name="offset"/>. At a soft wrap the
    /// offset ends one line and starts the next: <see cref="CaretAffinity.Upstream"/> picks the
    /// first.</summary>
    public int LineIndexOf(int offset, CaretAffinity affinity)
    {
        var low = 0;
        var high = _lines.Count - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (_lines[mid].Start <= offset)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (affinity == CaretAffinity.Upstream && low > 0 && _lines[low].Start == offset && _lines[low - 1].End == offset)
        {
            low--;
        }

        return low;
    }

    /// <summary>The caret at <paramref name="offset"/>: its left edge, top and height.</summary>
    public CaretRect CaretRect(int offset, CaretAffinity affinity)
    {
        var index = LineIndexOf(offset, affinity);
        var line = _lines[index];
        return new CaretRect(line.XOf(offset), line.Top, line.Height);
    }

    /// <summary>The index of the line at <paramref name="y"/>, clamped to the first and last line.</summary>
    public int LineIndexAt(double y)
    {
        var low = 0;
        var high = _lines.Count - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (_lines[mid].Top <= y)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        return low;
    }

    /// <summary>The caret position nearest to the point (<paramref name="x"/>, <paramref name="y"/>):
    /// on the line under it, clamped to the first and last line. The end of a soft-wrapped line
    /// is upstream.</summary>
    public (int Offset, CaretAffinity Affinity) PositionAt(double x, double y)
    {
        var index = LineIndexAt(y);
        var offset = _lines[index].OffsetAt(x);
        return (offset, AffinityOn(index, offset));
    }

    /// <summary>The affinity that keeps <paramref name="offset"/> on line <paramref name="index"/>.</summary>
    public CaretAffinity AffinityOn(int index, int offset)
        => index + 1 < _lines.Count && _lines[index].End == offset && _lines[index + 1].Start == offset
            ? CaretAffinity.Upstream
            : CaretAffinity.Downstream;
}

/// <summary>One visual line of a text control: the offsets [<see cref="Start"/>,
/// <see cref="End"/>] its caret can take, and the pen position of each.</summary>
public readonly struct TextControlLine
{
    private readonly float[] _stops;

    /// <summary><paramref name="stops"/> holds the caret's left edge before each offset from
    /// <paramref name="start"/> to <paramref name="end"/> inclusive. NaN marks an offset inside a
    /// character, which the caret cannot take.</summary>
    public TextControlLine(int start, int end, double top, double height, float[] stops)
    {
        ArgumentNullException.ThrowIfNull(stops);
        if (end < start || stops.Length != end - start + 1)
        {
            throw new ArgumentException("A line needs one caret stop per offset.", nameof(stops));
        }

        Start = start;
        End = end;
        Top = top;
        Height = height;
        _stops = stops;
    }

    public int Start { get; }

    /// <summary>The offset after the line's last character, before any line feed that ends it.</summary>
    public int End { get; }

    public double Top { get; }

    public double Height { get; }

    /// <summary>This line moved <paramref name="offsets"/> further into the value and
    /// <paramref name="top"/> pixels lower, as an edit before it moves it.</summary>
    public TextControlLine Shifted(int offsets, double top) => new(Start + offsets, End + offsets, Top + top, Height, _stops);

    /// <summary>The caret's left edge at <paramref name="offset"/>, clamped to the line.</summary>
    public double XOf(int offset)
    {
        var index = Math.Clamp(offset, Start, End) - Start;
        while (index > 0 && float.IsNaN(_stops[index]))
        {
            index--;
        }

        return _stops[index];
    }

    /// <summary>A selection ending inside a character includes the entire character.</summary>
    public double SelectionEndX(int offset)
    {
        var index = Math.Clamp(offset, Start, End) - Start;
        while (index < _stops.Length - 1 && float.IsNaN(_stops[index]))
        {
            index++;
        }

        return _stops[index];
    }

    /// <summary>The offset on this line whose caret is nearest to <paramref name="x"/>.</summary>
    public int OffsetAt(double x)
    {
        var best = 0;
        var bestDistance = double.MaxValue;
        for (var i = 0; i < _stops.Length; i++)
        {
            if (float.IsNaN(_stops[i]))
            {
                continue;
            }

            var distance = Math.Abs(_stops[i] - x);
            if (distance < bestDistance)
            {
                best = i;
                bestDistance = distance;
            }
        }

        return Start + best;
    }
}

/// <summary>A text control's lines with the height of its content box, the part of the lines one
/// page of scrolling shows.</summary>
public sealed record TextControlView(TextControlLines Lines, double VisibleHeight);
