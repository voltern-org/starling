namespace Starling.Layout.Block;

/// <summary>
/// The floats of one block formatting context (CSS 2.2 §9.4.1, §9.5), by
/// their margin boxes in the coordinates of the context root's content box.
/// Blocks inside the root that do not establish a context of their own share
/// it through a <see cref="FloatSpace"/>.
/// </summary>
internal sealed class FloatContext
{
    private readonly List<PlacedFloat> _left = [];
    private readonly List<PlacedFloat> _right = [];

    private readonly record struct PlacedFloat(Rect Box, FloatShape? Shape);

    // Insertion order across both sides, so a relayout can remove the floats
    // a box placed (see Rollback).
    private readonly List<bool> _order = [];

    /// <summary>The top of the last placed float. CSS 2.2 §9.5.1 rule 5: a
    /// float's top is not above an earlier float's.</summary>
    private double _lastTop = double.NegativeInfinity;
    private readonly Stack<double> _lastTops = new();

    public int Count => _order.Count;

    public bool HasShapes => _shapeCount > 0;

    private int _shapeCount;

    /// <summary>
    /// The edges of the space left between the floats over the band
    /// [<paramref name="top"/>, <paramref name="top"/> + <paramref name="height"/>),
    /// within the containing block's edges <paramref name="left"/> and
    /// <paramref name="right"/>. A zero height asks about the line at
    /// <paramref name="top"/>.
    /// </summary>
    public (double Left, double Right) EdgesAt(double top, double height, double left, double right)
        => GetEdges(top, height, left, right, wrap: false);

    public (double Left, double Right) LineEdgesAt(double top, double height, double left, double right)
        => GetEdges(top, height, left, right, wrap: true);

    private (double Left, double Right) GetEdges(double top, double height, double left, double right, bool wrap)
    {
        var bottom = top + Math.Max(height, 0.01);
        foreach (var f in _left)
        {
            if (EdgeAt(f, leftSide: true) is { } edge)
            {
                left = Math.Max(left, edge);
            }
        }

        foreach (var f in _right)
        {
            if (EdgeAt(f, leftSide: false) is { } edge)
            {
                right = Math.Min(right, edge);
            }
        }

        return (left, right);

        double? EdgeAt(PlacedFloat f, bool leftSide)
        {
            if (!Intersects(f.Box.Y, f.Box.Bottom, top, bottom))
            {
                return null;
            }

            if (wrap && f.Shape is { } shape)
            {
                return shape.EdgeAt(top, bottom, leftSide);
            }

            return leftSide ? f.Box.Right : f.Box.X;
        }
    }

    private static bool Intersects(double start, double end, double top, double bottom)
        => start < bottom && end > top && end > start;

    /// <summary>Finds the next block offset to try for an empty line
    /// that does not fit at <paramref name="top"/>.</summary>
    public double? NextLineOffset(double top, double height, double firstTop)
    {
        var bottom = top + Math.Max(height, 0.01);
        double? next = null;
        foreach (var f in _left)
        {
            Consider(f);
        }

        foreach (var f in _right)
        {
            Consider(f);
        }

        return next;

        void Consider(PlacedFloat f)
        {
            var start = f.Shape?.Top ?? f.Box.Y;
            var end = f.Shape?.Bottom ?? f.Box.Bottom;
            if (!Intersects(start, end, top, bottom))
            {
                return;
            }

            var candidate = end;
            if (f.Shape is not null)
            {
                // A shape can widen the line before its bottom. Bound retry
                // work for very tall floats while retaining the end offset.
                var step = Math.Max(1, (end - firstTop) / 4096);
                candidate = Math.Min(end, top + step);
            }

            if (next is null || candidate < next)
            {
                next = candidate;
            }
        }
    }

