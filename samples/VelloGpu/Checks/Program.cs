// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Engine;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Paint;
using Starling.Paint.DisplayList;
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
    await CheckCoverageAsync(renderer, CancellationToken.None);
    await CheckQueuedAsync(renderer, CancellationToken.None);
    return;
}

using var window = new Window(extent);
using var device = new VelloDevice(extent);
device.AttachSurface(window.Display, window.Handle);
// Keep disposal on the thread that created the window.
Window.WaitFor(CheckAsync(CancellationToken.None));

async Task CheckAsync(CancellationToken token)
{
    var renderer = args.Contains("--queued", StringComparer.Ordinal) ? device.CreateQueuedRenderer() : device;
    var options = new RenderOptions(new ViewportSize(extent.Width, extent.Height)) { Rendering = renderer.Services };
    await using var page = new PageSession(new ManualPageClock(), options);
    using var output = page.CreateOutput(renderer, device.PresentAsync);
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

static async Task CheckQueuedAsync(VelloDevice device, CancellationToken token)
{
    var queued = device.CreateQueuedRenderer();
    using var first = await SubmitAsync(0, token);
    for (byte red = 1; red < 16; red++)
    {
        using var intermediate = await SubmitAsync(red, token);
    }

    using var last = await SubmitAsync(255, token);
    device.WaitForCompletion();
    using var old = await first.ExportAsync(token);
    using var current = await last.ExportAsync(token);
    Require(old.GetPixel(0, 0) == (0, 0, 255, 255));
    Require(current.GetPixel(0, 0) == (255, 0, 255, 255));
    Console.WriteLine("PASS: queued slot reuse preserves the retained frame");

    async ValueTask<IFrameLease<VelloTexture>> SubmitAsync(byte red, CancellationToken cancellationToken)
    {
        var bounds = new Rect(0, 0, 31, 19);
        var list = new DisplayList();
        list.Add(new FillRect(bounds, new CssColor(red, 0, 255), FillRectPixelAlignment.Preserve));
        using var plan = RenderPlan.Create(list, bounds, 1, null, null, null);
        return await queued.SubmitAsync(plan, null, cancellationToken);
    }
}

static async Task CheckCoverageAsync(VelloDevice renderer, CancellationToken token)
{
    var reference = new Painter().CreateBitmapDevice();
    var text = new DrawText
    {
        Text = "OH", X = 2, BaselineY = 16, FontSize = 18, Color = new CssColor(36, 128, 201),
        Font = FontSpec.Default with { Families = ["Geist Mono"] },
    };
    var moved = text with { X = 6, BaselineY = 15, Color = new CssColor(227, 90, 12, 190) };
    await CompareAsync("initial coverage", [text], token);
    await CompareAsync("recolored translucent glyphs", [moved], token);
    await CompareAsync("fractional glyph offset", [moved with { X = 6.5, Color = text.Color }], token);
    await CompareAsync("overlapping glyphs", [text, moved], token);
    await CompareAsync("one changed run", [text, moved with { X = 6.5 }], token);
    await CompareAsync("reordered glyphs", [moved, text], token);

    async Task CompareAsync(string name, DrawText[] runs, CancellationToken cancellationToken)
    {
        var list = new DisplayList();
        foreach (var run in runs)
        {
            list.Add(run);
        }

        using var plan = RenderPlan.Create(list, new Rect(0, 0, 31, 19), 1, null, null, null);
        using var cpu = await reference.SubmitAsync(plan, null, cancellationToken);
        using var frame = await renderer.SubmitAsync(plan, null, cancellationToken);
        using var pixels = await frame.ExportAsync(cancellationToken);
        var worst = pixels.Rgba.Zip(cpu.View.Rgba.ToArray(), (a, b) => Math.Abs(a - b)).Max();
        if (worst > 48)
        {
            throw new InvalidOperationException($"{name}: maximum channel difference {worst} exceeds 48");
        }

        Console.WriteLine($"PASS: {name}, max channel difference {worst}");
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
        if (OperatingSystem.IsWindows())
        {
            const uint visiblePopup = 0x90000000;
            Display = GetModuleHandleW(0);
            Handle = CreateWindowExW(0, "STATIC", "Vello", visiblePopup, 0, 0, extent.Width, extent.Height, 0, 0, Display, 0);
            if (Handle == 0)
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            }

            return;
        }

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

    public static void WaitFor(Task check)
    {
        // Win32 presentation can send synchronous messages to the window owner.
        if (OperatingSystem.IsWindows())
        {
            while (!check.IsCompleted)
            {
                while (PeekMessageW(out var message, 0, 0, 0, 1) != 0)
                {
                    DispatchMessageW(in message);
                }

                Thread.Sleep(1);
            }
        }

        check.GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            DestroyWindow(Handle);
        }
        else if (OperatingSystem.IsMacOS())
        {
            CloseLayer();
        }
        else
        {
            XCloseDisplay(Display);
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 48)]
    private struct Message;

    [LibraryImport("kernel32")]
    private static partial nint GetModuleHandleW(nint name);

    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateWindowExW(uint extendedStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [LibraryImport("user32")]
    private static partial int PeekMessageW(out Message message, nint window, uint min, uint max, uint remove);

    [LibraryImport("user32")]
    private static partial nint DispatchMessageW(in Message message);

    [LibraryImport("user32")]
    private static partial int DestroyWindow(nint window);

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
