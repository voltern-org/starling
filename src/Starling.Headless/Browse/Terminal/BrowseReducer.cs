// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Dom.Events;

namespace Starling.Headless.Browse.Terminal;

internal readonly record struct BrowseTransition(BrowseState State, BrowseEffect? Effect);

internal static class BrowseReducer
{
    public static BrowseTransition Reduce(BrowseState state, BrowseKey key, int viewportHeight) =>
        state.Mode switch
        {
            _ when key is BrowseKey.Chord('l', EventModifiers.Control) => Next(state.WithMode(new BrowseMode.EnteringUrl(""))),
            BrowseMode.Browsing => Browse(state, key, Math.Max(1, viewportHeight)),
            BrowseMode.EditingField edit => EditText(
                state,
                key,
                edit.Buffer,
                buffer => new BrowseMode.EditingField(edit.Row, buffer),
                buffer => new BrowseEffect.SetText(edit.Row, buffer)),
            BrowseMode.EnteringUrl url => EditText(
                state,
                key,
                url.Buffer,
                static buffer => new BrowseMode.EnteringUrl(buffer),
                static buffer => string.IsNullOrWhiteSpace(buffer) ? null : new BrowseEffect.OpenUrl(buffer.Trim())),
            BrowseMode.Typing typing => Type(state, key, typing),
            _ => throw new InvalidOperationException($"Unknown mode {state.Mode}."),
        };

    /// <summary>
    /// A release or drag outside the picture acts at its nearest edge, so a
    /// selection can be dragged past it.
    /// </summary>
    public static BrowseTransition ReducePointer(BrowseState state, PointerInput pointer, PlacedPicture? picture)
    {
        if (pointer is PointerInput.Press { Button: Engine.MouseButton.Primary, Cell: { Row: 0, Column: var column } })
        {
            var browsing = state.WithMode(BrowseMode.Browsing.Instance);
            return column switch
            {
                < Toolbar.ButtonWidth => new(browsing, new BrowseEffect.Back()),
                < Toolbar.ReloadColumn => new(browsing, new BrowseEffect.Forward()),
                < Toolbar.ButtonsWidth => new(browsing, new BrowseEffect.Reload()),
                _ => Next(state.Mode is BrowseMode.EnteringUrl ? state : state.WithMode(new BrowseMode.EnteringUrl(""))),
            };
        }

        if (state.Mode is not (BrowseMode.Browsing or BrowseMode.Typing) || state.View != BrowseView.Picture || picture is null)
        {
            return Next(state);
        }

        var (width, height) = (picture.Picture.Width, picture.Picture.Height);
        ViewportPoint? At(ScreenCell cell) =>
            picture.Box.PointAt(cell, width, height) is { } point ? picture.Picture.ToViewport(point) : null;
        ViewportPoint Nearest(ScreenCell cell) => picture.Picture.ToViewport(picture.Box.NearestPointAt(cell, width, height));
        static Engine.PointerInput Input(ViewportPoint point, Engine.MouseButton button, EventModifiers modifiers) =>
            new(point.X, point.Y, button, modifiers);

        return pointer switch
        {
            PointerInput.Wheel wheel => Scroll(state, new PictureScroll.Lines(wheel.Lines)),
            PointerInput.Press press when At(press.Cell) is { } point =>
                new BrowseTransition(state, new BrowseEffect.Press(Input(point, press.Button, press.Modifiers))),
            PointerInput.Release release =>
                new BrowseTransition(state, new BrowseEffect.Release(Input(Nearest(release.Cell), release.Button, release.Modifiers))),
            PointerInput.Drag drag => new BrowseTransition(state, new BrowseEffect.Drag(Nearest(drag.Cell))),
            PointerInput.Move move => new BrowseTransition(state, new BrowseEffect.Hover(At(move.Cell))),
            _ => Next(state),
        };
    }

    /// <summary>
    /// Text pasted into the terminal goes to the page while typing, and into
    /// the prompt as one line while editing a field or URL.
    /// </summary>
    public static BrowseTransition ReducePaste(BrowseState state, string text) =>
        state.Mode switch
        {
            BrowseMode.Typing => new BrowseTransition(state.WithMode(BrowseMode.Typing.Instance), new BrowseEffect.Paste(text)),
            BrowseMode.EditingField edit => Next(state.WithMode(edit with { Buffer = edit.Buffer + OneLine(text) })),
            BrowseMode.EnteringUrl url => Next(state.WithMode(url with { Buffer = url.Buffer + OneLine(text) })),
            _ => Next(state),
        };

    private static string OneLine(string text) => text.ReplaceLineEndings(" ").Replace('\t', ' ');

