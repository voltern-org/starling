// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Goo;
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
    private ImageSource? _frame;
    private double _frameScale = 1;
    private string _address = startUrl ?? "";
    private string? _shownUrl;
    private string _error = "";
    private bool _loading;
    private bool _hasPage;
    private bool _canGoBack;
    private bool _canGoForward;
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
        _frame?.Dispose();
    }

    protected override Blob Build() => new Column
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
            ToolbarButton("Back", "←", !_canGoBack, () => _ = _host.BackAsync()),
            ToolbarButton("Forward", "→", !_canGoForward, () => _ = _host.ForwardAsync()),
            _loading
                ? ToolbarButton("Stop", "✕", false, _host.Stop)
                : ToolbarButton("Reload", "↻", !_hasPage, () => _ = _host.ReloadAsync()),
            new TextEntry
            {
                BasedOn = Theme.Address,
                FocusStyle = Theme.AddressFocus,
                AccessibilityName = "Address",
                AutoFocus = startUrl is null,
                Value = _address,
                OnChange = (Action<string>)(text => _address = text),
                OnSubmit = (Action<string>)Navigate,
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

    private Blob[] ErrorStrip() => _error.Length == 0
        ? []
        : [new Text { BasedOn = Theme.Error, Content = _error }];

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
            OnPointerDown = (Action<PointerEvent>)OnPointerDown,
            OnPointerUp = (Action<PointerEvent>)OnPointerUp,
            OnPointerCancel = (Action<PointerEvent>)(_ => CancelPress()),
            OnPointerMove = (Action<PointerEvent>)OnPointerMove,
            OnWheel = (Action<WheelEvent>)OnWheel,
            OnKeyDown = OnKeyDown,
            OnTextInput = (Action<string>)OnTextInput,
        };
        if (_frame is { } frame)
        {
            // Out of flow, so a frame of the old size cannot change the size the next frame is rendered at.
            // Drawn at the scale it was painted at, each frame pixel lands on one device pixel.
            page.Add(new Image
            {
                Position = PositionType.Absolute,
                Left = 0,
                Top = 0,
                Source = frame,
                PixelsPerUnit = _frameScale,
                Fit = ContentFit.None,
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
        _address = url;
        _shownUrl = null;
        Rebuild();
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
        Set(ref _canGoBack, state.CanGoBack);
        Set(ref _canGoForward, state.CanGoForward);
        Set(ref _hasPage, true);

        // The host reports state on every tick. Only a new URL may replace text the user is typing.
        var url = state.Url ?? "";
        if (!_loading && url != _shownUrl)
        {
            _shownUrl = url;
            Set(ref _address, url);
        }

        Host.Title = string.IsNullOrWhiteSpace(state.Title) ? state.Url ?? "" : state.Title.Trim();
    }

    private void Show(LoadStatus status)
    {
        Set(ref _loading, status is LoadStatus.Loading);
        Set(ref _error, status is LoadStatus.Failed failed ? failed.Message : "");
    }

    // Goo rebuilds after its own callbacks. Host events must ask, and only when something changed.
    private void Set<T>(ref T field, T value)
    {
        if (!EqualityComparer<T>.Default.Equals(field, value))
        {
            field = value;
            Rebuild();
        }
    }

    private void Present(PageFrame page)
    {
        var frame = page.Bitmap;
        var previous = _frame;
        _frame = ImageSource.Transfer(frame.Width, frame.Height, Premultiplied(frame.Rgba), static () => { });
        _frameScale = page.Scale;
        previous?.Dispose();
        Rebuild();
    }

    // Goo owns the premultiplied buffer. The borrowed frame must stay unchanged.
    private static byte[] Premultiplied(ReadOnlyMemory<byte> rgba)
    {
        var pixels = rgba.ToArray();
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

    private void OnPointerMove(PointerEvent e)
    {
        // The page repaints through frames, so page input changes nothing in this cell.
        SkipRebuild();
        _host.Send(new BrowserInput.Move(e.Position.X, e.Position.Y));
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
        SkipRebuild();
        e.PreventDefault();
        if (e.Delta.X != 0 || e.Delta.Y != 0)
        {
            _host.Send(new BrowserInput.Scroll(e.Position.X, e.Position.Y,
                -e.Delta.X * PixelsPerWheelUnit, -e.Delta.Y * PixelsPerWheelUnit));
        }
    }

    private bool OnKeyDown(KeyEvent e)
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
        if (named is null || e.Modifiers.HasSuper)
        {
            return false;
        }

        // Tab would otherwise move Goo's focus out of the page.
        e.PreventDefault();
        SendKey(named, e.Modifiers);
        return true;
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
        _host.Send(new BrowserInput.Key(key, held.HasShift, held.HasCtrl, held.HasAlt));

    private static EventModifiers Modifiers(KeyModifiers keys) =>
        (keys.HasShift ? EventModifiers.Shift : 0)
        | (keys.HasCtrl ? EventModifiers.Control : 0)
        | (keys.HasAlt ? EventModifiers.Alt : 0)
        | (keys.HasSuper ? EventModifiers.Meta : 0);
}
