// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Diagnostics;
using Starling.Common.Image;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using LayoutRect = Starling.Layout.Rect;

namespace Starling.Paint;

internal sealed class BitmapRenderDevice(FontResolver fonts, Func<FontFaceRegistry?, PaintCaches> cachesFor, bool useWebGpu)
    : IRenderDevice<BitmapView>
{
    internal bool Transparent { get; init; }

    public ValueTask<IFrameLease<BitmapView>> SubmitAsync(RenderPlan plan, IFrameLease<BitmapView>? previous,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();
        plan.Preflight(useWebGpu ? static pass => pass.Item is not DrawBackdropFilter : static _ => true);

        ImageSharpBackend backend;
        using (StarlingTelemetry.Span("paint", "raster.backend_init"))
        {
            backend = new ImageSharpBackend(fonts, plan.WebFonts, useWebGpu)
            {
                Caches = cachesFor(plan.WebFonts),
                Transparent = Transparent,
            };
        }

        using (backend)
        {
            if (!useWebGpu && plan.Damage is { } region && previous?.Descriptor is { } descriptor
                && descriptor.Version == plan.DamageBase
                && descriptor.Extent == plan.Extent && descriptor.Scale == plan.Scale
                && BitmapFrames.TryTake(previous, out var target))
            {
                try
                {
                    Repaint(backend, plan, target, region);
                    return ValueTask.FromResult(BitmapFrames.Own(target, plan.Scale));
                }
                catch
                {
                    target.Dispose();
                    throw;
                }
            }

            var bitmap = backend.Render(plan.List, plan.Viewport, plan.Scale);
            return ValueTask.FromResult(BitmapFrames.Own(bitmap, plan.Scale));
        }
    }

    private static void Repaint(ImageSharpBackend backend, RenderPlan plan, RenderedBitmap target, LayoutRect region)
    {
        var viewport = plan.Viewport;
        var scale = plan.Scale;
        var left = (int)Math.Clamp(Math.Floor((region.X - viewport.X) * scale), 0, target.Width);
        var top = (int)Math.Clamp(Math.Floor((region.Y - viewport.Y) * scale), 0, target.Height);
        var right = (int)Math.Clamp(Math.Ceiling((region.X + region.Width - viewport.X) * scale), left, target.Width);
        var bottom = (int)Math.Clamp(Math.Ceiling((region.Y + region.Height - viewport.Y) * scale), top, target.Height);
        if (left < right && top < bottom)
        {
            // Antialiasing depends on the canvas origin and bounds, so restrict only the final copy.
            backend.RenderCpuInto(plan, target.Rgba, left, top, right, bottom);
        }
    }
}
