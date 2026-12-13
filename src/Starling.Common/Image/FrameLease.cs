// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Image;

public sealed record ImageExtent
{
    public ImageExtent(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Width = width;
        Height = height;
    }

    public int Width { get; }
    public int Height { get; }
    public int RgbaLength => checked(Width * Height * 4);
}

public readonly record struct ImageVersion(long SourceId, long Revision)
{
    private static long s_source;

    public static ImageVersion Create() => new(Interlocked.Increment(ref s_source), 1);

    public ImageVersion Next() => new(SourceId, checked(Revision + 1));
}

public sealed record ImageDescriptor(ImageVersion Version, ImageExtent Extent, float Scale)
{
    public ImageExtent Extent { get; } = Extent ?? throw new ArgumentNullException(nameof(Extent));
    public float Scale { get; } = float.IsFinite(Scale) && Scale > 0 ? Scale : throw new ArgumentOutOfRangeException(nameof(Scale));
}

/// <summary>Top-down straight-alpha RGBA8, valid only while its lease is live.</summary>
public readonly record struct BitmapView(int Width, int Height, ReadOnlyMemory<byte> Rgba);

public interface IFrameLease<out TView> : IDisposable
{
    ImageDescriptor Descriptor { get; }
    TView View { get; }
    IFrameLease<TView> Retain();

    /// <summary>Copies this exact version into independent storage. May require a device readback.</summary>
    ValueTask<RenderedBitmap> ExportAsync(CancellationToken cancellationToken);
}

public sealed class FrameLease<TView> : IFrameLease<TView>
{
    private sealed class Storage(TView view, ImageDescriptor descriptor, Action release,
        Func<CancellationToken, ValueTask<RenderedBitmap>> export, RenderedBitmap? owned)
    {
        public readonly Lock Gate = new();
        public readonly TView View = view;
        public readonly ImageDescriptor Descriptor = descriptor;
        public readonly Action Release = release;
        public readonly Func<CancellationToken, ValueTask<RenderedBitmap>> Export = export;
        public readonly RenderedBitmap? Owned = owned;
        public int Readers = 1;
    }

    private Storage? _storage;

    private FrameLease(Storage storage) => _storage = storage;

    private Storage Live => Volatile.Read(ref _storage) ?? throw new ObjectDisposedException(nameof(FrameLease<TView>));

    public ImageDescriptor Descriptor => Live.Descriptor;
    public TView View => Live.View;

    /// <summary>The producer must complete writes before publishing. A host must retain a reader until its queue finishes.</summary>
    public static FrameLease<TView> Create(TView view, ImageDescriptor descriptor, Action release,
        Func<CancellationToken, ValueTask<RenderedBitmap>> export)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(export);
        return new(new Storage(view, descriptor, release, export, null));
    }

    internal static FrameLease<TView> Own(TView view, ImageDescriptor descriptor, RenderedBitmap bitmap)
        => new(new Storage(view, descriptor, bitmap.Dispose,
            _ => ValueTask.FromResult(new RenderedBitmap(bitmap.Width, bitmap.Height, bitmap.Rgba.ToArray())), bitmap));

    public IFrameLease<TView> Retain()
    {
        var storage = Live;
        lock (storage.Gate)
        {
            ObjectDisposedException.ThrowIf(_storage is null, this);
            storage.Readers++;
            return new FrameLease<TView>(storage);
        }
    }

    public async ValueTask<RenderedBitmap> ExportAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var reader = (FrameLease<TView>)Retain();
        return await reader.Live.Export(cancellationToken).ConfigureAwait(false);
    }

    internal RenderedBitmap? Take()
    {
        var storage = Live;
        lock (storage.Gate)
        {
            if (_storage is null || storage.Readers != 1 || storage.Owned is null)
            {
                return null;
            }

            _storage = null;
            return storage.Owned;
        }
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _storage) is not { } storage)
        {
            return;
        }

        lock (storage.Gate)
        {
            if (_storage is null)
            {
                return;
            }

            _storage = null;
            if (--storage.Readers != 0)
            {
                return;
            }
        }

        storage.Release();
    }
}

public static class BitmapFrames
{
    /// <summary>Transfers exclusive ownership of the packed buffer to the lease.</summary>
    public static IFrameLease<BitmapView> Own(RenderedBitmap bitmap, float scale)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var extent = new ImageExtent(bitmap.Width, bitmap.Height);
        return FrameLease<BitmapView>.Own(new BitmapView(bitmap.Width, bitmap.Height, bitmap.Rgba),
            new ImageDescriptor(ImageVersion.Create(), extent, scale), bitmap);
    }

    /// <summary>Consumes the only remaining reader. Imported and shared images cannot be taken.</summary>
    public static bool TryTake(IFrameLease<BitmapView> lease, out RenderedBitmap bitmap)
    {
        bitmap = (lease as FrameLease<BitmapView>)?.Take()!;
        return bitmap is not null;
    }
}
