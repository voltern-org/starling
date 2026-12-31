// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Tree;

namespace Starling.Layout.Table;

internal sealed partial class TableLayout
{
    internal static Edges CollapsedOuterEdges(Box.Box table, Size? viewport, TableLayout? tables)
        => (tables?.GetStructure(table) ?? Build(table, viewport)).Borders!.OuterEdges;

    private readonly record struct Side(PropertyId Style, PropertyId Width, PropertyId Color)
    {
        public static readonly Side Top = new(PropertyId.BorderTopStyle, PropertyId.BorderTopWidth, PropertyId.BorderTopColor);
        public static readonly Side Bottom = new(PropertyId.BorderBottomStyle, PropertyId.BorderBottomWidth, PropertyId.BorderBottomColor);
        public static readonly Side Left = new(PropertyId.BorderLeftStyle, PropertyId.BorderLeftWidth, PropertyId.BorderLeftColor);
        public static readonly Side Right = new(PropertyId.BorderRightStyle, PropertyId.BorderRightWidth, PropertyId.BorderRightColor);
    }

    private readonly record struct Edge(Box.Box Owner, Side Side, double Width, int StyleRank, int SourceRank)
    {
        public Box.Box? Before { get; init; }
        public Box.Box? After { get; init; }
        public (bool Hidden, double Width, int Style, int Source) Priority => (StyleRank == 9, Width, StyleRank, SourceRank);
    }

    private sealed class BorderGrid
    {
        private readonly Dictionary<(int Line, int Track), Edge> _horizontal = [];
        private readonly Dictionary<(int Line, int Track), Edge> _vertical = [];
        private readonly bool _rightToLeft;
        public Edges OuterEdges { get; }

        public BorderGrid(Box.Box table, Structure structure, Size? viewport)
        {
            _rightToLeft = IsRightToLeft(table);
            var columns = structure.ColumnCount;
            var rows = structure.Groups.Sum(group => group.Rows.Count);
            Add(table, 0, 0, columns, 0, rows);
            foreach (var (box, first, end, _) in ColumnRanges(table))
            {
                var stop = Math.Min(end, columns);
                if (TableBoxes.Display(box) == "table-column")
                {
                    // HTML repeats the column box for each track in its span.
                    for (var column = first; column < stop; column++)
                    {
                        Add(box, 2, column, column + 1, 0, rows);
                    }
                }
                else
                {
                    Add(box, 1, Math.Min(first, columns), stop, 0, rows);
                }
            }

            var rowIndex = 0;
            foreach (var group in structure.Groups)
            {
                if (group.Box is { } box)
                {
                    Add(box, 3, 0, columns, rowIndex, rowIndex + group.Rows.Count);
                }

                foreach (var row in group.Rows)
                {
                    Add(row.Box, 4, 0, columns, rowIndex, rowIndex + 1);
                    foreach (var cell in row.Cells)
                    {
                        Add(cell.Box, 5, cell.Column, cell.Column + cell.Span, rowIndex, rowIndex + cell.RowSpan);
                    }

                    rowIndex++;
                }
            }

            OuterEdges = PhysicalEdges(MaxWidth(_horizontal, 0, 0, columns), Width(_vertical, columns, 0),
                MaxWidth(_horizontal, rows, 0, columns), Width(_vertical, 0, 0));
            rowIndex = 0;
            foreach (var row in structure.Groups.SelectMany(group => group.Rows))
            {
                foreach (var cell in row.Cells)
                {
                    var end = cell.Column + cell.Span;
                    var bottom = rowIndex + cell.RowSpan;
                    for (var r = rowIndex; r < bottom; r++)
                    {
                        for (var line = cell.Column + 1; line < end; line++)
                        {
                            _vertical.Remove((line, r));
                        }
                    }

                    for (var line = rowIndex + 1; line < bottom; line++)
                    {
                        for (var c = cell.Column; c < end; c++)
                        {
                            _horizontal.Remove((line, c));
                        }
                    }

                    cell.CollapsedEdges = PhysicalEdges(Attach(_horizontal, rowIndex, cell.Column, end, cell.Box, before: false),
                        Attach(_vertical, end, rowIndex, bottom, cell.Box, before: true),
                        Attach(_horizontal, bottom, cell.Column, end, cell.Box, before: true),
                        Attach(_vertical, cell.Column, rowIndex, bottom, cell.Box, before: false));
                }

                rowIndex++;
            }

            void Add(Box.Box owner, int sourceRank, int first, int end, int top, int bottom)
            {
                if (first == end || top == bottom)
                {
                    return;
                }

                AddSide(_horizontal, Side.Top, top, first, end);
                AddSide(_horizontal, Side.Bottom, bottom, first, end);
                AddSide(_vertical, _rightToLeft ? Side.Right : Side.Left, first, top, bottom);
                AddSide(_vertical, _rightToLeft ? Side.Left : Side.Right, end, top, bottom);

                void AddSide(Dictionary<(int Line, int Track), Edge> edges, Side side, int line, int start, int stop)
                {
                    // CSS 2 §17.6.2.1 resolves hidden first, then width, style
                    // and source (cell, row, row group, column, column group, table).
                    var rank = (owner.Style?.Get(side.Style) as CssKeyword)?.Name switch
                    {
                        "hidden" => 9,
                        "double" => 8,
                        "solid" => 7,
                        "dashed" => 6,
                        "dotted" => 5,
                        "ridge" => 4,
                        "outset" => 3,
                        "groove" => 2,
                        "inset" => 1,
                        _ => 0,
                    };
                    if (rank == 0)
                    {
                        return;
                    }

                    var candidate = new Edge(owner, side, rank == 9 ? 0 : BlockLayout.ResolveBorderWidth(owner.Style, side.Width, side.Style, viewport), rank, sourceRank);
                    for (var i = start; i < stop; i++)
                    {
                        var key = (line, i);
                        if (!edges.TryGetValue(key, out var other) || candidate.Priority.CompareTo(other.Priority) > 0)
                        {
                            edges[key] = candidate;
                        }
                    }
                }
            }
        }

