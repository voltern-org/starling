// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Engine;
using Starling.Engine.Accessibility;

namespace Starling.Headless.Browse.Terminal;

internal enum LineStyle
{
    Plain = 0,
    Reverse,
    Toolbar,
    Address,
}

internal readonly record struct FrameLine(string Text, LineStyle Style);

internal static class Toolbar
{
    public const int ButtonWidth = 3;
    public const int ReloadColumn = 2 * ButtonWidth;
    public const int ButtonsWidth = 3 * ButtonWidth;
    private const string Quit = " EXIT ";
    public const int QuitWidth = 6;

    public static bool HasQuit(int width) => width >= ButtonsWidth + QuitWidth;

    public static FrameLine Render(BrowseState state, int width, string? loadingUrl, string tabControls)
    {
        var buttons = loadingUrl is null ? " ←  →  ↻ " : " ←  →  ■ ";
        var close = HasQuit(width) ? tabControls + Quit : "";
        var space = width - ButtonsWidth - close.Length;
        if (space <= 0)
        {
            return new(buttons[..(width - close.Length)] + close, LineStyle.Toolbar);
        }

        if (state.Mode is BrowseMode.EnteringUrl edit)
        {
            var address = TextFit.KeepTail("", TextFit.Sanitize(edit.Buffer) + "▏", space - 1);
            return new(buttons + (space == 1 ? "▏" : (" " + address).PadRight(space)) + close, LineStyle.Address);
        }

        var url = TextFit.Sanitize(loadingUrl ?? state.Outline.Url);
        var title = loadingUrl is null ? TextFit.Sanitize(state.Outline.Title) : "";
        var field = title.Length > 0 && url.Length + title.Length + 5 <= space
            ? " " + url.PadRight(space - title.Length - 2) + title + " "
            : TextFit.Truncate(" " + url, space).PadRight(space);
        return new(buttons + field + close, LineStyle.Toolbar);
    }
}

internal static class OutlineRenderer
{
    public const string SelectedMarker = "> ";
    public const string UnselectedMarker = "  ";
    public const string TypingStatus = "-- TYPING --";

    /// <summary>Outline rows that fit between the title bar and the status line; at least 1.</summary>
    public static int ViewportHeight(TerminalSize size) => Math.Max(1, size.Rows - 2);

    /// <summary>
    /// Returns the title bar, one line per viewport row (blank past the end of
    /// the outline), and the status or prompt line. Every line fits
    /// <see cref="TerminalSize.Columns"/> text elements.
    /// </summary>
    public static IReadOnlyList<FrameLine> Render(BrowseState state, TerminalSize size, FrameLine? toolbar = null, bool confirmClose = false)
    {
        var width = Math.Max(0, size.Columns);
        var height = ViewportHeight(size);
        var lines = new List<FrameLine>(height + 2) { toolbar ?? Toolbar.Render(state, width, null, "") };

        var rows = state.Outline.Rows;
        for (var i = state.Scroll; i < state.Scroll + height; i++)
        {
            // The picture is drawn over these lines.
            if (i >= rows.Count || state.View == BrowseView.Picture)
            {
                lines.Add(new FrameLine("", LineStyle.Plain));
                continue;
            }

            var selected = i == state.Cursor;
            var text = (selected ? SelectedMarker : UnselectedMarker) + FormatRow(rows[i]);
            lines.Add(new FrameLine(TextFit.Truncate(text, width), selected ? LineStyle.Reverse : LineStyle.Plain));
        }

        lines.Add(BottomLine(state, width));

        // Writing more lines than the screen has would scroll it.
        if (lines.Count > size.Rows)
        {
            lines.RemoveRange(Math.Max(1, size.Rows), lines.Count - Math.Max(1, size.Rows));
        }

        if (confirmClose)
        {
            const string question = "Do you want to close all tabs? [y/N]";
            lines[^1] = new FrameLine(TextFit.Truncate(width >= question.Length ? question : "Close all? [y/N]", width), LineStyle.Reverse);
        }

        return lines;
    }

    public static string FormatRow(OutlineRow row)
    {
        var indent = new string(' ', 2 * Math.Max(0, row.Depth));
        var name = TextFit.Sanitize(row.Name);
        var value = TextFit.Sanitize(row.FieldText);
        var isChecked = row.Kind is RowKind.Toggle { Checked: true };
        return indent + (row.Role switch
        {
            AccessibilityRole.Heading when row.Kind is RowKind.Heading heading => new string('#', heading.Level) + " " + name,
            AccessibilityRole.CheckBox => (isChecked ? "[x] " : "[ ] ") + name,
            AccessibilityRole.Switch => (isChecked ? "[on] " : "[off] ") + name,
            AccessibilityRole.RadioButton => (isChecked ? "(*) " : "( ) ") + name,
            AccessibilityRole.TextField => "[field] " + name + ": " + value,
            AccessibilityRole.ComboBox => "[combo] " + name + ": " + value,
            _ when Marker(row) is { } marker => marker + (name.Length == 0 ? "" : " " + name),
            _ => name,
        });
    }

