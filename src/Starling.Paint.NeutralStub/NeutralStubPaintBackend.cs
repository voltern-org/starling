// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.DisplayList;

namespace Starling.Paint.NeutralStub;

/// <summary>
/// A minimal paint backend written entirely against the renderer-neutral seam —
/// no SixLabors type appears here. It walks the neutral <see cref="DisplayList"/>
/// and fills solid rectangles into a raw RGBA bitmap, proving the display-list
/// contract is consumable without any drawing library.
/// </summary>
internal sealed class NeutralStubPaintBackend : IRenderDevice<BitmapView>
{
    public ValueTask<IFrameLease<BitmapView>> SubmitAsync(RenderPlan plan, IFrameLease<BitmapView>? previous, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();
        plan.Preflight(static pass => pass.Item is null or FillRect { Color.A: 255 }
            && pass.Transform.IsIdentity && pass.Clip is null);

        int w = plan.Extent.Width;
        int h = plan.Extent.Height;
        var rgba = new byte[plan.Extent.RgbaLength];
        rgba.AsSpan().Fill(255);
        foreach (var pass in plan.Passes)
        {
            if (pass.Item is FillRect fill)
            {
                FillSolid(rgba, w, h, fill.Bounds, plan.Viewport, plan.Scale, fill.Color);
            }
        }

        return ValueTask.FromResult(BitmapFrames.Own(new RenderedBitmap(w, h, rgba), plan.Scale));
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
                rgba[i] = s.R;
                rgba[i + 1] = s.G;
                rgba[i + 2] = s.B;
                rgba[i + 3] = s.A;
            }
        }
    }
}
