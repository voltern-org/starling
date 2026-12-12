// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;

namespace Starling.Headless.Browse.Terminal;

internal enum NamedKey
{
    // Zero is the key that does the least: nothing while browsing, and a cancel while typing.
    Escape = 0,
    Up,
    Down,
    PageUp,
    PageDown,
    Home,
    End,
    Enter,
    Backspace,
    Tab,
    ShiftTab,
    Left,
    Right,
    Delete,
}

/// <summary>
/// A decoded key press. Printable keys stay raw text because their meaning
/// depends on the mode: <c>j</c> moves in the outline but is typed in a field.
/// </summary>
internal abstract record BrowseKey
{
    private BrowseKey()
    {
    }

    /// <summary>One UTF-16 unit; a surrogate pair arrives as two keys.</summary>
    internal sealed record Text(char Value) : BrowseKey;

    /// <summary><see cref="Modifiers"/> holds Shift, Alt and Control; Shift+Tab is <see cref="NamedKey.ShiftTab"/>.</summary>
    internal sealed record Named(NamedKey Key) : BrowseKey
    {
        public EventModifiers Modifiers { get; init; }
    }

    /// <summary>A character typed with Control or Alt held, which names a command rather than text.
    /// <paramref name="Value"/> is lowercase for a letter.</summary>
    internal sealed record Chord(char Value, EventModifiers Modifiers) : BrowseKey;
}

internal static class KeyDecoder
{
    /// <summary>Returns null for keys the browser does not use.</summary>
    internal static BrowseKey? Decode(ConsoleKeyInfo info)
    {
        var modifiers = Modifiers(info.Modifiers);
        var named = info.Key switch
        {
            ConsoleKey.UpArrow => NamedKey.Up,
            ConsoleKey.DownArrow => NamedKey.Down,
            ConsoleKey.LeftArrow => NamedKey.Left,
            ConsoleKey.RightArrow => NamedKey.Right,
            ConsoleKey.PageUp => NamedKey.PageUp,
            ConsoleKey.PageDown => NamedKey.PageDown,
            ConsoleKey.Home => NamedKey.Home,
            ConsoleKey.End => NamedKey.End,
            ConsoleKey.Enter => NamedKey.Enter,
            ConsoleKey.Escape => NamedKey.Escape,
            ConsoleKey.Backspace => NamedKey.Backspace,
            ConsoleKey.Delete => NamedKey.Delete,
            ConsoleKey.Tab when (modifiers & EventModifiers.Shift) != 0 => NamedKey.ShiftTab,
            ConsoleKey.Tab => NamedKey.Tab,
            _ => (NamedKey?)null,
        };
        if (named is { } key)
        {
            return new BrowseKey.Named(key) { Modifiers = key == NamedKey.ShiftTab ? modifiers & ~EventModifiers.Shift : modifiers };
        }

        switch (info.KeyChar)
        {
            case '\r' or '\n':
                return new BrowseKey.Named(NamedKey.Enter);
            case '\b' or '\u007F':
                return new BrowseKey.Named(NamedKey.Backspace);
            case '\t':
                return new BrowseKey.Named(NamedKey.Tab);
            case '\u001B':
                return new BrowseKey.Named(NamedKey.Escape);
        }

        // A terminal sends Control with a letter as the control character that letter names.
        if ((modifiers & EventModifiers.Control) != 0 && info.Key is >= ConsoleKey.A and <= ConsoleKey.Z)
        {
            return new BrowseKey.Chord((char)('a' + (info.Key - ConsoleKey.A)), modifiers & ~EventModifiers.Shift);
        }

        if (char.IsControl(info.KeyChar))
        {
            return null;
        }

        return (modifiers & EventModifiers.Alt) != 0
            ? new BrowseKey.Chord(char.ToLowerInvariant(info.KeyChar), modifiers & ~EventModifiers.Shift)
            : new BrowseKey.Text(info.KeyChar);
    }

    private static EventModifiers Modifiers(ConsoleModifiers modifiers) =>
        ((modifiers & ConsoleModifiers.Shift) != 0 ? EventModifiers.Shift : EventModifiers.None)
        | ((modifiers & ConsoleModifiers.Alt) != 0 ? EventModifiers.Alt : EventModifiers.None)
        | ((modifiers & ConsoleModifiers.Control) != 0 ? EventModifiers.Control : EventModifiers.None);
}
