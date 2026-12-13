// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint;
using Starling.Paint.DisplayList;
using Starling.Rendering.Vello;

var bounds = new Rect(0, 0, 31, 19);
var list = new DisplayList();
list.Add(new FillRect(bounds, new CssColor(23, 74, 159), FillRectPixelAlignment.Preserve));
using var plan = RenderPlan.Create(list, bounds, 1, null, null, null);
await CheckAsync("CPU", VelloCpu.CreateServices().CreateBitmapDevice(), CancellationToken.None);
if (args is ["--cpu"])
{
    return;
}

using var device = new VelloDevice(plan.Extent);
await CheckAsync("GPU", device, CancellationToken.None);

async Task CheckAsync<TView>(string name, IRenderDevice<TView> renderer, CancellationToken token)
{
    using var frame = await renderer.SubmitAsync(plan, null, token);
    using var pixels = await frame.ExportAsync(token);
    var color = pixels.GetPixel(30, 18);
    if (color != (23, 74, 159, 255))
    {
        throw new InvalidOperationException($"Vello {name}: unexpected RGBA {color}.");
    }

    Console.WriteLine($"PASS: Vello {name} rendered RGBA {color}");
}
