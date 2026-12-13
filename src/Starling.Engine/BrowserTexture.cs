// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;

namespace Starling.Engine;

public sealed record BrowserTextureOptions
{
    /// <summary>Leave uncovered pixels transparent instead of white. CSS backgrounds still paint.</summary>
    public bool Transparent { get; init; }
}

/// <summary>Owns a page and one fixed-size texture. Update and dispose on the framework's graphics thread.</summary>
public sealed class BrowserTexture<TTexture> : IAsyncDisposable where TTexture : class
{
    private readonly ImageExtent _extent;
    private readonly IFrameOutput<BitmapView> _output;
    private readonly Action<TTexture, ReadOnlyMemory<byte>> _upload;
    private readonly Action<TTexture> _release;
    private readonly Lock _gate = new();
    private ImageVersion? _uploaded;
    private int _updating;
    private volatile bool _disposed;

    private BrowserTexture(int width, int height, BrowserTextureOptions? options, TTexture texture,
        Action<TTexture, ReadOnlyMemory<byte>> upload, Action<TTexture> release)
    {
        _extent = new ImageExtent(width, height);
        Texture = texture;
        _upload = upload;
        _release = release;
        Page = new PageSession(new RenderOptions(new ViewportSize(width, height)));
        _output = Page.CreateBrowserOutput(options?.Transparent == true);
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
            return new(width, height, options, texture, upload, release);
        }
        catch
        {
            release(texture);
            throw;
        }
    }

    public PageSession Page { get; }

    /// <summary>Draw after the first successful update. Do not dispose the texture separately.</summary>
    public TTexture Texture { get; }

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

    /// <summary>Advance the page and upload a new frame. Returns false before navigation, during another update or for an unchanged frame.</summary>
    public async Task<bool> UpdateAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _updating, 1) != 0)
        {
            return false;
        }

        try
        {
            // A game loop without a synchronization context cannot resume on its graphics thread.
            var pending = NextFrameAsync(cancellationToken);
            using var frame = SynchronizationContext.Current is null ? pending.GetAwaiter().GetResult() : await pending;
            if (frame is null || frame.Descriptor.Version == _uploaded)
            {
                return false;
            }

            if (frame.Descriptor.Extent != _extent)
            {
                throw new InvalidOperationException("Create a new browser texture to change the pixel dimensions.");
            }

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                _upload(Texture, frame.View.Rgba);
                _uploaded = frame.Descriptor.Version;
            }

            return true;
        }
        finally
        {
            Volatile.Write(ref _updating, 0);
        }
    }

    private async Task<IFrameLease<BitmapView>?> NextFrameAsync(CancellationToken token)
    {
        if (_uploaded is null && (await Page.GetStateAsync(token).ConfigureAwait(false)).Url is null)
        {
            return null;
        }

        await Page.AdvanceAsync(token).ConfigureAwait(false);
        return await _output.AcquireAsync(token).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _release(Texture);
            _disposed = true;
            _output.Dispose();
        }

        await Page.DisposeAsync().ConfigureAwait(false);
    }
}
