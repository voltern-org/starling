// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Image;

/// <summary>
/// A resolution-independent image, such as an SVG document. It keeps its
/// source, not pixels, and rasterizes at the device size it is drawn at.
/// </summary>
/// <remarks>
/// Each image keeps its few most recently used rasters, so a repeated frame
/// or a scroll reuses them, and a new size or device scale draws a new one.
/// A cached raster has three kinds of holder. A <see cref="Borrow"/> reads
/// it for the length of one draw; the <see cref="BorrowedRaster"/> cannot
/// outlive the call that took it, and the image counts the borrows. A
/// <see cref="Rasterize"/> or <see cref="PixelsAtConcreteSize"/> caller gets
/// a <see cref="DecodedImage"/> it may keep, such as a canvas pattern or an
/// <c>ImageBitmap</c>, whose pixels never change after. The page's pixel
/// budget holds a charge keyed by the raster and never reads its pixels. A
/// change that redraws part of the image therefore redraws a cached raster
/// in place unless a caller keeps it or a draw is reading it.
/// </remarks>
public abstract class VectorImage : ImageSource
{
    private readonly PixelBudget? _budget;

    /// <summary>An image whose cached rasters <paramref name="budget"/>
    /// charges, each until it leaves the cache; null for an image no page owns.</summary>
    protected VectorImage(PixelBudget? budget)
    {
        _budget = budget;
    }

    /// <summary>The largest raster, in pixels. A larger request draws at a
    /// reduced size with the same aspect, which the caller scales up.</summary>
    public const long MaxRasterPixels = 16L * 1024 * 1024;

    private const int MaxRasterAxis = 16384;
    private const int CachedRasters = 4;

    private readonly Lock _gate = new();
    private readonly LinkedList<CachedRaster> _rasters = new();

    /// <summary>
    /// A raster of this image to read during one draw. Dispose it when the
    /// draw ends; until then a change to the image leaves its pixels alone.
    /// </summary>
    public readonly ref struct BorrowedRaster
    {
        private readonly VectorImage? _owner;
        private readonly CachedRaster? _entry;

        internal BorrowedRaster(VectorImage? owner, CachedRaster? entry, DecodedImage image)
        {
            _owner = owner;
            _entry = entry;
            Image = image;
        }

        /// <summary>The raster; read it only before <see cref="Dispose"/>.</summary>
        public DecodedImage Image { get; }

        public void Dispose() => _owner?.Return(_entry!);
    }

    // The raster at the concrete size outlives the recent ones, so every
    // holder of it, such as a pixel budget charge, sees the same pixels.
    private (RasterKey Key, DecodedImage Raster)? _concrete;

    /// <inheritdoc/>
    public override DecodedImage PixelsAtConcreteSize(double defaultWidth, double defaultHeight)
    {
        var (width, height) = ConcreteSize(defaultWidth, defaultHeight);
        var raster = Rasterize(Math.Max(1, (int)Math.Ceiling(width)), Math.Max(1, (int)Math.Ceiling(height)), 1f);
        lock (_gate)
        {
            _concrete = (new RasterKey(raster.Width, raster.Height, 1f), raster);
        }

        return raster;
    }

    /// <summary>
    /// The image drawn at <paramref name="width"/> x <paramref name="height"/>
    /// device pixels, its viewport spanning the whole raster.
    /// <paramref name="scale"/> is the device pixels per CSS pixel, which maps
    /// user units when the image has no coordinate system of its own. The
    /// caller must not dispose the result.
    /// </summary>
    public DecodedImage Rasterize(int width, int height, float scale)
    {
        var (entry, raster) = Raster(width, height, scale);
        if (entry is not null)
        {
            lock (_gate)
            {
                entry.Kept = true;
            }
        }

        return raster;
    }

    /// <summary>
    /// The raster <see cref="Rasterize"/> returns, to read during one draw
    /// and dispose. The caller must not keep its image past the borrow.
    /// </summary>
    public BorrowedRaster Borrow(int width, int height, float scale)
    {
        var (entry, raster) = Raster(width, height, scale);
        if (entry is null)
        {
            return new BorrowedRaster(null, null, raster);
        }

        lock (_gate)
        {
            if (entry.Cached)
            {
                entry.Readers++;
                return new BorrowedRaster(this, entry, raster);
            }
        }

        return new BorrowedRaster(null, null, raster);
    }

    private void Return(CachedRaster entry)
    {
        lock (_gate)
        {
            entry.Readers--;
        }
    }

