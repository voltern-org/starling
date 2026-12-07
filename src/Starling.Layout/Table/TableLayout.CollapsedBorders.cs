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
                var rank = TableBoxes.Display(box) == "table-column" ? 2 : 1;
                Add(box, rank, Math.Min(first, columns), Math.Min(end, columns), 0, rows);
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

                    cell.CollapsedEdges = PhysicalEdges(MaxWidth(_horizontal, rowIndex, cell.Column, end),
                        MaxWidth(_vertical, end, rowIndex, bottom), MaxWidth(_horizontal, bottom, cell.Column, end),
                        MaxWidth(_vertical, cell.Column, rowIndex, bottom));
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
                        "hidden" => 9, "double" => 8, "solid" => 7, "dashed" => 6, "dotted" => 5,
                        "ridge" => 4, "outset" => 3, "groove" => 2, "inset" => 1, _ => 0,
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

        public TableBorderSegment[] Segments(Structure structure, double[] columns, double gridTop)
        {
            var rows = new List<double> { gridTop };
            foreach (var row in structure.Groups.SelectMany(group => group.Rows))
            {
                rows.Add(rows[^1] + row.Box.Frame.Height);
            }

            var segments = new List<(Edge Winner, TableBorderSegment Segment)>();
            Collect(_horizontal, _vertical, rows, columns, vertical: false);
            Collect(_vertical, _horizontal, columns, rows, vertical: true);
            return segments.OrderBy(pair => pair.Winner.Priority).Select(pair => pair.Segment).ToArray();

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
                    var offset = lines[line] - winner.Width / 2;
                    var rect = vertical ? new Rect(offset, from, winner.Width, to - from) : new Rect(from, offset, to - from, winner.Width);
                    var bounds = _rightToLeft ? Mirror(rect, columns[^1]) : rect;
                    segments.Add((winner, new TableBorderSegment(bounds, vertical, winner.Owner, winner.Side.Style, winner.Side.Color)));
                }
            }
        }
    }
}
