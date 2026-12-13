// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Engine;
using Starling.Rendering.Vello;

var token = CancellationToken.None;
var extent = new ImageExtent(256, 128);
var verify = args is ["--verify"];
using var host = new Compositor(extent);
using var device = new VelloDevice(extent, host.Context) { Transparent = true };
if (verify)
{
    var rejected = false;
    try
    {
        using var invalid = device.ImportTexture(host.WrongSize);
    }
    catch (InvalidOperationException)
    {
        rejected = true;
    }

    Require(rejected, "Accepted a texture with the wrong width.");
}

var options = new RenderOptions(new ViewportSize(extent.Width, extent.Height)) { Rendering = device.Services };
await using var page = new PageSession(new ManualPageClock(), options);
await using var hud = new PageSession(new ManualPageClock(), options);
using var frames = page.CreateTextureOutput(device);
await LoadAsync(page, """
    <body style="margin:0">
    <div style="position:absolute;inset:0;background:#ff663b"></div>
    <script>document.querySelector('div').onclick = function() { this.style.background = '#79c2ff'; };</script>
    """, token);
await LoadAsync(hud, """
    <body style="margin:0">
    <div style="width:64px;height:64px;background:#00ff00"></div>
    <script>document.querySelector('div').onclick = function() { this.style.background = '#ffff00'; };</script>
    """, token);

using var capture = verify ? new RenderedBitmap(extent.Width, extent.Height, new byte[extent.RgbaLength]) : null;
using var first = await frames.AcquireAsync(token);
using var retained = first.Retain();
first.Dispose();
if (verify)
{
    var alias = host.MakeView(retained.View);
    var rejected = false;
    try
    {
        using var invalid = device.ImportTexture(alias);
    }
    catch (InvalidOperationException)
    {
        rejected = true;
    }

    Require(rejected, "Accepted a view of a retained frame.");
}

using var target = device.ImportTexture(host.Overlay);
if (verify)
{
    // The target must retain the overlay without help from the host.
    host.ReleaseTestTextures();
}

using var overlay = hud.CreateTargetOutput(target);
Require(await overlay.PresentIfChangedAsync(token), "First overlay");
Require(!await overlay.PresentIfChangedAsync(token), "Unchanged overlay");
using (var reader = target.Acquire())
{
    await ChangeAsync(hud, token);
    Require(!await overlay.PresentIfChangedAsync(token), "A reader must prevent writes");
    host.Compose(retained.View, reader.View, capture);
    if (capture is not null)
    {
        Require(capture.GetPixel(128, 96) == (255, 102, 59, 255), "First page");
        Require(capture.GetPixel(32, 32) == (0, 255, 0, 255), "First overlay color");
    }
}

Require(await overlay.PresentIfChangedAsync(token), "Retry after releasing the reader");
await ChangeAsync(page, token);
using var next = await frames.AcquireAsync(token);
using var updated = target.Acquire();
host.Compose(next.View, updated.View, capture);
if (capture is not null)
{
    Require(capture.GetPixel(128, 96) == (121, 194, 255, 255), "Updated page");
    Require(capture.GetPixel(32, 32) == (255, 255, 0, 255), "Updated overlay color");

    // Drop the producers. Only the leases and host now protect the sampled resources.
    frames.Dispose();
    overlay.Dispose();
    target.Dispose();
    device.Dispose();
    host.Compose(retained.View, updated.View, capture);
    Require(capture.GetPixel(128, 96) == (255, 102, 59, 255), "Retained page after disposal");
    Require(capture.GetPixel(32, 32) == (255, 255, 0, 255), "Imported texture after disposal");
    using var pixels = await updated.ExportAsync(token);
    Require(pixels.GetPixel(128, 96) == (0, 0, 0, 0), "Transparent overlay after disposal");
    Require(pixels.GetPixel(32, 32) == (255, 255, 0, 255), "Export after disposal");
}

Console.WriteLine(verify ? "Metal: verified composition, import, readers and lifetime" : "Metal: composed two frames");

static async Task LoadAsync(PageSession page, string html, CancellationToken cancellationToken)
{
    var result = await page.NavigateAsync("data:text/html," + Uri.EscapeDataString(html), cancellationToken);
    Require(result.IsOk, "Navigation");
    await page.WhenLoadedAsync(cancellationToken);
}

static async Task ChangeAsync(PageSession page, CancellationToken cancellationToken)
{
    Require((await page.ClickAsync(32, 32, cancellationToken)).IsOk, "Page input");
    await page.AdvanceAsync(cancellationToken);
}

static void Require(bool condition, string operation)
{
    if (!condition)
    {
        throw new InvalidOperationException(operation);
    }
}
