// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Starling.Common.Image;
using Starling.Dom.Events;
using Starling.Engine;
using MouseButton = Starling.Engine.MouseButton;

namespace Starling.Samples.AvaloniaBrowser;

/// <summary>Shows page frames and reports pointer, wheel, key and clipboard input in viewport CSS pixels.</summary>
internal sealed class PageView : Control
{
    // CSS pixels per wheel line, as the Swift host scrolls a wheel that reports lines.
    private const double PixelsPerLine = 40;

    // Copy, cut and paste shortcuts use Command on macOS and Control elsewhere.
    private static readonly KeyModifiers s_command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    private readonly HashSet<MouseButton> _pressed = [];
    private readonly Dictionary<StandardCursorType, Cursor> _cursors = [];
    private WriteableBitmap? _frame;
    private double _frameScale = 1;
    private TopLevel? _topLevel;
    private KeyModifiers _keyModifiers;

    public PageView()
    {
        Focusable = true;
        ClipToBounds = true;
        SizeChanged += (_, e) =>
        {
            var size = new ViewportSize((int)Math.Floor(e.NewSize.Width), (int)Math.Floor(e.NewSize.Height));
            if (size.Width >= 1 && size.Height >= 1)
            {
                Input?.Invoke(new PageInput.Resize(size));
            }
        };
    }

    public event Action<PageInput>? Input;

