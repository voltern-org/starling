// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;

namespace Starling.Headless.Browse.Terminal;

internal abstract record BrowseMode
{
    private BrowseMode()
    {
    }

    internal sealed record Browsing : BrowseMode
    {
        internal static readonly Browsing Instance = new();
    }

    /// <summary>Editing the text of the outline row at <paramref name="Row"/>.</summary>
    internal sealed record EditingField(int Row, string Buffer) : BrowseMode;

    internal sealed record EnteringUrl(string Buffer) : BrowseMode;

    /// <summary>
    /// Keys go to the page, except Escape, which ends typing. <paramref name="HighSurrogate"/> is the first half of
    /// a character whose second half has not arrived yet.
    /// </summary>
    internal sealed record Typing(char? HighSurrogate) : BrowseMode
    {
        internal static readonly Typing Instance = new(HighSurrogate: null);
    }
}

internal enum BrowseView
{
    Outline = 0,
    Picture,
}

internal abstract record BrowseEffect
{
    private BrowseEffect()
    {
    }

    internal sealed record OpenUrl(string Url) : BrowseEffect;

    internal sealed record Activate(int Row) : BrowseEffect;

    internal sealed record SetText(int Row, string Text) : BrowseEffect;

    internal sealed record Back : BrowseEffect;

    internal sealed record Forward : BrowseEffect;

    internal sealed record Reload : BrowseEffect;

    /// <summary>Scrolls the page under the picture view.</summary>
    internal sealed record ScrollPicture(PictureScroll Scroll) : BrowseEffect;

    /// <summary>Presses the primary button. <paramref name="Modifiers"/> holds the keys held with it.</summary>
    internal sealed record Press(ViewportPoint Point, EventModifiers Modifiers) : BrowseEffect;

    internal sealed record Release(ViewportPoint Point) : BrowseEffect;

    internal sealed record Hover(ViewportPoint Point) : BrowseEffect;

    /// <summary>Moves the pointer with the primary button held, which extends a selection.</summary>
    internal sealed record Drag(ViewportPoint Point) : BrowseEffect;

    internal sealed record PressKey(PageKey Key) : BrowseEffect;

    /// <summary>Pastes <paramref name="Text"/> into the page as the clipboard's text.</summary>
    internal sealed record Paste(string Text) : BrowseEffect;

    /// <summary>Copies the page's selection.</summary>
    internal sealed record Copy : BrowseEffect;

    /// <summary>Focuses the element of the outline row at <paramref name="Row"/>.</summary>
    internal sealed record Focus(int Row) : BrowseEffect;

    internal sealed record Quit : BrowseEffect;
}

/// <summary>
/// What the browser shows. <see cref="Cursor"/> is a row index, 0 when the
/// outline is empty. <see cref="Scroll"/> is the first visible row and never
/// passes the cursor.
/// </summary>
internal sealed class BrowseState
{
    private BrowseState(PageOutline outline, int cursor, int scroll, BrowseMode mode, string status, BrowseView view)
    {
        Outline = outline;
        Cursor = Math.Clamp(cursor, 0, Math.Max(0, outline.Rows.Count - 1));
        Scroll = Math.Clamp(scroll, 0, Cursor);
        Mode = mode;
        Status = status;
        View = view;
    }

    public PageOutline Outline { get; }

    public int Cursor { get; }

    public int Scroll { get; }

    public BrowseMode Mode { get; }

    /// <summary>One line of text; empty when there is nothing to report.</summary>
    public string Status { get; }

    public BrowseView View { get; }

    public static BrowseState Create(PageOutline outline) =>
        new(outline, 0, 0, BrowseMode.Browsing.Instance, "", BrowseView.Outline);

    public OutlineRow? SelectedRow => Outline.Rows.Count == 0 ? null : Outline.Rows[Cursor];

    /// <summary>Moves the cursor (clamped) and scrolls just enough to keep it in view.</summary>
    public BrowseState WithCursor(int cursor, int viewportHeight) => WithCursorAndScroll(cursor, Scroll, viewportHeight);

    /// <summary>Sets both, then corrects the scroll so the cursor is in view and no space is wasted below the last row.</summary>
    public BrowseState WithCursorAndScroll(int cursor, int scroll, int viewportHeight)
    {
        var height = Math.Max(1, viewportHeight);
        var count = Outline.Rows.Count;
        var newCursor = Math.Clamp(cursor, 0, Math.Max(0, count - 1));
        var newScroll = Math.Clamp(scroll, 0, Math.Max(0, count - height));
        if (newCursor < newScroll)
        {
            newScroll = newCursor;
        }
        else if (newCursor >= newScroll + height)
        {
            newScroll = newCursor - height + 1;
        }

        return new BrowseState(Outline, newCursor, newScroll, Mode, Status, View);
    }

    public BrowseState WithMode(BrowseMode mode) => new(Outline, Cursor, Scroll, mode, Status, View);

    public BrowseState WithStatus(string status) => new(Outline, Cursor, Scroll, Mode, status, View);

    public BrowseState WithView(BrowseView view) => new(Outline, Cursor, Scroll, Mode, Status, view);

    /// <summary>
    /// Replaces the outline. Typing goes on, and other modes return to
    /// browsing, since an edit's row index belongs to the old outline. The
    /// cursor keeps its index, clamped, unless <paramref name="toTop"/> is set.
    /// </summary>
    public BrowseState WithOutline(PageOutline outline, bool toTop, int viewportHeight)
    {
        var mode = Mode is BrowseMode.Typing ? Mode : BrowseMode.Browsing.Instance;
        var replaced = new BrowseState(outline, 0, 0, mode, Status, View);
        return toTop
            ? replaced.WithCursorAndScroll(0, 0, viewportHeight)
            : replaced.WithCursorAndScroll(Cursor, Scroll, viewportHeight);
    }
}
