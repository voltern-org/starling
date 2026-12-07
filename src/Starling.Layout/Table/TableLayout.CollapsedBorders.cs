// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Table;

internal sealed partial class TableLayout
{
    [Flags]
    private enum HiddenSides : byte { None = 0, Top = 1, Right = 2, Bottom = 4, Left = 8 }

    // CSS 2 §17.6.2.1: hidden on any table part suppresses coincident
    // borders, including the facing border supplied by an adjacent cell.
    private static void SuppressHiddenEdges(Box.Box table, Structure structure)
    {
        var columns = structure.ColumnCount;
        var rows = structure.Groups.Sum(group => group.Rows.Count);
        var horizontal = new HashSet<(int Line, int Track)>();
        var vertical = new HashSet<(int Line, int Track)>();
        Add(table, 0, columns, 0, rows);
        foreach (var (box, first, end, _) in ColumnRanges(table))
        {
            Add(box, Math.Min(first, columns), Math.Min(end, columns), 0, rows);
        }

        var rowIndex = 0;
        foreach (var group in structure.Groups)
        {
            if (group.Box is { } box)
            {
                Add(box, 0, columns, rowIndex, rowIndex + group.Rows.Count);
            }

            foreach (var row in group.Rows)
            {
                Add(row.Box, 0, columns, rowIndex, rowIndex + 1);
                foreach (var cell in row.Cells)
                {
                    Add(cell.Box, cell.Column, cell.Column + cell.Span, rowIndex, rowIndex + 1);
                }

                rowIndex++;
            }
        }

        if (horizontal.Count == 0 && vertical.Count == 0)
        {
            return;
        }

        rowIndex = 0;
        foreach (var group in structure.Groups)
        {
            foreach (var row in group.Rows)
            {
                foreach (var cell in row.Cells)
                {
                    var end = cell.Column + cell.Span;
                    if (AllHidden(horizontal, rowIndex, cell.Column, end))
                    {
                        cell.Hidden |= HiddenSides.Top;
                    }
                    if (AllHidden(horizontal, rowIndex + 1, cell.Column, end))
                    {
                        cell.Hidden |= HiddenSides.Bottom;
                    }
                    if (vertical.Contains((cell.Column, rowIndex)))
                    {
                        cell.Hidden |= HiddenSides.Left;
                    }
                    if (vertical.Contains((end, rowIndex)))
                    {
                        cell.Hidden |= HiddenSides.Right;
                    }
                }

                rowIndex++;
            }
        }

        void Add(Box.Box box, int first, int end, int top, int bottom)
        {
            if (first == end || top == bottom)
            {
                return;
            }

            AddSide(horizontal, PropertyId.BorderTopStyle, top, first, end);
            AddSide(horizontal, PropertyId.BorderBottomStyle, bottom, first, end);
            AddSide(vertical, PropertyId.BorderLeftStyle, first, top, bottom);
            AddSide(vertical, PropertyId.BorderRightStyle, end, top, bottom);

            void AddSide(HashSet<(int Line, int Track)> edges, PropertyId style, int line, int start, int stop)
            {
                if (box.Style?.Get(style) is CssKeyword { Name: "hidden" })
                {
                    for (var i = start; i < stop; i++)
                    {
                        edges.Add((line, i));
                    }
                }
            }
        }
    }

    private static bool AllHidden(HashSet<(int Line, int Track)> edges, int line, int first, int end)
    {
        for (var i = first; i < end; i++)
        {
            if (!edges.Contains((line, i)))
            {
                return false;
            }
        }

        return true;
    }
}
