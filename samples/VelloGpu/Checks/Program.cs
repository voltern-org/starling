// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Common.Image;
using Starling.Engine;
using Starling.Rendering.Vello;
using TextureHost;

if (args.Contains("--benchmark", StringComparer.Ordinal))
{
    await FrameBenchmark.RunAsync(CancellationToken.None);
    return;
}

var extent = new ImageExtent(31, 19);
if (args.Contains("--compare", StringComparer.Ordinal))
{
    using var renderer = new VelloDevice(extent);
    await PixelChecks.RunAsync(async (plan, _, _, token) =>
    {
        using var lease = await renderer.SubmitAsync(plan, null, token);
        using var pixels = await lease.ExportAsync(token);
        return pixels.Rgba.ToArray();
    }, CancellationToken.None);
    return;
}

using var window = new Window(extent);
using var device = new VelloDevice(extent);
device.AttachSurface(window.Display, window.Handle);
// AppKit owns the window on the process main thread.
CheckAsync(CancellationToken.None).GetAwaiter().GetResult();

async Task CheckAsync(CancellationToken token)
{
    await using var page = new PageSession(new ManualPageClock(), new RenderOptions(new ViewportSize(extent.Width, extent.Height)));
    using var output = page.CreateOutput(device, device.PresentAsync);
    var html = """
    <style>body{margin:0;background:#174a9f}iframe{border:0;display:block;width:20px;height:10px;filter:invert(100%)}
    aside{position:absolute;left:0;top:0;width:5px;height:10px;backdrop-filter:invert(100%)}</style>
    <iframe srcdoc="<body style='margin:0'><svg width='10' height='10' style='display:block;mask-image:linear-gradient(black,black)'><rect width='10' height='10' fill='red'/></svg><canvas style='position:absolute;top:0;left:10px' width='10' height='10'></canvas><script>const ctx=document.querySelector('canvas').getContext('2d');ctx.fillStyle='blue';ctx.fillRect(0,0,10,10)</script>"></iframe>
    <aside></aside>
    """;
    Require((await page.NavigateAsync("data:text/html," + Uri.EscapeDataString(html), token)).IsOk);
    await page.WhenLoadedAsync(token);
    Require(await output.PresentIfChangedAsync(token));
    Require(!await output.PresentIfChangedAsync(token));

    using var first = await output.AcquireAsync(token);
    Require((await page.NavigateAsync("data:text/html,%3Cbody%20style='background:lime'%3E", token)).IsOk);
    await page.WhenLoadedAsync(token);
    using var second = await output.AcquireAsync(token);
    Require(first.Descriptor.Version != second.Descriptor.Version);
    for (var i = 0; i < 30; i++)
    {
        Require(await device.PresentAsync(i % 2 == 0 ? second : first, token));
    }

    Console.WriteLine("PASS: two retained versions, 31 presentations");
    device.Dispose();
    if (args.Contains("--export", StringComparer.Ordinal))
    {
        using var old = await first.ExportAsync(token);
        using var current = await second.ExportAsync(token);
        Require(old.GetPixel(2, 4) == (255, 0, 0, 255));
        Require(old.GetPixel(7, 4) == (0, 255, 255, 255));
        Require(old.GetPixel(15, 4) == (255, 255, 0, 255));
        Require(old.GetPixel(30, 18) == (23, 74, 159, 255));
        Require(current.GetPixel(30, 18) == (0, 255, 0, 255));
        Console.WriteLine("PASS: exported nested SVG, mask, canvas, filters and replacement after device disposal");
    }
}

static void Require(bool condition)
{
    if (!condition)
    {
        throw new InvalidOperationException("Vello GPU check failed.");
    }
}

internal sealed partial class Window : IDisposable
{
    public nint Display { get; }
    public nint Handle { get; }

    public Window(ImageExtent extent)
    {
        if (OperatingSystem.IsMacOS())
        {
            Handle = OpenLayer(extent.Width, extent.Height);
            return;
        }

        Display = XOpenDisplay(0);
        if (Display == 0)
        {
            throw new InvalidOperationException("Run with an X display or xvfb-run.");
        }

        Handle = XCreateSimpleWindow(Display, XDefaultRootWindow(Display), 0, 0, extent.Width, extent.Height, 0, 0, 0);
        XMapWindow(Display, Handle);
        XSync(Display, 0);
    }

    public void Dispose()
    {
        if (OperatingSystem.IsMacOS())
        {
            CloseLayer();
        }
        else
        {
            XCloseDisplay(Display);
        }
    }

    [LibraryImport("checkwindow")]
    private static partial nint OpenLayer(int width, int height);

    [LibraryImport("checkwindow")]
    private static partial void CloseLayer();

    [LibraryImport("libX11.so.6")]
    private static partial nint XOpenDisplay(nint name);

    [LibraryImport("libX11.so.6")]
    private static partial nint XDefaultRootWindow(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial nint XCreateSimpleWindow(nint display, nint parent, int x, int y, int width, int height, int border, nint foreground, nint background);

    [LibraryImport("libX11.so.6")]
    private static partial int XMapWindow(nint display, nint window);

    [LibraryImport("libX11.so.6")]
    private static partial int XSync(nint display, int discard);

    [LibraryImport("libX11.so.6")]
    private static partial int XCloseDisplay(nint display);
}