        private Edges PhysicalEdges(double top, double end, double bottom, double start)
            => _rightToLeft ? new Edges(top, start, bottom, end) : new Edges(top, end, bottom, start);

        // Each cell supplies half of a collapsed border to its track.
        private static double Width(Dictionary<(int Line, int Track), Edge> edges, int line, int track)
            => edges.TryGetValue((line, track), out var edge) ? edge.Width / 2 : 0;

        private static double MaxWidth(Dictionary<(int Line, int Track), Edge> edges, int line, int first, int end)
        {
            var width = 0d;
            for (var i = first; i < end; i++)
            {
                width = Math.Max(width, Width(edges, line, i));
            }

            return width;
        }

        // The adjacent cells paint the two halves of a shared border in their
        // own stacking contexts (CSS Tables 3 §5.3.3.1).
        private static double Attach(Dictionary<(int Line, int Track), Edge> edges, int line, int first, int end, Box.Box cell, bool before)
        {
            var width = 0d;
            for (var i = first; i < end; i++)
            {
                var key = (line, i);
                if (edges.TryGetValue(key, out var edge))
                {
                    edges[key] = before ? edge with { Before = cell } : edge with { After = cell };
                    width = Math.Max(width, edge.Width / 2);
                }
            }

            return width;
        }

        private sealed record CellFragments(double OriginX, double OriginY, double Left, double Top, double Right, double Bottom)
        {
            public List<TableBorderSegment> Edges { get; } = [];

            public void Add(TableBorderSegment segment)
            {
                var clip = segment.Clip ?? segment.Bounds;
                // Only outer table edges extend beyond a cell. At a corner
                // all interior pieces stop at that cell's grid lines.
                var x = Math.Max(clip.X, Left);
                var y = Math.Max(clip.Y, Top);
                var bounded = new Rect(x, y, Math.Min(clip.Right, Right) - x, Math.Min(clip.Bottom, Bottom) - y);
                if (bounded.Width > 0 && bounded.Height > 0)
                {
                    Edges.Add(segment with
                    {
                        Bounds = segment.Bounds.Translate(-OriginX, -OriginY),
                        Clip = bounded == segment.Bounds ? null : bounded.Translate(-OriginX, -OriginY),
                    });
                }
            }
        }

