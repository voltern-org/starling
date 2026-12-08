// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;

namespace Starling.Samples.MauiBrowser;

/// <summary>Shows rendered page frames and reports pointer, scroll and key input in CSS pixels.</summary>
internal sealed class PageView : View
{
    public event EventHandler<PageInput>? Input;

    /// <summary>Raised with the device pixels per CSS pixel of the display that shows the view.</summary>
    public event EventHandler<double>? ScaleChanged;

    public void Present(RenderedBitmap frame) => Handler?.Invoke(nameof(Present), frame);

    internal void Raise(PageInput input) => Input?.Invoke(this, input);

    internal void RaiseScale(double scale) => ScaleChanged?.Invoke(this, scale);
}

/// <summary>One user input on the page surface. Coordinates are in CSS pixels from the viewport origin.</summary>
internal abstract record PageInput
{
    public sealed record Click(double X, double Y) : PageInput;

    public sealed record Move(double X, double Y) : PageInput;

    public sealed record Scroll(double X, double Y, double DeltaX, double DeltaY) : PageInput;

    /// <summary>A key press. <see cref="Value"/> is a DOM key value, such as "a", "Enter" or "ArrowLeft".</summary>
    public sealed record Key(string Value, bool Shift, bool Ctrl, bool Alt) : PageInput;
}