    /// <summary>Returns the device dimensions and scale after applying the per-image pixel and axis limits.</summary>
    public static (int Width, int Height, float Scale) LimitRaster(int width, int height, float scale)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!(scale > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(scale));
        }

        var reduce = Math.Min(1d, Math.Min(Math.Sqrt(MaxRasterPixels / ((double)width * height)), MaxRasterAxis / (double)Math.Max(width, height)));
        if (reduce < 1)
        {
            width = Math.Max(1, (int)(width * reduce));
            height = Math.Max(1, (int)(height * reduce));
            scale = (float)(scale * reduce);
        }

        return (width, height, scale);
    }

    // The cached raster, with its entry; a null entry for one not kept.
    private (CachedRaster? Entry, DecodedImage Raster) Raster(int width, int height, float scale)
    {
        (width, height, scale) = LimitRaster(width, height, scale);
        var key = new RasterKey(width, height, scale);
        lock (_gate)
        {
            if (_concrete is { } concrete && concrete.Key == key)
            {
                // Callers keep the concrete raster, so a change always copies it.
                return (null, concrete.Raster);
            }

            for (var node = _rasters.First; node is not null; node = node.Next)
            {
                if (node.Value.Key == key)
                {
                    _rasters.Remove(node);
                    _rasters.AddFirst(node);
                    return (node.Value, node.Value.Raster);
                }
            }
        }

        var pixels = new byte[checked(width * height * 4)];
        Render(pixels, width, height, scale);
        var raster = DecodedImage.FromBuffer(width, height, pixels);
        var lease = Charge(raster);
        if (_budget is not null && lease is null)
        {
            // The budget has no room even without this image's other rasters:
            // the raster serves this draw only and is not kept.
            return (null, raster);
        }

        var entry = new CachedRaster(key, raster, pixels, lease);
        lock (_gate)
        {
            _rasters.AddFirst(entry);
            while (_rasters.Count > CachedRasters)
            {
                Evict(_rasters.Last!.Value);
                _rasters.RemoveLast();
            }
        }

        return (entry, raster);
    }

    private static void Evict(CachedRaster entry)
    {
        entry.Lease?.Release();
        entry.Cached = false;
    }

    /// <summary>Drops every cached raster and its budget charge, for an
    /// image whose content changed.</summary>
    protected void DropRasters()
    {
        lock (_gate)
        {
            foreach (var cached in _rasters)
            {
                Evict(cached);
            }

            _rasters.Clear();
            _concrete = null;
        }
    }

    /// <summary>
    /// Brings each cached raster up to date with a change to part of the
    /// image through <see cref="RenderChange"/>. A raster no caller keeps and
    /// no draw reads is redrawn in place; one a caller keeps is redrawn into a
    /// copy, which replaces it in the cache; one a draw is reading, or that
    /// cannot be redrawn in part, is dropped.
    /// </summary>
    protected void RepaintRasters()
    {
        List<CachedRaster> copies = [];
        (RasterKey Key, DecodedImage Raster)? concrete;
        lock (_gate)
        {
            concrete = _concrete;
            _concrete = null;
            for (var node = _rasters.First; node is not null;)
            {
                var next = node.Next;
                var entry = node.Value;
                var keep = !entry.Kept && entry.Readers == 0
                    && RenderChange(entry.Pixels, entry.Key.Width, entry.Key.Height, entry.Key.Scale);
                if (!keep)
                {
                    _rasters.Remove(node);
                    Evict(entry);
                    if (entry.Kept && entry.Readers == 0)
                    {
                        copies.Add(entry);
                    }
                }

                node = next;
            }
        }

        foreach (var entry in copies)
        {
            var pixels = entry.Raster.Pixels.ToArray();
            if (!RenderChange(pixels, entry.Key.Width, entry.Key.Height, entry.Key.Scale))
            {
                continue;
            }

            var raster = DecodedImage.FromBuffer(entry.Key.Width, entry.Key.Height, pixels);
            var lease = Charge(raster);
            if (_budget is not null && lease is null)
            {
                continue;
            }

            lock (_gate)
            {
                _rasters.AddLast(new CachedRaster(entry.Key, raster, pixels, lease));
            }
        }

        if (concrete is { } c && Repaint(c.Key, c.Raster) is { } repainted)
        {
            lock (_gate)
            {
                _concrete = (c.Key, repainted);
            }
        }
    }

    private DecodedImage? Repaint(RasterKey key, DecodedImage old)
    {
        var pixels = old.Pixels.ToArray();
        return RenderChange(pixels, key.Width, key.Height, key.Scale) ? DecodedImage.FromBuffer(key.Width, key.Height, pixels) : null;
    }

    /// <summary>
    /// Draws the changed part of the image into <paramref name="rgba"/>, which
    /// holds the image as it was drawn before the change, in the format of
    /// <see cref="Render"/>. False when the change cannot be drawn in part;
    /// <paramref name="rgba"/> is then unspecified. Default: false.
    /// </summary>
    protected virtual bool RenderChange(Span<byte> rgba, int width, int height, float scale) => false;

    // Charges a new raster, dropping this image's cached rasters to make room.
    private PixelLease<DecodedImage>? Charge(DecodedImage raster)
    {
        if (_budget is null)
        {
            return null;
        }

        var bytes = (long)raster.Width * raster.Height * 4;
        while (true)
        {
            if (_budget.TryLease(raster, bytes) is { } lease)
            {
                return lease;
            }

            lock (_gate)
            {
                if (_rasters.Last is not { } oldest)
                {
                    return null;
                }

                Evict(oldest.Value);
                _rasters.RemoveLast();
            }
        }
    }

    /// <summary>
    /// Draws the image into <paramref name="rgba"/>: straight-alpha RGBA8888,
    /// top-down, <paramref name="width"/> x <paramref name="height"/>,
    /// initially transparent.
    /// </summary>
    protected abstract void Render(Span<byte> rgba, int width, int height, float scale);

    internal readonly record struct RasterKey(int Width, int Height, float Scale);

    // A cached raster and its holders, guarded by _gate.
    internal sealed class CachedRaster(RasterKey key, DecodedImage raster, byte[] pixels, PixelLease<DecodedImage>? lease)
    {
        public RasterKey Key { get; } = key;

        public DecodedImage Raster { get; } = raster;

        // The buffer Raster wraps, written in place while no one else holds it.
        public byte[] Pixels { get; } = pixels;

        public PixelLease<DecodedImage>? Lease { get; } = lease;

        // A caller holds Raster past a draw, so its pixels must not change.
        public bool Kept { get; set; }

        // The draws reading Raster now.
        public int Readers { get; set; }

        // In the cache; an evicted raster's borrows end without effect.
        public bool Cached { get; set; } = true;
    }
}
