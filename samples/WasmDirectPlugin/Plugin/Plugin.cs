// SPDX-License-Identifier: Apache-2.0
namespace WasmDirectPlugin;

internal static partial class UiExports
{
    private const int Padding = 16;
    private const int HeaderHeight = 48;
    private const int RowHeight = 36;
    private const uint Background = 0xFFFFFFFF;
    private const uint HeaderFill = 0x1F2937FF;
    private const uint HeaderText = 0xFFFFFFFF;
    private const uint RowText = 0x111827FF;
    private const uint Divider = 0xE5E7EBFF;
    private const uint SelectedFill = 0xDBEAFEFF;

    private static readonly Bookmark[] Bookmarks =
    [
        new("Starling on GitHub", "https://github.com/voltern-org/starling"),
        new("NetWasm documentation", "https://www.netwasm.com/"),
        new("Starling website", "https://starlingbrowser.com/"),
    ];

    private static int s_selected = -1;

    public static partial DrawOp[] Render(uint width, uint height)
    {
        var w = (int)width;
        var ops = new List<DrawOp>(4 + Bookmarks.Length * 3)
        {
            DrawOp.Rect(new FillRect(0, 0, w, (int)height, Background)),
            DrawOp.Rect(new FillRect(0, 0, w, HeaderHeight, HeaderFill)),
            DrawOp.Text(new TextRun(Padding, 31, 18, HeaderText, "Bookmarks")),
        };
        var count = $"{Bookmarks.Length} saved";
        var countWidth = (int)HostImports.MeasureText(count, 13);
        ops.Add(DrawOp.Text(new TextRun(w - Padding - countWidth, 30, 13, HeaderText, count)));
        for (var i = 0; i < Bookmarks.Length; i++)
        {
            var top = HeaderHeight + i * RowHeight;
            if (i == s_selected)
            {
                ops.Add(DrawOp.Rect(new FillRect(0, top, w, RowHeight, SelectedFill)));
            }

            ops.Add(DrawOp.Text(new TextRun(Padding, top + 23, 14, RowText, Bookmarks[i].Title)));
            ops.Add(DrawOp.Rect(new FillRect(0, top + RowHeight - 1, w, 1, Divider)));
        }

        var status = s_selected < 0 ? "Nothing selected" : $"Selected: {Bookmarks[s_selected].Title}";
        ops.Add(DrawOp.Text(new TextRun(Padding, HeaderHeight + Bookmarks.Length * RowHeight + 28, 12, RowText, status)));
        return [.. ops];
    }

    /// <summary>Returns whether the press changed what <see cref="Render"/> draws.</summary>
    public static partial bool PointerDown(int x, int y)
    {
        var row = y < HeaderHeight ? -1 : (y - HeaderHeight) / RowHeight;
        var hit = row >= 0 && row < Bookmarks.Length ? row : -1;
        if (hit >= 0)
        {
            HostImports.OpenUrl(Bookmarks[hit].Url);
        }

        if (hit == s_selected)
        {
            return false;
        }

        s_selected = hit;
        return true;
    }

    private sealed record Bookmark(string Title, string Url);
}
