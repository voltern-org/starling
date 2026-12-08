// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Goo;
using Starling.Common.Image;
using Starling.Engine;
using EventModifiers = Starling.Dom.Events.EventModifiers;
using ImageSource = Goo.ImageSource;

namespace Starling.Samples.GooBrowser;

/// <summary>The browser window: a toolbar over the page. Opens <paramref name="startUrl"/> when it is not null.</summary>
internal sealed class Browser(string? startUrl) : Cell
{
    // CSS pixels per wheel unit, as desktop browsers scroll one notch.
    private const double PixelsPerWheelUnit = 100;

    private readonly BrowserHost _host = new();
    private readonly ElementHandle _page = new();
    private readonly State<ImageSource?> _frame = new(null);
    private readonly State<double> _frameScale = new(1);
    private readonly State<string> _address = new(startUrl ?? "");
    private readonly State<string> _error = new("");
    private readonly State<bool> _loading = new(false);
    private readonly State<bool> _hasPage = new(false);
    private readonly State<bool> _canGoBack = new(false);
    private readonly State<bool> _canGoForward = new(false);
    private bool _pressed;

    protected override void Mounted()
    {
        _host.StateChanged += (_, state) => Show(state);
        _host.StatusChanged += (_, status) => Show(status);
        _host.Rendered += (_, frame) => Present(frame);
        _page.MetricsChanged += metrics => _ = _host.ResizeAsync(metrics.ContentBox.Width, metrics.ContentBox.Height);
        Host.MetricsChanged += _ => ReportScale();

        ReportScale();
        _ = _host.ResizeAsync(_page.ContentBox.Width, _page.ContentBox.Height);
        if (startUrl is not null)
        {
            Navigate(startUrl);
        }
    }

    private void ReportScale() => _ = _host.SetScaleAsync(Host.PixelScale);

    protected override void Unmounting()
    {
        _ = _host.DisposeAsync().AsTask();
        _frame.Value?.Dispose();
    }

    public override Blob Build() => new Column
    {
        Width = Length.Percent(100),
        Height = Length.Percent(100),
        BackgroundColor = Theme.Bg,
        Children = [Toolbar(), .. ErrorStrip(), Page()],
    };

    private Row Toolbar() => new()
    {
        BasedOn = Theme.Toolbar,
        Children =
        [
            ToolbarButton("Back", "←", !_canGoBack.Value, () => _ = _host.BackAsync()),
            ToolbarButton("Forward", "→", !_canGoForward.Value, () => _ = _host.ForwardAsync()),
            _loading.Value
                ? ToolbarButton("Stop", "✕", false, _host.Stop)
                : ToolbarButton("Reload", "↻", !_hasPage.Value, () => _ = _host.ReloadAsync()),
            new TextEntry
            {
                BasedOn = Theme.Address,
                FocusStyle = Theme.AddressFocus,
                AccessibilityName = "Address",
                AutoFocus = startUrl is null,
                Value = _address.Value,
                OnSubmit = Navigate,
            },
        ],
    };

    private static Button ToolbarButton(string name, string glyph, bool disabled, Action click) => new()
    {
        BasedOn = Theme.Button,
        HoverStyle = Theme.ButtonHover,
        ActiveStyle = Theme.ButtonPress,
        DisabledStyle = Theme.ButtonDisabled,
        AccessibilityName = name,
        Disabled = disabled,
        OnClick = click,
        Children = [new Text { Content = glyph }],
    };

    private Blob[] ErrorStrip() => _error.Value.Length == 0
        ? []
        : [new Text { BasedOn = Theme.Error, Content = _error.Value }];

    private Container Page()
    {
        var page = new Container
        {
            Handle = _page,
            AccessibilityName = "Page",
            FlexGrow = 1,
            MinHeight = 0,
            Overflow = Overflow.Hidden,
            BackgroundColor = Color.White,
            Focusable = true,
            HitTestSelf = true,
            OnPointerDown = OnPointerDown,
            OnPointerUp = OnPointerUp,
            OnPointerCancel = _ => CancelPress(),
            OnPointerMove = e => _host.Send(new BrowserInput.Move(e.Position.X, e.Position.Y)),
            OnWheel = OnWheel,
            OnKeyDown = OnKeyDown,
            OnTextInput = OnTextInput,
        };
        if (_frame.Value is { } frame)
        {
            // Out of flow, so a frame of the old size cannot change the size the next frame is rendered at.
            // Drawn at its CSS size, each frame pixel lands on one device pixel.
            page.Add(new Image
            {
                Position = PositionType.Absolute,
                Left = 0,
                Top = 0,
                Source = frame,
                PixelsPerUnit = _frameScale.Value,
                Fit = ImageFit.None,
            });
        }
        return page;
    }

