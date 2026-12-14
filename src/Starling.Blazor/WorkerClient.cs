// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Starling.Common.Image;
using Starling.Paint;

namespace Starling.Blazor;

[SupportedOSPlatform("browser")]
internal sealed partial class WorkerClient : IPageRenderer<StarlingFrame>
{
    private const string Module = "Starling.Blazor.renderer";
    private JSObject? worker;
    private JSObject? pending;

    internal string CanvasId { get; } = $"starling-{Guid.NewGuid():N}";

    public async Task<StarlingFrame> LoadAsync(string html, int width, int height, CancellationToken cancellationToken)
    {
        if (worker is null)
        {
            using var document = JSHost.GlobalThis.GetPropertyAsJSObject("document")!;
            var baseUri = new Uri(document.GetPropertyAsString("baseURI")!);
            var url = new Uri(baseUri, "_content/Starling.Blazor/renderer.js");
            await JSHost.ImportAsync(Module, url.AbsoluteUri, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            worker = Create();
        }

        return await ReceiveAsync(Load(worker, html, width, height), cancellationToken);
    }

    public Task<StarlingFrame> ClickAsync(double x, double y, CancellationToken cancellationToken)
        => ReceiveAsync(Click(worker!, x, y), cancellationToken);

    private async Task<StarlingFrame> ReceiveAsync(Task<JSObject> result, CancellationToken cancellationToken)
    {
        try
        {
            var frame = await result;
            cancellationToken.ThrowIfCancellationRequested();
            pending = frame;
            return new StarlingFrame(frame.GetPropertyAsString("title"), () => Export(frame));
        }
        catch (JSException)
        {
            StopWorker();
            throw;
        }
    }

    private static string Export(JSObject frame)
    {
        if (frame.HasProperty("canvas"))
        {
            return Encode(frame);
        }

        var view = new BitmapView(frame.GetPropertyAsInt32("width"), frame.GetPropertyAsInt32("height"),
            frame.GetPropertyAsByteArray("pixels")!);
        return "data:image/png;base64," + Convert.ToBase64String(view.ToPng());
    }

    internal void Present()
    {
        if (pending is not null)
        {
            Present(CanvasId, pending);
            pending = null;
        }
    }

    private void StopWorker()
    {
        pending = null;
        using var current = worker;
        worker = null;
        if (current is not null)
        {
            Stop(current);
        }
    }

    public ValueTask DisposeAsync()
    {
        StopWorker();
        return ValueTask.CompletedTask;
    }

    [JSImport("create", Module)]
    private static partial JSObject Create();

    [JSImport("load", Module)]
    private static partial Task<JSObject> Load(JSObject client, string html, int width, int height);

    [JSImport("click", Module)]
    private static partial Task<JSObject> Click(JSObject client, double x, double y);

    [JSImport("present", Module)]
    private static partial void Present(string id, JSObject frame);

    [JSImport("encode", Module)]
    private static partial string Encode(JSObject frame);

    [JSImport("stop", Module)]
    private static partial void Stop(JSObject client);
}
