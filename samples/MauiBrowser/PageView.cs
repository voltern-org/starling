// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;

namespace Starling.Samples.MauiBrowser;

/// <summary>Shows rendered page frames and reports pointer, scroll and key input in CSS pixels.</summary>
internal sealed class PageView : View
{
    public event EventHandler<BrowserInput>? Input;

    /// <summary>Raised with the device pixels per CSS pixel of the display that shows the view.</summary>
    public event EventHandler<double>? ScaleChanged;

    public bool Present(RenderedBitmap frame)
    {
        if (Handler is not { } handler)
        {
            return false;
        }

        handler.Invoke(nameof(Present), frame);
        return true;
    }

    internal void Raise(BrowserInput input) => Input?.Invoke(this, input);

    internal void RaiseScale(double scale) => ScaleChanged?.Invoke(this, scale);
}
