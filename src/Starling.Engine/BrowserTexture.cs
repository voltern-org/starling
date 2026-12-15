// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Paint;

namespace Starling.Engine;

public sealed record BrowserTextureOptions
{
    /// <summary>Leave uncovered pixels transparent instead of white. CSS backgrounds still paint.</summary>
    public bool Transparent { get; init; }
}

public sealed partial class PageSession
{
    internal IFrameOutput<BrowserGpuFrame> CreateGpuBrowserOutput(bool transparent)
    {
        var fallback = transparent ? _layout.Renderer.CreateTransparentBitmapDevice() : _layout.Services.CreateBitmapDevice();
        return CreateOutput(new BrowserGpuCompiler(transparent, fallback), static (_, _) => ValueTask.FromResult(true));
    }
}

/// <summary>Owns a page and its texture. Update and dispose on the framework's graphics thread.</summary>
public abstract class BrowserTexture<TTexture> : IAsyncDisposable where TTexture : class
{
    private ImageExtent _extent;
    private IBrowserGpuHost<TTexture>? _host;
    private readonly Func<TTexture, ValueTask> _release;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ImageVersion? _presented;
    private volatile bool _disposed;

    private BrowserTexture(int width, int height, TTexture texture, Func<TTexture, ValueTask> release)
    {
        _extent = new ImageExtent(width, height);
        Texture = texture;
        _release = release;
        Page = new PageSession(new RenderOptions(new ViewportSize(width, height)));
    }

    /// <summary>Transfers ownership of the initialized host on success. The host must provide a matching target.</summary>
    public static BrowserTexture<TTexture> CreateGpu(int width, int height, BrowserTextureOptions? options,
        IBrowserGpuHost<TTexture> host)
    {
        ArgumentNullException.ThrowIfNull(host);
        BrowserGpuCompiler.CheckSize(width, height);
        return new Output<BrowserGpuFrame>(width, height, host.Texture, _ => host.DisposeAsync(),
            page => page.CreateGpuBrowserOutput(options?.Transparent == true),
            (_, frame) => host.SubmitAsync(frame))
        { _host = host };
    }

    /// <summary>For framework adapters. Ownership transfers on success. Clear with the first fill, then blend in order. Finish reading commands before returning.</summary>
    public static BrowserTexture<TTexture> CreateGpu(int width, int height, BrowserTextureOptions? options,
        TTexture texture, Func<TTexture, ReadOnlyMemory<BrowserFill>, ValueTask> draw, Func<TTexture, ValueTask> release)
    {
        ArgumentNullException.ThrowIfNull(texture);
        ArgumentNullException.ThrowIfNull(draw);
        ArgumentNullException.ThrowIfNull(release);
        return new Output<ReadOnlyMemory<BrowserFill>>(width, height, texture, release,
            page => page.CreateOutput(new BrowserFillDevice(options?.Transparent == true), static (_, _) => ValueTask.FromResult(true)), draw);
    }

    /// <summary>For framework adapters. Takes ownership of the texture. Upload must consume the borrowed straight RGBA8 bytes before returning.</summary>
    public static BrowserTexture<TTexture> CreateBitmap(int width, int height, BrowserTextureOptions? options,
        TTexture texture, Action<TTexture, ReadOnlyMemory<byte>> upload, Action<TTexture> release)
    {
        ArgumentNullException.ThrowIfNull(texture);
        ArgumentNullException.ThrowIfNull(release);
        try
        {
            ArgumentNullException.ThrowIfNull(upload);
            return new Output<BitmapView>(width, height, texture, target =>
            {
                release(target);
                return ValueTask.CompletedTask;
            }, page => page.CreateBrowserOutput(options?.Transparent == true), (target, view) =>
            {
                upload(target, view.Rgba);
                return ValueTask.CompletedTask;
            });
        }
        catch
        {
            release(texture);
            throw;
        }
    }

    public PageSession Page { get; }

    /// <summary>Draw after the first successful update. Do not dispose the texture separately.</summary>
    public TTexture Texture { get; private set; }

