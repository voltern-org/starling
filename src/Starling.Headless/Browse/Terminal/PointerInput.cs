// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Dom.Events;
using Starling.Engine;

namespace Starling.Headless.Browse.Terminal;

/// <summary>A screen cell, counted from 0 at the top left.</summary>
internal readonly record struct ScreenCell(int Column, int Row);

/// <summary>A mouse report the browser acts on.</summary>
internal abstract record PointerInput
{
    private PointerInput()
    {
    }

    internal sealed record Press(ScreenCell Cell, MouseButton Button, EventModifiers Modifiers) : PointerInput;

    internal sealed record Release(ScreenCell Cell, MouseButton Button, EventModifiers Modifiers) : PointerInput;

    /// <summary>The pointer moved with no button held, or with a button other than the primary one.</summary>
    internal sealed record Move(ScreenCell Cell) : PointerInput;

    /// <summary>The pointer moved with the primary button held.</summary>
    internal sealed record Drag(ScreenCell Cell) : PointerInput;

    /// <summary>Positive scrolls down.</summary>
    internal sealed record Wheel(int Lines) : PointerInput;
}

/// <summary>
/// Splits the console key stream into keys, SGR mouse reports
/// (<c>ESC [ &lt; button ; column ; row M</c>), bracketed pastes
/// (<c>ESC [ 200 ~ text ESC [ 201 ~</c>) and Kitty graphics replies
/// (<c>ESC _ G i=id ; message ESC \</c>). .NET passes an escape sequence it
/// does not know through one character at a time.
/// </summary>
internal sealed class TerminalInputDecoder
{
    private const char Escape = '\u001B';
    private const int MaxSequenceLength = 32;
    private const int MaxReplyLength = 128;
    private const string PasteStart = "200";
    private const string PasteEnd = "\u001B[201~";

    private readonly StringBuilder _sequence = new();
    private readonly StringBuilder _paste = new();
    private State _state;

    private enum State
    {
        Ground = 0,
        Escape,
        Sequence,
        Reply,
        ReplyEscape,
        Paste,
    }

    /// <summary>
    /// Takes one console key and returns the inputs it completes. A report
    /// arrives in one burst, so an Esc with nothing queued behind it is a key
    /// press. Unknown and malformed sequences are dropped, never typed.
    /// </summary>
    public IReadOnlyList<TerminalInput> Feed(ConsoleKeyInfo info, bool moreQueued)
    {
        var c = info.KeyChar;
        switch (_state)
        {
            case State.Paste:
                return FeedPaste(c);
            case State.Escape when c == '[':
                _state = State.Sequence;
                _sequence.Clear();
                return [];
            case State.Escape when c == '_':
                _state = State.Reply;
                _sequence.Clear();
                return [];

            // .NET drops the Esc of a closing ESC \ when nothing is queued behind it.
            case State.Reply when c == '\\':
            case State.ReplyEscape:
                _state = State.Ground;
                return ParseGraphicsReply(_sequence.ToString()) is { } reply ? [reply] : [];
            case State.Reply when c == Escape:
                _state = State.ReplyEscape;
                return [];
            case State.Reply:
                _sequence.Append(c);
                if (_sequence.Length > MaxReplyLength)
                {
                    _state = State.Ground;
                }

                return [];
            case State.Escape:
                _state = State.Ground;
                return [new TerminalInput.Key(new BrowseKey.Named(NamedKey.Escape)), .. Decode(info, moreQueued)];
            case State.Sequence when c == '~' && _sequence.Equals(PasteStart.AsSpan()):
                _state = State.Paste;
                _paste.Clear();
                return [];
            case State.Sequence when c is >= '@' and <= '~':
                _state = State.Ground;
                return ParseSgrMouse(_sequence.ToString(), c) is { } pointer ? [new TerminalInput.Pointer(pointer)] : [];
            case State.Sequence:
                _sequence.Append(c);
                if (_sequence.Length > MaxSequenceLength)
                {
                    _state = State.Ground;
                }

                return [];
            default:
                return Decode(info, moreQueued);
        }
    }

    // Line breaks arrive as CR or CR LF, and the page takes LF.
    private IReadOnlyList<TerminalInput> FeedPaste(char c)
    {
        _paste.Append(c);
        if (c != '~' || _paste.Length < PasteEnd.Length
            || !_paste.ToString(_paste.Length - PasteEnd.Length, PasteEnd.Length).Equals(PasteEnd, StringComparison.Ordinal))
        {
            return [];
        }

        _state = State.Ground;
        var text = _paste.ToString(0, _paste.Length - PasteEnd.Length).ReplaceLineEndings("\n");
        _paste.Clear();
        return text.Length == 0 ? [] : [new TerminalInput.Paste(text)];
    }

    private IReadOnlyList<TerminalInput> Decode(ConsoleKeyInfo info, bool moreQueued)
    {
        if (info.KeyChar == Escape && moreQueued)
        {
            _state = State.Escape;
            return [];
        }

        return KeyDecoder.Decode(info) is { } key ? [new TerminalInput.Key(key)] : [];
    }

    /// <summary>Parses <c>Gi=id;message</c>. Returns null for anything else.</summary>
    internal static TerminalInput.GraphicsReply? ParseGraphicsReply(string reply)
    {
        var split = reply.IndexOf(';', StringComparison.Ordinal);
        if (split < 1 || reply[0] != 'G')
        {
            return null;
        }

        foreach (var key in reply[1..split].Split(','))
        {
            if (key.StartsWith("i=", StringComparison.Ordinal)
                && int.TryParse(key.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var imageId))
            {
                return new TerminalInput.GraphicsReply(imageId, reply.AsSpan(split + 1) is "OK");
            }
        }

        return null;
    }

    /// <summary>Returns null for reports the browser ignores: presses and releases of other buttons, and sideways wheels.</summary>
    internal static PointerInput? ParseSgrMouse(string parameters, char final)
    {
        if (parameters.Length < 2 || parameters[0] != '<' || final is not ('M' or 'm'))
        {
            return null;
        }

        var parts = parameters[1..].Split(';');
        if (parts.Length != 3
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var button)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var column)
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var row)
            || column < 1
            || row < 1)
        {
            return null;
        }

        // The low two bits name the button, 3 for none; 4, 8 and 16 are Shift, Alt and Ctrl.
        const int MotionFlag = 32;
        const int WheelFlag = 64;
        var cell = new ScreenCell(column - 1, row - 1);
        if ((button & WheelFlag) != 0)
        {
            return (button & 3) switch
            {
                0 => new PointerInput.Wheel(-1),
                1 => new PointerInput.Wheel(1),
                _ => null,
            };
        }

        var number = button & 3;
        if ((button & MotionFlag) != 0)
        {
            return number == 0 ? new PointerInput.Drag(cell) : new PointerInput.Move(cell);
        }

        if (number > 1 || button >= 128)
        {
            return null;
        }

        var mouseButton = number == 0 ? MouseButton.Primary : MouseButton.Auxiliary;
        var modifiers = ((button & 4) != 0 ? EventModifiers.Shift : EventModifiers.None)
            | ((button & 8) != 0 ? EventModifiers.Alt : EventModifiers.None)
            | ((button & 16) != 0 ? EventModifiers.Control : EventModifiers.None);
        return final == 'M' ? new PointerInput.Press(cell, mouseButton, modifiers) : new PointerInput.Release(cell, mouseButton, modifiers);
    }
}