    /// <summary>Puts text the page copied or cut on the system clipboard.</summary>
    public async Task CopyToClipboardAsync(string text)
    {
        if (_topLevel?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    /// <summary>Shows a frame of <paramref name="scale"/> device pixels per CSS pixel. Null clears the view.</summary>
    public void Present(BitmapView? view, double scale)
    {
        if (view is not { } frame)
        {
            _frame?.Dispose();
            _frame = null;
            InvalidateVisual();
            return;
        }

        var size = new PixelSize(frame.Width, frame.Height);
        if (_frame is null || _frame.PixelSize != size || _frameScale != scale)
        {
            _frame?.Dispose();
            _frame = new WriteableBitmap(size, new Vector(96 * scale, 96 * scale), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        }
        _frameScale = scale;

        using (var buffer = _frame.Lock())
        {
            var row = frame.Width * 4;
            if (!MemoryMarshal.TryGetArray(frame.Rgba, out var pixels))
            {
                pixels = frame.Rgba.ToArray();
            }

            for (var y = 0; y < frame.Height; y++)
            {
                Marshal.Copy(pixels.Array!, pixels.Offset + (y * row), buffer.Address + (y * buffer.RowBytes), row);
            }
        }
        InvalidateVisual();
    }

    public void SetCursor(PageCursor cursor)
    {
        var type = cursor switch
        {
            PageCursor.None => StandardCursorType.None,
            PageCursor.Pointer => StandardCursorType.Hand,
            PageCursor.Text or PageCursor.VerticalText => StandardCursorType.Ibeam,
            PageCursor.Crosshair or PageCursor.Cell => StandardCursorType.Cross,
            PageCursor.Wait => StandardCursorType.Wait,
            PageCursor.Progress => StandardCursorType.AppStarting,
            PageCursor.Help => StandardCursorType.Help,
            PageCursor.Grab => StandardCursorType.Hand,
            PageCursor.Grabbing or PageCursor.Move or PageCursor.AllScroll => StandardCursorType.SizeAll,
            PageCursor.NotAllowed or PageCursor.NoDrop => StandardCursorType.No,
            PageCursor.Copy => StandardCursorType.DragCopy,
            PageCursor.Alias => StandardCursorType.DragLink,
            PageCursor.ColResize or PageCursor.EwResize => StandardCursorType.SizeWestEast,
            PageCursor.RowResize or PageCursor.NsResize => StandardCursorType.SizeNorthSouth,
            PageCursor.NResize => StandardCursorType.TopSide,
            PageCursor.SResize => StandardCursorType.BottomSide,
            PageCursor.WResize => StandardCursorType.LeftSide,
            PageCursor.EResize => StandardCursorType.RightSide,
            PageCursor.NwResize or PageCursor.NwseResize => StandardCursorType.TopLeftCorner,
            PageCursor.SeResize => StandardCursorType.BottomRightCorner,
            PageCursor.NeResize or PageCursor.NeswResize => StandardCursorType.TopRightCorner,
            PageCursor.SwResize => StandardCursorType.BottomLeftCorner,
            _ => StandardCursorType.Arrow,
        };
        if (!_cursors.TryGetValue(type, out var shown))
        {
            shown = new Cursor(type);
            _cursors[type] = shown;
        }
        Cursor = shown;
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Palette.Bg, new Rect(Bounds.Size));
        if (_frame is not { } frame)
        {
            return;
        }

        // A frame covers the view in whole CSS pixels. Drawn at its CSS size, each frame pixel lands on one device
        // pixel. While the view resizes, a frame of the old size stays unscaled at the top left.
        var source = new Rect(0, 0, frame.PixelSize.Width, frame.PixelSize.Height);
        context.DrawImage(frame, source, new Rect(0, 0, source.Width / _frameScale, source.Height / _frameScale));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is { } topLevel)
        {
            topLevel.ScalingChanged += OnScalingChanged;
            Input?.Invoke(new PageInput.DeviceScale(topLevel.RenderScaling));
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _topLevel?.ScalingChanged -= OnScalingChanged;
        _topLevel = null;
    }

    private void OnScalingChanged(object? sender, EventArgs e)
    {
        if (_topLevel is { } topLevel)
        {
            Input?.Invoke(new PageInput.DeviceScale(topLevel.RenderScaling));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (Button(point.Properties.PointerUpdateKind) is not { } button)
        {
            return;
        }

        Focus(NavigationMethod.Pointer);
        // Capture keeps the release, and the moves of a drag, when the pointer leaves the view.
        e.Pointer.Capture(this);
        _pressed.Add(button);
        Input?.Invoke(new PageInput.PointerDown(point.Position.X, point.Position.Y, button, Modifiers(e.KeyModifiers)));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (Button(point.Properties.PointerUpdateKind) is not { } button || !_pressed.Remove(button))
        {
            return;
        }

        Input?.Invoke(new PageInput.PointerUp(point.Position.X, point.Position.Y, button, Modifiers(e.KeyModifiers)));
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        // Capture also ends after the last release, when no button is still down.
        if (_pressed.Count > 0)
        {
            _pressed.Clear();
            Input?.Invoke(new PageInput.PointerCancel());
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var position = e.GetPosition(this);
        Input?.Invoke(new PageInput.PointerMove(position.X, position.Y));
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        // Avalonia deltas say how far the content moves, in lines. DOM deltas say how far the scroll offset moves.
        var position = e.GetPosition(this);
        Input?.Invoke(new PageInput.Scroll(position.X, position.Y, -e.Delta.X * PixelsPerLine, -e.Delta.Y * PixelsPerLine));
        e.Handled = true;
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        _keyModifiers = e.KeyModifiers;
        var modifiers = Modifiers(e.KeyModifiers);
        if (e.KeyModifiers == s_command)
        {
            PageInput? edit = e.Key switch
            {
                Key.C => new PageInput.Copy(),
                Key.X => new PageInput.Cut(),
                Key.A => new PageInput.Key("a", modifiers),
                _ => null,
            };
            if (edit is not null)
            {
                Input?.Invoke(edit);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.V)
            {
                e.Handled = true;
                // Read now, so the page pastes what the clipboard held when the user asked.
                var text = _topLevel?.Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;
                Input?.Invoke(new PageInput.Paste(text));
                return;
            }
        }

        if (Named(e.Key) is { } name)
        {
            Input?.Invoke(new PageInput.Key(name, modifiers));
            e.Handled = true;
            return;
        }

        // With Control or Command held no text arrives, so the key goes to the page by its letter or digit.
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0 && Character(e.Key) is { } character)
        {
            Input?.Invoke(new PageInput.Key(character, modifiers));
            e.Handled = true;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e) => _keyModifiers = e.KeyModifiers;

    // Printable keys arrive here, after Shift and the keyboard layout have produced the real character.
    protected override void OnTextInput(TextInputEventArgs e)
    {
        var text = new string((e.Text ?? "").Where(c => !char.IsControl(c)).ToArray());
        if (text.Length == 0 || (_keyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
        {
            return;
        }

        // The engine inserts no text for a key pressed with Alt held, and Alt composes characters on some layouts.
        var single = text.Length == 1 || (text.Length == 2 && char.IsSurrogatePair(text, 0));
        Input?.Invoke(single && (_keyModifiers & KeyModifiers.Alt) == 0
            ? new PageInput.Key(text, Modifiers(_keyModifiers & KeyModifiers.Shift))
            : new PageInput.Text(text));
        e.Handled = true;
    }

    private static MouseButton? Button(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => MouseButton.Primary,
        PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => MouseButton.Auxiliary,
        PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => MouseButton.Secondary,
        _ => null,
    };

    private static EventModifiers Modifiers(KeyModifiers keys) =>
        ((keys & KeyModifiers.Shift) != 0 ? EventModifiers.Shift : 0)
        | ((keys & KeyModifiers.Control) != 0 ? EventModifiers.Control : 0)
        | ((keys & KeyModifiers.Alt) != 0 ? EventModifiers.Alt : 0)
        | ((keys & KeyModifiers.Meta) != 0 ? EventModifiers.Meta : 0);

    private static string? Named(Key key) => key switch
    {
        Key.Enter => "Enter",
        Key.Back => "Backspace",
        Key.Delete => "Delete",
        Key.Tab => "Tab",
        Key.Escape => "Escape",
        Key.Left => "ArrowLeft",
        Key.Right => "ArrowRight",
        Key.Up => "ArrowUp",
        Key.Down => "ArrowDown",
        Key.Home => "Home",
        Key.End => "End",
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        _ => null,
    };

    private static string? Character(Key key) => key switch
    {
        >= Key.A and <= Key.Z => ((char)('a' + (key - Key.A))).ToString(),
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        _ => null,
    };
}
