// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Starling.Common.Image;

namespace Starling.Blazor;

[SupportedOSPlatform("browser")]
internal static partial class WorkerRenderer
{
    // Each dedicated worker loads its own .NET runtime and owns one view.
    private static readonly PageRenderer<JSObject> Renderer = new(Capture);

    private static unsafe JSObject Capture(string? title, BitmapView view)
    {
        // The synchronous import must finish reading the heap before the lease ends.
        fixed (byte* pixels = view.Rgba.Span)
        {
            return CreateFrame(title, view.Width, view.Height, (nint)pixels);
        }
    }

    [JSImport("createFrame", "starling")]
    private static partial JSObject CreateFrame(string? title, int width, int height, nint address);

    [JSExport]
    internal static Task<JSObject> Load(string html, int width, int height)
        => Renderer.LoadAsync(html, width, height, CancellationToken.None);

    [JSExport]
    internal static Task<JSObject> Click(double x, double y)
        => Renderer.ClickAsync(x, y, CancellationToken.None);
}