    private void Navigate(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var url = ToUrl(text.Trim());
        _address.Value = url;
        _page.Focus();
        _ = _host.NavigateAsync(url);
    }

    // Text without a scheme is taken as an https address. Absolute file paths become file URLs.
    private static string ToUrl(string text)
    {
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.IsFile))
        {
            return uri.IsFile ? uri.AbsoluteUri : text;
        }

        return "https://" + text;
    }

    private void Show(PageState state)
    {
        _canGoBack.Value = state.CanGoBack;
        _canGoForward.Value = state.CanGoForward;
        _hasPage.Value = true;
        if (!_loading.Value)
        {
            _address.Value = state.Url ?? "";
        }

        Host.Title = string.IsNullOrWhiteSpace(state.Title) ? state.Url ?? "" : state.Title.Trim();
    }

    private void Show(LoadStatus status)
    {
        _loading.Value = status is LoadStatus.Loading;
        _error.Value = status is LoadStatus.Failed failed ? failed.Message : "";
    }

    private void Present(RenderedBitmap frame)
    {
        var previous = _frame.Value;
        _frame.Value = ImageSource.Transfer(frame.Width, frame.Height, Premultiplied(frame.Rgba), static () => { });
        _frameScale.Value = (double)frame.Width / Math.Max(1, (int)Math.Floor(_page.ContentBox.Width));
        previous?.Dispose();
    }

    // Goo takes premultiplied pixels and owns the buffer it is given. The host still compares frame.Rgba
    // with the next frame, so Goo gets a copy.
    private static byte[] Premultiplied(byte[] rgba)
    {
        var pixels = GC.AllocateUninitializedArray<byte>(rgba.Length);
        rgba.CopyTo(pixels, 0);
        for (var i = 3; i < pixels.Length; i += 4)
        {
            var alpha = pixels[i];
            if (alpha == 255)
            {
                continue;
            }

            pixels[i - 3] = (byte)((pixels[i - 3] * alpha + 127) / 255);
            pixels[i - 2] = (byte)((pixels[i - 2] * alpha + 127) / 255);
            pixels[i - 1] = (byte)((pixels[i - 1] * alpha + 127) / 255);
        }

        return pixels;
    }

    private void OnPointerDown(PointerEvent e)
    {
        if (_pressed || e.Button != PointerButton.Primary)
        {
            return;
        }

        _pressed = true;
        e.Capture();
        _page.Focus();
        _host.Send(new BrowserInput.Press(e.Position.X, e.Position.Y, Modifiers(e.Modifiers)));
    }

    private void OnPointerUp(PointerEvent e)
    {
        if (!_pressed || e.Button != PointerButton.Primary)
        {
            return;
        }

        _pressed = false;
        e.ReleaseCapture();
        _host.Send(new BrowserInput.Release(e.Position.X, e.Position.Y, Modifiers(e.Modifiers)));
    }

    private void CancelPress()
    {
        if (_pressed)
        {
            _pressed = false;
            _host.Send(new BrowserInput.Cancel());
        }
    }

    // Goo reports a wheel delta as positive when content should move down or right. A page scrolls the other way.
    private void OnWheel(WheelEvent e)
    {
        e.PreventDefault();
        if (e.Delta.X != 0 || e.Delta.Y != 0)
        {
            _host.Send(new BrowserInput.Scroll(e.Position.X, e.Position.Y,
                -e.Delta.X * PixelsPerWheelUnit, -e.Delta.Y * PixelsPerWheelUnit));
        }
    }

    private void OnKeyDown(KeyEvent e)
    {
        var named = e.Key switch
        {
            Key.Enter or Key.KeypadEnter => "Enter",
            Key.Backspace => "Backspace",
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
        if (named is null || e.Modifiers.Super)
        {
            return;
        }

        // Tab would otherwise move Goo's focus out of the page.
        e.PreventDefault();
        SendKey(named, e.Modifiers);
    }

    // Printable keys arrive here so that shift and the keyboard layout have already produced the real character.
    private void OnTextInput(string text)
    {
        var characters = StringInfo.GetTextElementEnumerator(text);
        while (characters.MoveNext())
        {
            SendKey(characters.GetTextElement(), Host.Modifiers);
        }
    }

    private void SendKey(string key, KeyModifiers held) =>
        _host.Send(new BrowserInput.Key(key, held.Shift, held.Ctrl, held.Alt));

    private static EventModifiers Modifiers(KeyModifiers keys) =>
        (keys.Shift ? EventModifiers.Shift : 0)
        | (keys.Ctrl ? EventModifiers.Control : 0)
        | (keys.Alt ? EventModifiers.Alt : 0)
        | (keys.Super ? EventModifiers.Meta : 0);
}
