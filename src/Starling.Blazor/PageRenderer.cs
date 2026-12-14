// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Engine;

namespace Starling.Blazor;

internal interface IPageRenderer<T> : IAsyncDisposable
{
    Task<T> LoadAsync(string html, int width, int height, CancellationToken cancellationToken);
    Task<T> ClickAsync(double x, double y, CancellationToken cancellationToken);
}

internal sealed class PageRenderer<T>(Func<string?, BitmapView, T> capture) : IPageRenderer<T>
{
    private PageSession? page;

    public async Task<T> LoadAsync(string html, int width, int height, CancellationToken cancellationToken)
    {
        if (page is not null)
        {
            await page.DisposeAsync();
        }

        cancellationToken.ThrowIfCancellationRequested();
        page = new PageSession(new RenderOptions(new ViewportSize(width, height))
        {
            HttpTransport = OperatingSystem.IsBrowser() ? OfflineTransport.Instance : null,
        });
        var load = await page.NavigateAsync("data:text/html;charset=utf-8," + Uri.EscapeDataString(html), cancellationToken);
        if (load.IsErr)
        {
            throw new InvalidOperationException(load.Error.Message);
        }

        await page.WhenLoadedAsync(cancellationToken);
        return await CaptureAsync(page, cancellationToken);
    }

    public async Task<T> ClickAsync(double x, double y, CancellationToken cancellationToken)
    {
        var session = page ?? throw new InvalidOperationException("No page loaded.");
        var result = await session.ClickAsync(x, y, cancellationToken);
        if (result.IsErr)
        {
            throw new InvalidOperationException(result.Error.Message);
        }

        return await CaptureAsync(session, cancellationToken);
    }

    private async Task<T> CaptureAsync(PageSession session, CancellationToken cancellationToken)
    {
        var state = await session.AdvanceAsync(cancellationToken);
        using var lease = await session.BitmapOutput.AcquireAsync(cancellationToken);
        return capture(state.Title, lease.View);
    }

    public ValueTask DisposeAsync() => page?.DisposeAsync() ?? ValueTask.CompletedTask;

    // Browser fetch cannot provide the redirect and cookie controls of the socket transport.
    private sealed class OfflineTransport : HttpMessageHandler
    {
        internal static readonly OfflineTransport Instance = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new HttpRequestException("External requests are unavailable in WebAssembly."));
    }
}