    private static BrowseTransition Browse(BrowseState state, BrowseKey key, int height)
    {
        if (key is BrowseKey.Text { Value: 'v' })
        {
            return state.View == BrowseView.Picture
                ? Next(state.WithView(BrowseView.Outline))
                : Scroll(state.WithView(BrowseView.Picture), new PictureScroll.ToRow(state.Cursor));
        }

        return state.View == BrowseView.Picture && BrowsePicture(state, key, height) is { } transition
            ? transition
            : BrowseOutline(state, key, height);
    }

    /// <summary>Returns null for keys that mean the same in both views.</summary>
    private static BrowseTransition? BrowsePicture(BrowseState state, BrowseKey key, int height) =>
        key switch
        {
            BrowseKey.Named { Key: NamedKey.Down } or BrowseKey.Text { Value: 'j' } =>
                Scroll(state, new PictureScroll.Lines(1)),
            BrowseKey.Named { Key: NamedKey.Up } or BrowseKey.Text { Value: 'k' } =>
                Scroll(state, new PictureScroll.Lines(-1)),
            BrowseKey.Named { Key: NamedKey.PageDown } or BrowseKey.Text { Value: ' ' } =>
                Scroll(state, new PictureScroll.Pages(1)),
            BrowseKey.Named { Key: NamedKey.PageUp } => Scroll(state, new PictureScroll.Pages(-1)),
            BrowseKey.Named { Key: NamedKey.Home } or BrowseKey.Text { Value: 'g' } =>
                Scroll(state, new PictureScroll.Top()),
            BrowseKey.Named { Key: NamedKey.End } or BrowseKey.Text { Value: 'G' } =>
                Scroll(state, new PictureScroll.Bottom()),
            BrowseKey.Text { Value: ']' or '[' } or BrowseKey.Named { Key: NamedKey.Tab or NamedKey.ShiftTab } =>
                ScrollToCursor(BrowseOutline(state, key, height).State),
            BrowseKey.Named { Key: NamedKey.Enter } when state.SelectedRow is { Kind: RowKind.Field } =>
                new BrowseTransition(state.WithMode(BrowseMode.Typing.Instance), new BrowseEffect.Focus(state.Cursor)),
            BrowseKey.Text { Value: 'i' } => Next(state.WithMode(BrowseMode.Typing.Instance)),
            BrowseKey.Text { Value: 'y' } => new BrowseTransition(state, new BrowseEffect.Copy()),
            _ => null,
        };

    private static BrowseTransition Scroll(BrowseState state, PictureScroll scroll) =>
        new(state, new BrowseEffect.ScrollPicture(scroll));

    private static BrowseTransition ScrollToCursor(BrowseState state) =>
        Scroll(state, new PictureScroll.ToRow(state.Cursor));

    private static BrowseTransition BrowseOutline(BrowseState state, BrowseKey key, int height)
    {
        var rows = state.Outline.Rows;
        return key switch
        {
            BrowseKey.Named { Key: NamedKey.Down } or BrowseKey.Text { Value: 'j' } =>
                Next(state.WithCursor(state.Cursor + 1, height)),
            BrowseKey.Named { Key: NamedKey.Up } or BrowseKey.Text { Value: 'k' } =>
                Next(state.WithCursor(state.Cursor - 1, height)),
            BrowseKey.Named { Key: NamedKey.PageDown } or BrowseKey.Text { Value: ' ' } =>
                Next(state.WithCursorAndScroll(state.Cursor + height, state.Scroll + height, height)),
            BrowseKey.Named { Key: NamedKey.PageUp } =>
                Next(state.WithCursorAndScroll(state.Cursor - height, state.Scroll - height, height)),
            BrowseKey.Named { Key: NamedKey.Home } or BrowseKey.Text { Value: 'g' } =>
                Next(state.WithCursor(0, height)),
            BrowseKey.Named { Key: NamedKey.End } or BrowseKey.Text { Value: 'G' } =>
                Next(state.WithCursor(rows.Count - 1, height)),
            BrowseKey.Text { Value: ']' } => Jump(state, height, +1, IsHeading),
            BrowseKey.Text { Value: '[' } => Jump(state, height, -1, IsHeading),
            BrowseKey.Named { Key: NamedKey.Tab } => Jump(state, height, +1, IsActionable),
            BrowseKey.Named { Key: NamedKey.ShiftTab } => Jump(state, height, -1, IsActionable),
            BrowseKey.Named { Key: NamedKey.Enter } => Enter(state),
            BrowseKey.Text { Value: 'o' } => Next(state.WithMode(new BrowseMode.EnteringUrl(""))),
            BrowseKey.Text { Value: 'b' } => new BrowseTransition(state, new BrowseEffect.Back()),
            BrowseKey.Text { Value: 'f' } => new BrowseTransition(state, new BrowseEffect.Forward()),
            BrowseKey.Text { Value: 'r' } => new BrowseTransition(state, new BrowseEffect.Reload()),
            BrowseKey.Text { Value: 'q' } => new BrowseTransition(state, new BrowseEffect.Quit()),
            _ => Next(state),
        };
    }