    /// <summary>True when a float's margin box reaches below <paramref name="y"/>.</summary>
    public bool HasFloatsBelow(double y)
    {
        foreach (var f in _left)
        {
            if (f.Box.Bottom > y)
            {
                return true;
            }
        }

        foreach (var f in _right)
        {
            if (f.Box.Bottom > y)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The first y at or below <paramref name="top"/> where a box
    /// <paramref name="width"/> wide fits between the floats for
    /// <paramref name="height"/>, or where no float narrows the containing
    /// block. A box wider than the containing block fits only there.
    /// </summary>
    public double FitY(double top, double width, double height, double left, double right)
    {
        var y = top;
        while (true)
        {
            var (l, r) = EdgesAt(y, height, left, right);
            if (r - l + 0.01 >= width || (l <= left && r >= right))
            {
                return y;
            }

            var next = NextBottom(y, y + Math.Max(height, 0.01));
            if (next is not { } n)
            {
                return y;
            }

            y = n;
        }
    }

    /// <summary>The lowest float bottom below <paramref name="y"/> of the
    /// floats that intersect [<paramref name="y"/>, <paramref name="bottom"/>),
    /// or null when none does.</summary>
    public double? NextBottom(double y, double bottom)
    {
        double? next = null;
        foreach (var f in _left)
        {
            Consider(f.Box);
        }

        foreach (var f in _right)
        {
            Consider(f.Box);
        }

        return next;

        void Consider(Rect f)
        {
            if (Intersects(f.Y, f.Bottom, y, bottom) && (next is null || f.Bottom < next))
            {
                next = f.Bottom;
            }
        }
    }

    /// <summary>
    /// CSS 2.2 §9.5.1: places a float with the given margin box size at or
    /// below <paramref name="top"/>, as far to its side as it goes within the
    /// containing block's edges, and returns its margin box.
    /// </summary>
    public Rect Place(bool left, double top, double width, double height, double containerLeft, double containerRight, Box.Box child, FloatShapeAxes axes)
    {
        top = Math.Max(top, _lastTop);
        var y = FitY(top, width, height, containerLeft, containerRight);
        // Only the start of the float's band has to fit: earlier floats start
        // no lower than this one, so none narrows the band further down.
        var (l, r) = EdgesAt(y, 0, containerLeft, containerRight);
        var rect = new Rect(left ? l : r - width, y, width, height);
        var shape = FloatShape.Create(child, rect, containerRight - containerLeft, axes);
        if (shape is not null)
        {
            _shapeCount++;
        }

        (left ? _left : _right).Add(new PlacedFloat(rect, shape));
        _order.Add(left);
        _lastTops.Push(_lastTop);
        _lastTop = y;
        return rect;
    }

    /// <summary>
    /// CSS 2.2 §9.5.2: the y below every float on <paramref name="side"/>
    /// (left, right or both), or negative infinity when there is none.
    /// </summary>
    public double ClearY(string side)
    {
        var y = double.NegativeInfinity;
        if (side is "left" or "both")
        {
            foreach (var f in _left)
            {
                y = Math.Max(y, f.Box.Bottom);
            }
        }

        if (side is "right" or "both")
        {
            foreach (var f in _right)
            {
                y = Math.Max(y, f.Box.Bottom);
            }
        }

        return y;
    }

    /// <summary>The lowest float bottom, for a root that grows to hold its
    /// floats (CSS 2.2 §10.6.7), or 0 with no floats.</summary>
    public double MaxFloatBottom() => Math.Max(0, ClearY("both"));

    /// <summary>Removes the floats placed after the context held
    /// <paramref name="count"/>.</summary>
    public void Rollback(int count)
    {
        while (_order.Count > count)
        {
            var left = _order[^1];
            _order.RemoveAt(_order.Count - 1);
            var list = left ? _left : _right;
            if (list[^1].Shape is not null)
            {
                _shapeCount--;
            }

            list.RemoveAt(list.Count - 1);
            _lastTop = _lastTops.Pop();
        }
    }
}

/// <summary>
/// A <see cref="FloatContext"/> seen from a box inside its root:
/// <paramref name="X"/> and <paramref name="Y"/> are the box's content-box
/// origin in the root's content coordinates.
/// </summary>
internal readonly record struct FloatSpace(FloatContext Context, double X, double Y, FloatShapeAxes Axes = default);
