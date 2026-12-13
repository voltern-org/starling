// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint;
using Starling.Paint.DisplayList;

#if VELLO
IRenderDevice<BitmapView> device = new VelloBitmapDevice();
#else
IRenderDevice<BitmapView> device = new Painter().CreateBitmapDevice();
#endif

var viewport = new Rect(10, 20, 24, 16);
var clip = new Rect(12, 22, 12, 12);
var background = new CssColor(10, 30, 50);
var red = new CssColor(220, 40, 20);
var green = new CssColor(30, 180, 60);

using var first = await SubmitAsync(red, 2, null);
using var held = first.Retain();
using var next = await SubmitAsync(green, 2, first);
first.Dispose();
using var full = await SubmitAsync(green, 2, null);
if (next.Descriptor.Version == held.Descriptor.Version || !next.View.Rgba.Span.SequenceEqual(full.View.Rgba.Span))
{
    throw new InvalidOperationException("Damaged submission did not produce a new version matching full replay.");
}

CheckFrame(next, 2, green);
using var patched = await SubmitAsync(red, 2, full);
if (!patched.View.Rgba.Span.SequenceEqual(held.View.Rgba.Span))
{
    throw new InvalidOperationException("Damage with an exclusive previous frame differs from full replay.");
}

using var resized = await SubmitAsync(green, 1, next);
CheckFrame(resized, 1, green);
CheckFrame(held, 2, red);
using var export = await held.ExportAsync(CancellationToken.None);
if (export.Width != 48 || export.Height != 32 || !export.Rgba.AsSpan().SequenceEqual(held.View.Rgba.Span))
{
    throw new InvalidOperationException("The retained export differs from its view.");
}

Console.WriteLine($"{device.GetType().Name}: clipped path, damage, scale and retained export passed.");

await Pages.RunAsync(device, args.Single(), CancellationToken.None);

async Task<IFrameLease<BitmapView>> SubmitAsync(CssColor color, float scale, IFrameLease<BitmapView>? previous)
{
    var list = new DisplayList();
    list.Add(new FillRect(viewport, background, FillRectPixelAlignment.Preserve));
    list.Add(new PushClip(clip));
    list.Add(new FillRoundedRect(new Rect(12, 22, 16, 12), CornerRadii.Uniform(6, 6, 6, 6), color));
    list.Add(PopClip.Instance);
    var damageBase = previous?.Descriptor.Scale == scale ? previous.Descriptor.Version : (ImageVersion?)null;
    using var plan = RenderPlan.Create(list, viewport, scale, null, damageBase is null ? null : clip, damageBase);
    // Mutating the builder after planning must not cover the rounded shape.
    list.Add(new FillRect(viewport, background, FillRectPixelAlignment.Preserve));
    return await device.SubmitAsync(plan, previous, CancellationToken.None);
}

void CheckFrame(IFrameLease<BitmapView> frame, int scale, CssColor color)
{
    var view = frame.View;
    var extent = new ImageExtent(24 * scale, 16 * scale);
    if (frame.Descriptor.Extent != extent || frame.Descriptor.Scale != scale ||
        view.Width != extent.Width || view.Height != extent.Height || view.Rgba.Length != extent.RgbaLength)
    {
        throw new InvalidOperationException($"Unexpected geometry at scale {scale}.");
    }

    CheckPixel(10, 8, color);
    CheckPixel(2, 2, background);
    CheckPixel(15, 8, background);

    void CheckPixel(int x, int y, CssColor expected)
    {
        int offset = ((y * scale * view.Width) + (x * scale)) * 4;
        var pixel = view.Rgba.Span.Slice(offset, 4);
        if (!pixel.SequenceEqual([expected.R, expected.G, expected.B, expected.A]))
        {
            throw new InvalidOperationException($"({x}, {y}) at {scale}x: expected {expected}, got {Convert.ToHexString(pixel)}.");
        }
    }
}
