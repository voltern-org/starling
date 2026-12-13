// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Engine;
using Starling.Rendering.Vello;

var token = CancellationToken.None;
var extent = new ImageExtent(640, 480);
var viewport = new ViewportSize(extent.Width, extent.Height);
if (args is ["--cpu"])
{
    await using var cpu = new PageSession(new RenderOptions(viewport) { Rendering = VelloCpu.CreateServices() });
    await LoadAsync(cpu, Pages.Face, token);
    using var bitmap = await cpu.BitmapOutput.AcquireAsync(token);
    using var pixels = await bitmap.ExportAsync(token);
    Require(pixels.GetPixel(4, 4) == (255, 102, 59, 255), "Vello CPU background");
    Console.WriteLine("Vello CPU: rendered the cube page");
    return;
}

using var host = new CubeHost(extent);
using var renderer = new VelloDevice(extent, host.Context) { Transparent = true };
var options = new RenderOptions(viewport) { Rendering = renderer.Services };
await using var page = new PageSession(new ManualPageClock(), options);
await using var hud = new PageSession(new ManualPageClock(), options);
using var faces = page.CreateTextureOutput(renderer);
if (args is ["--verify"])
{
    try
    {
        using var invalid = renderer.ImportTexture(host.Overlay with { Samples = 4 });
        throw new InvalidOperationException("Accepted multisampled image");
    }
    catch (NotSupportedException)
    {
        // Only single-sample storage images are compatible.
    }
}

using var target = renderer.ImportTexture(host.Overlay);
using var overlay = hud.CreateTargetOutput(target);
await LoadAsync(page, Pages.Face, token);
await LoadAsync(hud, Pages.Hud, token);
Require(await overlay.PresentIfChangedAsync(token), "First overlay");
Require(!await overlay.PresentIfChangedAsync(token), "Unchanged overlay");

using var recording = args is ["--record", var path] ? File.Create(path) : null;
var capture = recording is null ? null : new byte[extent.RgbaLength];
var window = args is ["--window"];
if (window)
{
    host.Show();
}

var clock = System.Diagnostics.Stopwatch.StartNew();
for (var i = 0; window || i < 120; i++)
{
    if (window)
    {
        while (true)
        {
            var input = host.Poll(out var x, out var y);
            if (input < 0)
            {
                return;
            }

            if (input == 0)
            {
                break;
            }

            if (input == 2)
            {
                await hud.MoveAsync(x, y, token);
            }
            else
            {
                Require((await hud.ClickAsync(x, y, token)).IsOk, "Overlay input");
                if (x is >= 490 and < 620 && y is >= 18 and < 58)
                {
                    Require((await page.ClickAsync(320, 240, token)).IsOk, "Page input");
                    await page.AdvanceAsync(token);
                }
            }

            await hud.AdvanceAsync(token);
            await overlay.PresentIfChangedAsync(token);
        }
    }
    else if (i == 60)
    {
        using (var old = target.Acquire())
        {
            Require((await hud.ClickAsync(560, 38, token)).IsOk, "Overlay input");
            await hud.AdvanceAsync(token);
            Require(!await overlay.PresentIfChangedAsync(token), "Target still in use");
        }

        Require(await overlay.PresentIfChangedAsync(token), "Updated overlay");
        Require((await page.ClickAsync(320, 240, token)).IsOk, "Page input");
        await page.AdvanceAsync(token);
    }

    using var frame = await faces.AcquireAsync(token);
    using var read = target.Acquire();
    if (args is ["--verify"] && i is 0 or 60)
    {
        using var retained = frame.Retain();
        using var facePixels = await retained.ExportAsync(token);
        using var hudPixels = await read.ExportAsync(token);
        Require(facePixels.GetPixel(4, 4) == (i == 0 ? (255, 102, 59, 255) : (121, 194, 255, 255)), "Page export");
        Require(hudPixels.GetPixel(4, 4) == (0, 0, 0, 0), "Transparent overlay");
        Require(hudPixels.GetPixel(500, 25) == facePixels.GetPixel(4, 4), "Overlay export");
    }

    var turns = window ? (float)clock.Elapsed.TotalSeconds / 4 : i / 120f;
    host.Draw(frame.View, read.View, 0.42f + turns * MathF.Tau, capture);
    if (recording is not null)
    {
        await recording.WriteAsync(capture.AsMemory(), token);
    }
}

Console.WriteLine("Vulkan: sampled 120 cube frames and reused the host overlay after input");

static async Task LoadAsync(PageSession page, string html, CancellationToken cancellationToken)
{
    var loaded = await page.NavigateAsync("data:text/html," + Uri.EscapeDataString(html), cancellationToken);
    Require(loaded.IsOk, "Navigation");
    await page.WhenLoadedAsync(cancellationToken);
}

static void Require(bool condition, string operation)
{
    if (!condition)
    {
        throw new InvalidOperationException(operation);
    }
}