        public TableBorderSegment[] Segments(Structure structure, double[] columns, double gridTop)
        {
            if (_horizontal.Count == 0 && _vertical.Count == 0)
            {
                return [];
            }

            var rows = new List<double> { gridTop };
            var parts = new Dictionary<Box.Box, CellFragments>();
            var rowCount = structure.Groups.Sum(group => group.Rows.Count);
            foreach (var row in structure.Groups.SelectMany(group => group.Rows))
            {
                foreach (var cell in row.Cells)
                {
                    var box = cell.Box;
                    var atStart = cell.Column == 0;
                    var atEnd = cell.Column + cell.Span == structure.ColumnCount;
                    parts[box] = new CellFragments(box.Frame.X + box.Border.Left + box.Padding.Left, rows[^1] + box.Border.Top + box.Padding.Top,
                        (_rightToLeft ? atEnd : atStart) ? double.NegativeInfinity : box.Frame.X,
                        rows.Count == 1 ? double.NegativeInfinity : rows[^1],
                        (_rightToLeft ? atStart : atEnd) ? double.PositiveInfinity : box.Frame.Right,
                        rows.Count - 1 + cell.RowSpan == rowCount ? double.PositiveInfinity : rows[^1] + box.Frame.Height);
                }

                rows.Add(rows[^1] + row.Box.Frame.Height);
            }

            var segments = new List<(Edge Winner, Box.Box? Cell, TableBorderSegment Segment)>();
            Collect(_horizontal, _vertical, rows, columns, vertical: false);
            Collect(_vertical, _horizontal, columns, rows, vertical: true);
            var uncovered = new List<TableBorderSegment>();
            foreach (var (_, cell, segment) in segments.OrderBy(part => part.Winner.Priority))
            {
                if (cell is null)
                {
                    uncovered.Add(segment);
                    continue;
                }

                parts[cell].Add(segment);
            }

            foreach (var (cell, part) in parts)
            {
                cell.TableBorders = [.. part.Edges];
            }

            return [.. uncovered];

            void Collect(Dictionary<(int Line, int Track), Edge> edges, Dictionary<(int Line, int Track), Edge> crossing,
                IReadOnlyList<double> lines, IReadOnlyList<double> tracks, bool vertical)
            {
                foreach (var ((line, track), winner) in edges)
                {
                    if (winner.Width <= 0)
                    {
                        continue;
                    }

                    var from = tracks[track] - Math.Max(Width(crossing, track, line - 1), Width(crossing, track, line));
                    var to = tracks[track + 1] + Math.Max(Width(crossing, track + 1, line - 1), Width(crossing, track + 1, line));
                    var center = lines[line];
                    var half = winner.Width / 2;
                    var rect = vertical ? new Rect(center - half, from, winner.Width, to - from) : new Rect(from, center - half, to - from, winner.Width);
                    var bounds = _rightToLeft ? Mirror(rect, columns[^1]) : rect;
                    var segment = new TableBorderSegment(bounds, vertical, winner.Owner, winner.Side.Style, winner.Side.Color);

                    if (line == 0 || line == lines.Count - 1)
                    {
                        segments.Add((winner, winner.Before ?? winner.After, segment));
                        continue;
                    }

                    var before = vertical ? rect with { Width = half } : rect with { Height = half };
                    var after = vertical ? before.Translate(half, 0) : before.Translate(0, half);
                    segments.Add((winner, winner.Before, segment with { Clip = _rightToLeft ? Mirror(before, columns[^1]) : before }));
                    segments.Add((winner, winner.After, segment with { Clip = _rightToLeft ? Mirror(after, columns[^1]) : after }));
                }
            }
        }
    }
}