    private static BrowseTransition Next(BrowseState state) => new(state, null);

    private static bool IsHeading(OutlineRow row) => row.Kind is RowKind.Heading;

    private static bool IsActionable(OutlineRow row) => row.IsActionable;

    private static BrowseTransition Jump(BrowseState state, int height, int step, Func<OutlineRow, bool> match)
    {
        var rows = state.Outline.Rows;
        for (var i = state.Cursor + step; i >= 0 && i < rows.Count; i += step)
        {
            if (match(rows[i]))
            {
                return Next(state.WithCursor(i, height));
            }
        }

        return Next(state);
    }

    private static BrowseTransition Enter(BrowseState state)
    {
        if (state.SelectedRow is not { } row)
        {
            return Next(state);
        }

        return row.Kind switch
        {
            RowKind.Link or RowKind.Button or RowKind.Toggle =>
                new BrowseTransition(state, new BrowseEffect.Activate(state.Cursor)),
            RowKind.Field editable => Next(state.WithMode(new BrowseMode.EditingField(state.Cursor, editable.Value))),
            _ => Next(state),
        };
    }

    private static BrowseTransition EditText(
        BrowseState state,
        BrowseKey key,
        string buffer,
        Func<string, BrowseMode> withBuffer,
        Func<string, BrowseEffect?> commit) =>
        key switch
        {
            BrowseKey.Text text => Next(state.WithMode(withBuffer(buffer + text.Value))),
            BrowseKey.Named { Key: NamedKey.Backspace } =>
                Next(state.WithMode(withBuffer(RemoveLastTextElement(buffer)))),
            BrowseKey.Named { Key: NamedKey.Enter } =>
                new BrowseTransition(state.WithMode(BrowseMode.Browsing.Instance), commit(buffer)),
            BrowseKey.Named { Key: NamedKey.Escape } => Next(state.WithMode(BrowseMode.Browsing.Instance)),
            _ => Next(state),
        };

    private static BrowseTransition Type(BrowseState state, BrowseKey key, BrowseMode.Typing typing)
    {
        var typed = state.WithMode(BrowseMode.Typing.Instance);
        switch (key)
        {
            case BrowseKey.Named { Key: NamedKey.Escape }:
                return Next(state.WithMode(BrowseMode.Browsing.Instance));
            case BrowseKey.Text { Value: var high } when char.IsHighSurrogate(high):
                return Next(state.WithMode(new BrowseMode.Typing(high)));
            case BrowseKey.Text { Value: var low } when char.IsLowSurrogate(low) && typing.HighSurrogate is { } high:
                return Press(typed, new string([high, low]), EventModifiers.None);
            case BrowseKey.Text { Value: var half } when char.IsSurrogate(half):
                return Next(typed);
            case BrowseKey.Text text:
                return Press(typed, text.Value.ToString(), EventModifiers.None);
            case BrowseKey.Chord chord:
                return Press(typed, chord.Value.ToString(), chord.Modifiers);
            case BrowseKey.Named { Key: NamedKey.ShiftTab }:
                return Press(typed, "Tab", EventModifiers.Shift);
            case BrowseKey.Named named:
                return Press(typed, KeyValue(named.Key), named.Modifiers);
            default:
                return Next(typed);
        }
    }

    private static BrowseTransition Press(BrowseState state, string key, EventModifiers modifiers) =>
        new(state, new BrowseEffect.PressKey(new PageKey(key, modifiers)));

    /// <summary>The UI Events <c>key</c> value of a key that types no character.</summary>
    private static string KeyValue(NamedKey key) => key switch
    {
        NamedKey.Up => "ArrowUp",
        NamedKey.Down => "ArrowDown",
        NamedKey.Left => "ArrowLeft",
        NamedKey.Right => "ArrowRight",
        NamedKey.PageUp => "PageUp",
        NamedKey.PageDown => "PageDown",
        NamedKey.Home => "Home",
        NamedKey.End => "End",
        NamedKey.Enter => "Enter",
        NamedKey.Backspace => "Backspace",
        NamedKey.Delete => "Delete",
        NamedKey.Tab or NamedKey.ShiftTab => "Tab",
        NamedKey.Escape => "Escape",
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, "Unknown key."),
    };

    private static string RemoveLastTextElement(string text)
    {
        if (text.Length == 0)
        {
            return text;
        }

        var last = 0;
        for (var i = 0; i < text.Length; i += StringInfo.GetNextTextElementLength(text, i))
        {
            last = i;
        }

        return text[..last];
    }
}
