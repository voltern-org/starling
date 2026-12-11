// SPDX-License-Identifier: Apache-2.0
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Paint.DisplayList;

namespace Starling.Paint.Backend;

/// <summary>The rasters that outlive one frame's backend, owned by a <see cref="Painter"/> or one long-lived backend.</summary>
internal sealed class PaintCaches
{
    /// <summary>Background and border image tiles.</summary>
    public BackgroundTileCache BackgroundTiles { get; init; } = new(BackgroundTileCache.DefaultBudgetBytes);

    /// <summary>Blurred box-shadow rasters.</summary>
    public BoxShadowRasterCache BoxShadows { get; init; } = new(BoxShadowRasterCache.DefaultBudgetBytes);

    /// <summary>Glyph outlines and coverage masks.</summary>
    public GlyphRasterCache Glyphs { get; init; } = new(GlyphRasterCache.DefaultBudgetBytes);

    /// <summary>The page whose rasters keyed by value this view reads and keeps, or null for the
    /// rasters of callers that paint no page. A page can time its own paint, so a raster that another
    /// page drew must not make its paint faster.</summary>
    public object? Partition { get; init; }
}

/// <summary>Everything that changes a box-shadow raster: its size, silhouette, blur, spread, radii, color and scale.</summary>
internal readonly record struct BoxShadowCacheKey(
    int ImageWidth,
    int ImageHeight,
    double SilhouetteWidth,
    double SilhouetteHeight,
    int Margin,
    double Blur,
    double Spread,
    CornerRadii Radii,
    byte R,
    byte G,
    byte B,
    byte A,
    bool Inset = false,
    double OffsetX = 0,
    double OffsetY = 0,
    double RasterScale = 1,
    object? Partition = null)
{
    public static BoxShadowCacheKey From(DrawBoxShadow shadow, ImageSharpBackend.BoxShadowRasterGeometry geometry, double rasterScale = 1)
        => new(
            geometry.ImageWidth,
            geometry.ImageHeight,
            geometry.SilhouetteWidth,
            geometry.SilhouetteHeight,
            geometry.Margin,
            Math.Max(0, shadow.Blur),
            shadow.Spread,
            shadow.Radii,
            shadow.Color.R,
            shadow.Color.G,
            shadow.Color.B,
            shadow.Color.A,
            RasterScale: rasterScale);

    /// <summary>
    /// Key for an inset layer raster. Unlike outer shadows (where the
    /// offset only moves the blit destination), the offset changes the
    /// rasterized ring itself, so it joins the key. The silhouette fields
    /// carry the padding-box dimensions.
    /// </summary>
    public static BoxShadowCacheKey FromInset(DrawBoxShadow shadow, int imageWidth, int imageHeight, int margin, double rasterScale = 1)
        => new(
            imageWidth,
            imageHeight,
            shadow.Bounds.Width,
            shadow.Bounds.Height,
            margin,
            Math.Max(0, shadow.Blur),
            shadow.Spread,
            shadow.Radii,
            shadow.Color.R,
            shadow.Color.G,
            shadow.Color.B,
            shadow.Color.A,
            Inset: true,
            shadow.OffsetX,
            shadow.OffsetY,
            RasterScale: rasterScale);
}

/// <summary>
/// A blurred shadow's pixels. They are plain managed memory, so a raster
/// evicted while another frame still draws it needs no disposal.
/// </summary>
internal sealed class BoxShadowRaster
{
    private readonly Rgba32[] _pixels;

    private BoxShadowRaster(Rgba32[] pixels, int width, int height)
    {
        _pixels = pixels;
        Width = width;
        Height = height;
    }

    public int Width { get; }

    public int Height { get; }

    public long Bytes => _pixels.LongLength * 4;

    public static BoxShadowRaster CopyOf(Image<Rgba32> image)
    {
        var pixels = new Rgba32[image.Width * image.Height];
        image.CopyPixelDataTo(pixels);
        return new BoxShadowRaster(pixels, image.Width, image.Height);
    }

    /// <summary>An image over the raster's pixels; disposing it leaves the raster intact.</summary>
    public Image<Rgba32> Wrap() => Image.WrapMemory<Rgba32>(_pixels.AsMemory(), Width, Height);
}

/// <summary>Box-shadow rasters keyed by value, bounded by bytes and evicted least recently used first.</summary>
internal sealed class BoxShadowRasterCache
{
    public const long DefaultBudgetBytes = 64L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly long _budgetBytes;
    private readonly Dictionary<BoxShadowCacheKey, LinkedListNode<Entry>> _map = [];
    private readonly LinkedList<Entry> _lru = new();
    private long _bytes;

    /// <summary>
    /// A cache keeping at most <paramref name="budgetBytes"/> bytes of pixels;
    /// the <c>STARLING_BOX_SHADOW_CACHE_BYTES</c> environment variable overrides it.
    /// </summary>
    public BoxShadowRasterCache(long budgetBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budgetBytes);
        var raw = Environment.GetEnvironmentVariable("STARLING_BOX_SHADOW_CACHE_BYTES");
        _budgetBytes = long.TryParse(raw, out var value) && value > 0 ? value : budgetBytes;
    }

    /// <summary>Rasters held now.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _map.Count;
            }
        }
    }

    public bool TryGet(BoxShadowCacheKey key, out BoxShadowRaster raster)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                raster = node.Value.Raster;
                return true;
            }
        }

        raster = null!;
        return false;
    }

    /// <summary>Keeps <paramref name="raster"/> unless it alone exceeds the budget.</summary>
    public void Put(BoxShadowCacheKey key, BoxShadowRaster raster)
    {
        if (raster.Bytes > _budgetBytes)
        {
            return;
        }

        lock (_gate)
        {
            if (_map.Remove(key, out var existing))
            {
                _lru.Remove(existing);
                _bytes -= existing.Value.Raster.Bytes;
            }

            _map[key] = _lru.AddFirst(new Entry(key, raster));
            _bytes += raster.Bytes;
            while (_bytes > _budgetBytes && _lru.Last is { } last)
            {
                _lru.RemoveLast();
                _map.Remove(last.Value.Key);
                _bytes -= last.Value.Raster.Bytes;
            }
        }
    }

    private sealed record Entry(BoxShadowCacheKey Key, BoxShadowRaster Raster);
}