    private static string? Marker(OutlineRow row) =>
        row.Role switch
        {
            AccessibilityRole.Link => "[link]",
            AccessibilityRole.Button => "[button]",
            AccessibilityRole.Image => "[image]",
            AccessibilityRole.List => "[list]",
            AccessibilityRole.ListItem => "-",
            AccessibilityRole.Navigation => "[nav]",
            AccessibilityRole.Banner => "[banner]",
            AccessibilityRole.ContentInfo => "[footer]",
            AccessibilityRole.Main => "[main]",
            AccessibilityRole.Article => "[article]",
            AccessibilityRole.Region => "[region]",
            AccessibilityRole.Complementary => "[aside]",
            AccessibilityRole.Form => "[form]",
            AccessibilityRole.Search => "[search]",
            _ => row.Kind switch
            {
                RowKind.Link => "[link]",
                RowKind.Button => "[button]",
                RowKind.Field => "[field]",
                RowKind.Toggle => "[toggle]",
                _ => null,
            },
        };

    private static FrameLine BottomLine(BrowseState state, int width) =>
        state.Mode switch
        {
            BrowseMode.Browsing when state.Status.Length == 0
                && state.View == BrowseView.Picture
                && state.SelectedRow is { } selected => Plain(FormatRow(selected).TrimStart(), width),
            BrowseMode.Browsing => Plain(TextFit.Sanitize(state.Status), width),
            BrowseMode.EditingField edit => Prompt(FieldLabel(state.Outline, edit.Row), edit.Buffer, width),
            BrowseMode.EnteringUrl => Plain("", width),
            BrowseMode.Typing => Plain(state.Status.Length == 0 ? TypingStatus : TextFit.Sanitize(state.Status), width),
            _ => throw new InvalidOperationException($"Unknown mode {state.Mode}."),
        };

    private static string FieldLabel(PageOutline outline, int row)
    {
        var name = row >= 0 && row < outline.Rows.Count ? TextFit.Sanitize(outline.Rows[row].Name) : "";
        return (name.Length == 0 ? "Text" : name) + ": ";
    }

    private static FrameLine Plain(string text, int width) => new(TextFit.Truncate(text, width), LineStyle.Plain);

    private static FrameLine Prompt(string label, string buffer, int width) =>
        new(TextFit.KeepTail(label, TextFit.Sanitize(buffer), width), LineStyle.Plain);
}