    /// <summary>Replace GPU resources without navigating. Detach the old texture and finish prior draws first.</summary>
    public Task ResetAsync(CancellationToken cancellationToken = default) => ResizeAsync(_extent.Width, _extent.Height, cancellationToken);

    /// <summary>Replace the GPU texture and change the viewport. Read Texture again after the next successful update.</summary>
    public async Task ResizeAsync(int width, int height, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var host = _host ?? throw new NotSupportedException("This texture has a fixed size.");
        BrowserGpuCompiler.CheckSize(width, height);
        if (!_gate.Wait(0, cancellationToken))
        {
            throw new InvalidOperationException("Finish the pending browser texture operation before resetting.");
        }

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            host.VerifyAccess();
            _presented = null;
            try
            {
                await host.ResetAsync(width, height);
            }
            finally
            {
                // A host can install the replacement and then fail to retire the old generation.
                if (!ReferenceEquals(Texture, host.Texture))
                {
                    Texture = host.Texture;
                    _extent = new ImageExtent(width, height);
                    var resize = Page.ResizeAsync(new ViewportSize(width, height), CancellationToken.None);
                    if (SynchronizationContext.Current == null)
                    {
                        resize.GetAwaiter().GetResult();
                    }
                    else
                    {
                        await resize;
                    }
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Wait for the page load to settle. Throws if the engine rejects navigation.</summary>
    public async Task NavigateAsync(string url, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var result = await Page.NavigateAsync(url, cancellationToken).ConfigureAwait(false);
        if (result.IsErr)
        {
            throw new InvalidOperationException(result.Error.Message);
        }

        await Page.WhenLoadedAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Advance the page. Returns false before navigation, during another update or for an unchanged frame.</summary>
    public async Task<bool> UpdateAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_gate.Wait(0, cancellationToken))
        {
            return false;
        }

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _host?.VerifyAccess();
            if (_host?.IsLost == true)
            {
                _presented = null;
                throw new RenderDeviceLostException();
            }

            return await PresentAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private protected abstract Task<bool> PresentAsync(CancellationToken token);
    private protected abstract void DisposeOutput();

    private sealed class Output<TView> : BrowserTexture<TTexture>
    {
        private readonly IFrameOutput<TView> _output;
        private readonly Func<TTexture, TView, ValueTask> _draw;

        public Output(int width, int height, TTexture texture, Func<TTexture, ValueTask> release,
            Func<PageSession, IFrameOutput<TView>> create, Func<TTexture, TView, ValueTask> draw)
            : base(width, height, texture, release)
        {
            _output = create(Page);
            _draw = draw;
        }

        private protected override async Task<bool> PresentAsync(CancellationToken token)
        {
            // A game loop without a synchronization context cannot resume on its graphics thread.
            var pending = NextFrameAsync(token);
            using var frame = SynchronizationContext.Current is null ? pending.GetAwaiter().GetResult() : await pending;
            if (frame is null || frame.Descriptor.Version == _presented)
            {
                return false;
            }

            if (frame.Descriptor.Extent != _extent)
            {
                throw new InvalidOperationException("Create a new browser texture to change the pixel dimensions.");
            }

            token.ThrowIfCancellationRequested();
            await _draw(Texture, frame.View).ConfigureAwait(false);
            _presented = frame.Descriptor.Version;
            return true;
        }

        private async Task<IFrameLease<TView>?> NextFrameAsync(CancellationToken token)
        {
            if (_presented is null && (await Page.GetStateAsync(token).ConfigureAwait(false)).Url is null)
            {
                return null;
            }

            await Page.AdvanceAsync(token).ConfigureAwait(false);
            return await _output.AcquireAsync(token).ConfigureAwait(false);
        }

        private protected override void DisposeOutput() => _output.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            if (_disposed)
            {
                return;
            }

            _host?.VerifyAccess();
            try
            {
                await _release(Texture).ConfigureAwait(false);
                _disposed = true;
            }
            finally
            {
                // Legacy callbacks check access inside release and can reject disposal.
                if (_disposed || _host != null)
                {
                    _disposed = true;
                    DisposeOutput();
                    await Page.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
