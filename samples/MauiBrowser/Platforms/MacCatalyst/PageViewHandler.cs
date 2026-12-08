// SPDX-License-Identifier: Apache-2.0
using CoreGraphics;
using Foundation;
using Microsoft.Maui.Handlers;
using Starling.Common.Image;
using Starling.Dom.Events;
using UIKit;

namespace Starling.Samples.MauiBrowser;

internal sealed class PageViewHandler() : ViewHandler<PageView, PageSurface>(Mapper, Commands)
{
    private static readonly PropertyMapper<PageView, PageViewHandler> Mapper = new(ViewMapper);

    private static readonly CommandMapper<PageView, PageViewHandler> Commands = new(ViewCommandMapper)
    {
        [nameof(PageView.Present)] = (handler, _, frame) =>
        {
            if (frame is RenderedBitmap bitmap)
            {
                handler.PlatformView.Present(bitmap);
            }
        },
    };

    protected override PageSurface CreatePlatformView() => new();

    protected override void ConnectHandler(PageSurface platformView)
    {
        base.ConnectHandler(platformView);
        platformView.Input = input => VirtualView?.Raise(input);
        platformView.ScaleChanged = scale => VirtualView?.RaiseScale(scale);
    }

    protected override void DisconnectHandler(PageSurface platformView)
    {
        platformView.Input = null;
        platformView.ScaleChanged = null;
        base.DisconnectHandler(platformView);
    }
}

/// <summary>A layer-backed view that shows the latest frame and turns UIKit input into page input.</summary>
internal sealed class PageSurface : UIView
{
    private CGPoint _pointer;
    private UITouch? _pressedTouch;
    private readonly CGColorSpace _srgb = CGColorSpace.CreateSrgb() ?? throw new InvalidOperationException("sRGB is unavailable.");

    public Action<BrowserInput>? Input { get; set; }

    public Action<double>? ScaleChanged { get; set; }

    public PageSurface()
    {
        // A frame is as large as the view in whole CSS pixels. Stretching it over a leftover fraction would blur it.
        ContentMode = UIViewContentMode.TopLeft;

        AddGestureRecognizer(new UIHoverGestureRecognizer(h =>
        {
            if (_pressedTouch is null)
            {
                _pointer = h.LocationInView(this);
                Input?.Invoke(new BrowserInput.Move(_pointer.X, _pointer.Y));
            }
        }));

        // No touches: the recognizer fires only for trackpad and wheel scrolling, not for drags.
        var scroll = new UIPanGestureRecognizer(OnScroll)
        {
            AllowedScrollTypesMask = UIScrollTypeMask.All,
            MaximumNumberOfTouches = 0,
        };
        AddGestureRecognizer(scroll);
    }

    public override bool CanBecomeFirstResponder => true;

    // UIKit sends the entire touch sequence to the view where it began, including a release outside it.
    public override void TouchesBegan(NSSet touches, UIEvent? evt)
    {
        if (_pressedTouch is null && touches.AnyObject is UITouch touch &&
            (touch.Type != UITouchType.IndirectPointer || evt?.ButtonMask.HasFlag(UIEventButtonMask.Primary) == true))
        {
            _pressedTouch = touch;
            BecomeFirstResponder();
            _pointer = touch.LocationInView(this);
            Input?.Invoke(new BrowserInput.Press(_pointer.X, _pointer.Y, Modifiers(evt)));
        }
    }

    public override void TouchesMoved(NSSet touches, UIEvent? evt)
    {
        if (_pressedTouch is { } touch && touches.Contains(touch))
        {
            _pointer = touch.LocationInView(this);
            Input?.Invoke(new BrowserInput.Move(_pointer.X, _pointer.Y));
        }
    }

    public override void TouchesEnded(NSSet touches, UIEvent? evt)
    {
        if (_pressedTouch is { } touch && touches.Contains(touch))
        {
            _pressedTouch = null;
            _pointer = touch.LocationInView(this);
            Input?.Invoke(new BrowserInput.Release(_pointer.X, _pointer.Y, Modifiers(evt)));
        }
    }

    public override void TouchesCancelled(NSSet touches, UIEvent? evt)
    {
        if (_pressedTouch is { } touch && touches.Contains(touch))
        {
            _pressedTouch = null;
            Input?.Invoke(new BrowserInput.Cancel());
        }
    }

