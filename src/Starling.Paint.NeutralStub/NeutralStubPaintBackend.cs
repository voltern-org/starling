// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Paint.NeutralStub;

/// <summary>
/// Fills solid rectangles from the display list into a raw RGBA bitmap
/// without a drawing library.
/// </summary>
internal sealed class NeutralStubPaintBackend : IPaintBackend
{
    public string Name => "neutral-stub";

    public RenderedBitmap Render(PaintList list, Rect viewport, float scale = 1f)
    {
        ArgumentNullException.ThrowIfNull(list);
        int w = Math.Max(1, (int)Math.Ceiling(viewport.Width * scale));
        int h = Math.Max(1, (int)Math.Ceiling(viewport.Height * scale));
        var rgba = new byte[w * h * 4];

        foreach (var item in list.Items)
        {
            if (item is FillRect fill)
            {
                FillSolid(rgba, w, h, fill.Bounds, viewport, scale, fill.Color);
            }
        }

        return new RenderedBitmap(w, h, rgba);
    }

    private static void FillSolid(byte[] rgba, int w, int h, Rect bounds, Rect viewport, float scale, CssColor color)
    {
        var s = color.ToSrgb();
        int x0 = Math.Clamp((int)((bounds.X - viewport.X) * scale), 0, w);
        int y0 = Math.Clamp((int)((bounds.Y - viewport.Y) * scale), 0, h);
        int x1 = Math.Clamp((int)Math.Ceiling((bounds.X - viewport.X + bounds.Width) * scale), 0, w);
        int y1 = Math.Clamp((int)Math.Ceiling((bounds.Y - viewport.Y + bounds.Height) * scale), 0, h);
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int i = (y * w + x) * 4;
                rgba[i] = s.R; rgba[i + 1] = s.G; rgba[i + 2] = s.B; rgba[i + 3] = s.A;
            }
        }
    }

    public void Dispose() { }
}
