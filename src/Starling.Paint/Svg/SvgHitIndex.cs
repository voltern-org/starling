// SPDX-License-Identifier: Apache-2.0
using System.Numerics;

namespace Starling.Paint.Svg;

/// <summary>
/// Where a node can be hit, in its parent's user space: nowhere, inside a
/// rectangle, or anywhere, for content whose area is costly to bound.
/// </summary>
internal abstract record SvgHitExtent
{
    private SvgHitExtent()
    {
    }

    public sealed record Nowhere : SvgHitExtent
    {
        public static readonly Nowhere Instance = new();
    }

    public sealed record Within(RectangleF Bounds) : SvgHitExtent;

    public sealed record Anywhere : SvgHitExtent
    {
        public static readonly Anywhere Instance = new();
    }

    public SvgHitExtent Union(SvgHitExtent other) => (this, other) switch
    {
        (Anywhere, _) or (_, Anywhere) => Anywhere.Instance,
        (Nowhere, _) => other,
        (_, Nowhere) => this,
        (Within a, Within b) => new Within(RectangleF.Union(a.Bounds, b.Bounds)),
        _ => Anywhere.Instance,
    };
}

/// <summary>
/// A grid over the hit extents of a container's children, in the
/// container's user space, so a hit test reads only the children whose
/// extent holds the point. Built for one container style and viewport.
/// </summary>
internal sealed class SvgHitIndex
{
    // Below this many children a scan of the extents is as fast as the grid.
    private const int GridThreshold = 16;

    private readonly SvgHitExtent[] _extents;
    private readonly int[] _anywhere;
    private readonly RectangleF _bounds;
    private readonly int _columns;
    private readonly int _rows;

    // Child indices of each cell, ascending; null for a scan of every child.
    private readonly int[][]? _cells;

    private SvgHitIndex(SvgStyle style, Vector2 viewport, SvgHitExtent[] extents)
    {
        Style = style;
        Viewport = viewport;
        _extents = extents;
        var anywhere = new List<int>();
        RectangleF? bounds = null;
        for (var i = 0; i < extents.Length; i++)
        {
            switch (extents[i])
            {
                case SvgHitExtent.Anywhere:
                    anywhere.Add(i);
                    break;
                case SvgHitExtent.Within within:
                    bounds = bounds is { } b ? RectangleF.Union(b, within.Bounds) : within.Bounds;
                    break;
            }
        }

        _anywhere = [.. anywhere];
        if (extents.Length < GridThreshold || bounds is not { Width: > 0, Height: > 0 } all)
        {
            return;
        }

        _bounds = all;
        var side = Math.Clamp((int)MathF.Sqrt(extents.Length), 2, 64);
        (_columns, _rows) = (side, side);
        var cells = new List<int>?[_columns * _rows];
        for (var i = 0; i < extents.Length; i++)
        {
            if (extents[i] is not SvgHitExtent.Within { Bounds: var r })
            {
                continue;
            }

            var (c0, r0) = Cell(r.Left, r.Top);
            var (c1, r1) = Cell(r.Right, r.Bottom);
            for (var row = r0; row <= r1; row++)
            {
                for (var column = c0; column <= c1; column++)
                {
                    (cells[(row * _columns) + column] ??= []).Add(i);
                }
            }
        }

        _cells = new int[cells.Length][];
        for (var i = 0; i < cells.Length; i++)
        {
            _cells[i] = cells[i] is { } list ? [.. list] : [];
        }
    }

    public SvgStyle Style { get; }

    public Vector2 Viewport { get; }

    public static SvgHitIndex Build(SvgStyle style, Vector2 viewport, SvgHitExtent[] extents) => new(style, viewport, extents);

    /// <summary>Adds to <paramref name="into"/> each child index whose extent
    /// can hold <paramref name="local"/>, topmost first.</summary>
    public void Candidates(Vector2 local, List<int> into)
    {
        if (_cells is null)
        {
            for (var i = _extents.Length - 1; i >= 0; i--)
            {
                if (Holds(_extents[i], local))
                {
                    into.Add(i);
                }
            }

            return;
        }

        var cell = Inside(local) ? _cells[CellIndex(local)] : [];

        // Merges the cell's children with those hit anywhere, both ascending, from the top.
        var (a, b) = (cell.Length - 1, _anywhere.Length - 1);
        while (a >= 0 || b >= 0)
        {
            if (b < 0 || (a >= 0 && cell[a] > _anywhere[b]))
            {
                var index = cell[a--];
                if (Holds(_extents[index], local))
                {
                    into.Add(index);
                }
            }
            else
            {
                into.Add(_anywhere[b--]);
            }
        }
    }

    private static bool Holds(SvgHitExtent extent, Vector2 point) => extent switch
    {
        SvgHitExtent.Anywhere => true,
        SvgHitExtent.Within { Bounds: var r } => point.X >= r.Left && point.X <= r.Right && point.Y >= r.Top && point.Y <= r.Bottom,
        _ => false,
    };

    private bool Inside(Vector2 point)
        => point.X >= _bounds.Left && point.X <= _bounds.Right && point.Y >= _bounds.Top && point.Y <= _bounds.Bottom;

    private int CellIndex(Vector2 point)
    {
        var (column, row) = Cell(point.X, point.Y);
        return (row * _columns) + column;
    }

    private (int Column, int Row) Cell(float x, float y)
        => (Math.Clamp((int)((x - _bounds.Left) / _bounds.Width * _columns), 0, _columns - 1),
            Math.Clamp((int)((y - _bounds.Top) / _bounds.Height * _rows), 0, _rows - 1));
}