    private static EventModifiers Modifiers(UIEvent? evt)
    {
        var flags = evt?.ModifierFlags ?? 0;
        return (flags.HasFlag(UIKeyModifierFlags.Shift) ? EventModifiers.Shift : 0)
             | (flags.HasFlag(UIKeyModifierFlags.Control) ? EventModifiers.Control : 0)
             | (flags.HasFlag(UIKeyModifierFlags.Alternate) ? EventModifiers.Alt : 0)
             | (flags.HasFlag(UIKeyModifierFlags.Command) ? EventModifiers.Meta : 0);
    }

    public override void MovedToWindow()
    {
        base.MovedToWindow();
        ReportScale();
    }

    public override void TraitCollectionDidChange(UITraitCollection? previousTraitCollection)
    {
        base.TraitCollectionDidChange(previousTraitCollection);
        ReportScale();
    }

    private void ReportScale()
    {
        if (Window is null)
        {
            return;
        }
        var scale = TraitCollection.DisplayScale;
        // The layer maps one frame pixel to one device pixel only at the frame's scale.
        ContentScaleFactor = scale;
        ScaleChanged?.Invoke(scale);
    }

    public void Present(RenderedBitmap frame)
    {
        using var provider = new CGDataProvider(frame.Rgba);
        using var image = new CGImage(frame.Width, frame.Height, 8, 32, frame.Width * 4, _srgb,
            CGBitmapFlags.Last, provider, null, false, CGColorRenderingIntent.Default);
        Layer.Contents = image;
    }

    private void OnScroll(UIPanGestureRecognizer pan)
    {
        if (pan.State is not (UIGestureRecognizerState.Began or UIGestureRecognizerState.Changed))
        {
            return;
        }
        // The pan's own location moves with its translation. Hit-test where the pointer is.
        var at = _pointer;
        var moved = pan.TranslationInView(this);
        pan.SetTranslation(CGPoint.Empty, this);
        if (moved.X != 0 || moved.Y != 0)
        {
            Input?.Invoke(new BrowserInput.Scroll(at.X, at.Y, -moved.X, -moved.Y));
        }
    }

    public override void PressesBegan(NSSet<UIPress> presses, UIPressesEvent evt)
    {
        var handled = false;
        foreach (var press in presses)
        {
            if (press.Key is { } key && ToDomKey(key) is { } value)
            {
                var flags = key.ModifierFlags;
                Input?.Invoke(new BrowserInput.Key(value,
                    flags.HasFlag(UIKeyModifierFlags.Shift),
                    flags.HasFlag(UIKeyModifierFlags.Control),
                    flags.HasFlag(UIKeyModifierFlags.Alternate)));
                handled = true;
            }
        }
        if (!handled)
        {
            base.PressesBegan(presses, evt);
        }
    }

    // Command shortcuts return null so the app menu still receives them.
    private static string? ToDomKey(UIKey key)
    {
        if (key.ModifierFlags.HasFlag(UIKeyModifierFlags.Command))
        {
            return null;
        }
        var named = key.KeyCode switch
        {
            UIKeyboardHidUsage.KeyboardReturnOrEnter or UIKeyboardHidUsage.KeypadEnter => "Enter",
            UIKeyboardHidUsage.KeyboardDeleteOrBackspace => "Backspace",
            UIKeyboardHidUsage.KeyboardDeleteForward => "Delete",
            UIKeyboardHidUsage.KeyboardTab => "Tab",
            UIKeyboardHidUsage.KeyboardEscape => "Escape",
            UIKeyboardHidUsage.KeyboardLeftArrow => "ArrowLeft",
            UIKeyboardHidUsage.KeyboardRightArrow => "ArrowRight",
            UIKeyboardHidUsage.KeyboardUpArrow => "ArrowUp",
            UIKeyboardHidUsage.KeyboardDownArrow => "ArrowDown",
            UIKeyboardHidUsage.KeyboardHome => "Home",
            UIKeyboardHidUsage.KeyboardEnd => "End",
            UIKeyboardHidUsage.KeyboardPageUp => "PageUp",
            UIKeyboardHidUsage.KeyboardPageDown => "PageDown",
            _ => null,
        };
        if (named is not null)
        {
            return named;
        }
        var text = key.Characters;
        return text.Length == 1 && !char.IsControl(text[0]) ? text : null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _srgb.Dispose();
        }
        base.Dispose(disposing);
    }
}