/// <summary>Where a picture is drawn: the screen line below the title bar, in whole cells.</summary>
internal readonly record struct PictureBox(int Columns, int Rows)
{
    /// <summary>The screen row of the picture's top edge, counted from 0.</summary>
    public const int TopRow = 1;

    // The page gets this many CSS pixels per column, so its layout width does
    // not depend on the font size. A cell of unknown size is taken to be 8 by
    // 16 pixels at a scale of 1, about a cell at a 1x text size.
    private const int CssPixelsPerColumn = 8;
    private const int UnknownCellWidthPx = 8;
    private const int UnknownCellHeightPx = 16;

    /// <summary>
    /// The frame that fills the space between the title bar and the status line.
    /// With a known cell size, its picture is exactly the space's columns and
    /// rows times the cell's pixels, so the terminal draws it without scaling:
    /// the scale comes from the cell width, the viewport height from the picture
    /// height divided by the scale, rounded up, and the bitmap is cut to the picture.
    /// </summary>
    public static PageFrame Frame(TerminalSize size)
    {
        var columns = Math.Max(1, size.Columns);
        var rows = Math.Max(1, size.Rows - 2);
        if (size.Cell is CellSize.Pixels cell)
        {
            var pictureWidth = (long)columns * cell.Width;
            var pictureHeight = (long)rows * cell.Height;
            var viewportHeight = ((pictureHeight * CssPixelsPerColumn) + cell.Width - 1) / cell.Width;
            if (pictureWidth <= int.MaxValue && pictureHeight <= int.MaxValue && viewportHeight <= int.MaxValue
                && PageFrame.Scaled(
                    new ViewportSize(columns * CssPixelsPerColumn, (int)viewportHeight),
                    (double)cell.Width / CssPixelsPerColumn,
                    (int)pictureWidth,
                    (int)pictureHeight) is { } scaled)
            {
                return scaled;
            }
        }

        return PageFrame.Unscaled(new ViewportSize(columns * UnknownCellWidthPx, rows * UnknownCellHeightPx));
    }

    /// <summary>
    /// The largest box with the picture's shape that fits between the title bar
    /// and the status line. A picture of <see cref="Frame"/> fills it. Null
    /// when the picture or the screen has no area.
    /// </summary>
    public static PictureBox? Fit(TerminalSize size, int pictureWidth, int pictureHeight)
    {
        var maxRows = size.Rows - 2;
        if (size.Columns < 1 || maxRows < 1 || pictureWidth < 1 || pictureHeight < 1)
        {
            return null;
        }

        var (cellWidth, cellHeight) = size.Cell is CellSize.Pixels cell
            ? (cell.Width, cell.Height)
            : (UnknownCellWidthPx, UnknownCellHeightPx);

        // Integer arithmetic, so a picture of exactly the frame is never a cell short.
        long width = pictureWidth;
        long height = pictureHeight;
        var columns = (int)Math.Min(size.Columns, (long)maxRows * cellHeight * width / (height * cellWidth));
        var rowsTimesTwo = 2L * columns * cellWidth * height / (width * cellHeight);
        var rows = (int)Math.Min(maxRows, (rowsTimesTwo + 1) / 2);
        return columns < 1 || rows < 1 ? null : new PictureBox(columns, rows);
    }

    /// <summary>
    /// The picture pixel under the centre of the cell of the box nearest
    /// <paramref name="cell"/>, which is that cell when it is inside the box.
    /// </summary>
    public PicturePoint NearestPointAt(ScreenCell cell, int pictureWidth, int pictureHeight) =>
        new(
            (Math.Clamp(cell.Column, 0, Columns - 1) + 0.5) * pictureWidth / Columns,
            (Math.Clamp(cell.Row - TopRow, 0, Rows - 1) + 0.5) * pictureHeight / Rows);

    /// <summary>
    /// The picture pixel under the centre of <paramref name="cell"/>, or null
    /// when the cell is outside the box. The picture is stretched to fill the box.
    /// </summary>
    public PicturePoint? PointAt(ScreenCell cell, int pictureWidth, int pictureHeight)
    {
        var row = cell.Row - TopRow;
        if (cell.Column < 0 || cell.Column >= Columns || row < 0 || row >= Rows)
        {
            return null;
        }

        return new PicturePoint(
            (cell.Column + 0.5) * pictureWidth / Columns,
            (row + 0.5) * pictureHeight / Rows);
    }
}

internal static class TextFit
{
    /// <summary>
    /// Replaces control characters with spaces. Page text is untrusted: an ESC
    /// would reach the terminal as an escape sequence, and a newline would
    /// break the one-line-per-row frame.
    /// </summary>
    public static string Sanitize(string text)
    {
        var span = text.AsSpan();
        if (!span.ContainsAnyInRange('\u0000', '\u001F') && !span.ContainsAnyInRange('\u007F', '\u009F'))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        return builder.ToString();
    }

    /// <summary>Cuts <paramref name="text"/> to at most <paramref name="width"/> text elements.</summary>
    public static string Truncate(string text, int width)
    {
        if (width <= 0)
        {
            return "";
        }

        var count = 0;
        for (var i = 0; i < text.Length; i += StringInfo.GetNextTextElementLength(text, i))
        {
            if (count == width)
            {
                return text[..i];
            }

            count++;
        }

        return text;
    }

    /// <summary>
    /// Fits <paramref name="label"/> + <paramref name="buffer"/> in
    /// <paramref name="width"/> text elements, dropping the start of the buffer
    /// first so the text being typed stays visible.
    /// </summary>
    public static string KeepTail(string label, string buffer, int width)
    {
        var labelLength = CountTextElements(label);
        if (labelLength >= width)
        {
            return Truncate(label + buffer, width);
        }

        var drop = CountTextElements(buffer) - (width - labelLength);
        if (drop <= 0)
        {
            return label + buffer;
        }

        var start = 0;
        for (var n = 0; n < drop; n++)
        {
            start += StringInfo.GetNextTextElementLength(buffer, start);
        }

        return label + buffer[start..];
    }

    private static int CountTextElements(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i += StringInfo.GetNextTextElementLength(text, i))
        {
            count++;
        }

        return count;
    }
}
