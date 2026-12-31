// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.InteropServices;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp.Processing.Processors.Transforms;
using Starling.Css.Values;
using Starling.Paint.DisplayList;
using Starling.Paint.Gradients;

namespace Starling.Paint.Backend;

/// <summary>
/// Fills a shape with a tiled background layer or border image region. Each
/// device pixel maps back to page CSS px and then into the tile grid, so one
/// fill covers every tile. The tile is a raster at about device resolution,
/// built once per image and size, or for a large gradient tile the gradient
/// itself. A <see cref="TileWindow"/> makes each tile show one part of the
/// image instead of all of it.
/// </summary>
internal sealed partial class BackgroundLayerBrush : Brush
{
    // Above this many device pixels a gradient tile is evaluated per pixel
    // instead of rasterized, so a page-sized gradient allocates nothing. A
    // smaller one is rasterized once and reused by later frames.
    private const long MaxGradientTilePixels = 1L << 22;

    // A raster tile larger than this many device pixels samples the decoded
    // image at its own resolution.
    internal const long MaxRasterTilePixels = 1L << 24;

    private readonly BackgroundTileImage _image;
    private readonly BackgroundTiling _tiling;
    private readonly BackgroundTileCache _cache;
    private readonly object? _partition;
    private readonly IResampler _resampler;
    private readonly TileWindow? _window;
    private readonly Matrix4x4 _toDevice;
    private readonly (bool X, bool Y) _clamp;

    /// <summary>A brush whose every tile shows the whole of <paramref name="image"/>.</summary>
    public BackgroundLayerBrush(BackgroundTileImage image, BackgroundTiling tiling, BackgroundTileCache cache, object? partition,
        IResampler resampler, Layout.Rect? area = null)
        : this(image, tiling, cache, partition, resampler, window: null, Matrix4x4.Identity, default)
    {
        // A path clipped to the tile already accounts for partial pixel
        // coverage. A pixel center just outside it samples the nearest edge.
        if (area is { } clip)
        {
            _clamp = (!tiling.X.Repeats && clip.X >= tiling.X.Origin && clip.Right <= tiling.X.Origin + tiling.X.Size,
                !tiling.Y.Repeats && clip.Y >= tiling.Y.Origin && clip.Bottom <= tiling.Y.Origin + tiling.Y.Size);
        }
    }

    /// <summary>A brush whose every tile shows the part <paramref name="window"/> of <paramref name="image"/>.</summary>
    public BackgroundLayerBrush(BackgroundTileImage image, BackgroundTiling tiling, BackgroundTileCache cache, object? partition, IResampler resampler, TileWindow window)
        : this(image, tiling, cache, partition, resampler, (TileWindow?)window, Matrix4x4.Identity, default)
    {
    }

    private BackgroundLayerBrush(BackgroundTileImage image, BackgroundTiling tiling, BackgroundTileCache cache, object? partition,
        IResampler resampler, TileWindow? window, Matrix4x4 toDevice, (bool X, bool Y) clamp)
    {
        _image = image;
        _tiling = tiling;
        _cache = cache;
        _partition = partition;
        _resampler = resampler;
        _window = window;
        _toDevice = toDevice;
        _clamp = clamp;
    }

    public override Brush Transform(Matrix4x4 matrix, Rectangle sourceInterest, Rectangle preparedInterest)
        => new BackgroundLayerBrush(_image, _tiling, _cache, _partition, _resampler, _window, _toDevice * matrix, _clamp);

    public override BrushRenderer<TPixel> CreateRenderer<TPixel>(Configuration configuration, GraphicsOptions options, int canvasWidth, RectangleF region)
    {
        var m = _toDevice;
        var scaleX = Math.Sqrt((m.M11 * (double)m.M11) + (m.M12 * (double)m.M12));
        var scaleY = Math.Sqrt((m.M21 * (double)m.M21) + (m.M22 * (double)m.M22));
        var deviceWidth = Math.Max(1, (int)Math.Round(_tiling.X.Size * scaleX));
        var deviceHeight = Math.Max(1, (int)Math.Round(_tiling.Y.Size * scaleY));

        var source = SourceFor(_image, deviceWidth, deviceHeight, Math.Max(scaleX, scaleY));
        return new Renderer<TPixel>(configuration, options, canvasWidth, _tiling, source, m, _clamp);
    }

    private TileSource SourceFor(BackgroundTileImage image, int deviceWidth, int deviceHeight, double scale)
    {
        if (image is BackgroundTileImage.Solid solid)
        {
            var color = solid.Color;
            return TileSource.FromPixels([new Rgba32(color.R, color.G, color.B, color.A)], 1, 1);
        }
        if (image is BackgroundTileImage.CrossFade fade)
        {
            return CrossFade(fade, deviceWidth, deviceHeight, scale);
        }
        if (_window is { } window)
        {
            return WindowSource(image, window, deviceWidth, deviceHeight, scale);
        }
        if (image is BackgroundTileImage.Raster raster)
        {
            return (long)deviceWidth * deviceHeight <= MaxRasterTilePixels
                ? _cache.GetRaster(raster.Source, deviceWidth, deviceHeight, _resampler, raster.Rendering)
                : _cache.GetRaster(raster.Source, raster.Source.Width, raster.Source.Height, _resampler);
        }
        if (image is BackgroundTileImage.Vector vector)
        {
            // The image reduces an oversize raster itself, and the renderer
            // stretches whatever it gets over the tile.
            var tile = vector.Source.Rasterize(deviceWidth, deviceHeight, (float)scale);
            return _cache.GetRaster(tile, tile.Width, tile.Height, _resampler);
        }

        var gradient = ((BackgroundTileImage.Gradient)image).Value;
        return (long)deviceWidth * deviceHeight <= MaxGradientTilePixels
            ? _cache.GetGradient(_partition, gradient, _tiling.X.Size, _tiling.Y.Size, deviceWidth, deviceHeight)
            : TileSource.FromShader(GradientShader.Create(gradient, _tiling.X.Size, _tiling.Y.Size, scale));
    }

    private TileSource WindowSource(BackgroundTileImage tile, TileWindow window, int deviceWidth, int deviceHeight, double deviceScale)
    {
        var drawn = tile switch
        {
            BackgroundTileImage.Raster raster => raster.Source,
            BackgroundTileImage.Vector vector when window.Area.Width > 0 && window.Area.Height > 0 => vector.Source.Rasterize(
                Math.Max(1, (int)Math.Min(int.MaxValue, Math.Ceiling(window.ImageWidth * deviceWidth / window.Area.Width))),
                Math.Max(1, (int)Math.Min(int.MaxValue, Math.Ceiling(window.ImageHeight * deviceHeight / window.Area.Height))),
                (float)deviceScale),
            _ => null,
        };
        if (drawn is { } image)
        {
            var crop = window.PixelRect(image.Width, image.Height);
            if (crop.Width <= 0 || crop.Height <= 0)
            {
                return TileSource.Empty;
            }

            return (long)deviceWidth * deviceHeight <= MaxRasterTilePixels
                ? _cache.GetRaster(image, deviceWidth, deviceHeight, _resampler, crop,
                    tile is BackgroundTileImage.Raster slice ? slice.Rendering : ImageRendering.Auto)
                : _cache.GetRaster(image, crop.Width, crop.Height, _resampler, crop);
        }

        if (tile is not BackgroundTileImage.Gradient { Value: var gradient })
        {
            return TileSource.Empty;
        }

        return TileSource.FromShader(GradientShader.Create(gradient, window.ImageWidth, window.ImageHeight, deviceScale), window.Area);
    }

    public override bool Equals(Brush? other) => ReferenceEquals(this, other);

    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);

    private sealed class Renderer<TPixel> : BrushRenderer<TPixel>
        where TPixel : unmanaged, IPixel<TPixel>
    {
        private readonly PixelBlender<TPixel> _blender;
        private readonly BackgroundTiling _tiling;
        private readonly TileSource _source;
        private readonly (bool X, bool Y) _clamp;
        private readonly bool _normalOver;

        // Device pixel to page CSS px, in double so that tiles deep in a long
        // page keep sub-pixel positions.
        private readonly double _a;
        private readonly double _b;
        private readonly double _c;
        private readonly double _d;
        private readonly double _e;
        private readonly double _f;
        private readonly bool _invertible;

        public Renderer(Configuration configuration, GraphicsOptions options, int canvasWidth, BackgroundTiling tiling,
            TileSource source, Matrix4x4 toDevice, (bool X, bool Y) clamp)
            : base(configuration, options, canvasWidth)
        {
            _blender = PixelOperations<TPixel>.Instance.GetPixelBlender(options);
            _tiling = tiling;
            _source = source;
            _clamp = clamp;
            _normalOver = typeof(TPixel) == typeof(Rgba32) && options.ColorBlendingMode == PixelColorBlendingMode.Normal
                && options.AlphaCompositionMode == PixelAlphaCompositionMode.SrcOver && options.BlendPercentage == 1f;

            double m11 = toDevice.M11, m12 = toDevice.M12, m21 = toDevice.M21, m22 = toDevice.M22;
            var det = (m11 * m22) - (m12 * m21);
            _invertible = Math.Abs(det) > 1e-12;
            if (_invertible)
            {
                _a = m22 / det;
                _b = -m12 / det;
                _c = -m21 / det;
                _d = m11 / det;
                _e = -((toDevice.M41 * _a) + (toDevice.M42 * _c));
                _f = -((toDevice.M41 * _b) + (toDevice.M42 * _d));
            }
        }

        public override void Apply(Span<TPixel> destinationRow, ReadOnlySpan<float> scanline, int x, int y, BrushWorkspace<TPixel> workspace)
        {
            if (!_invertible)
            {
                return;
            }

            if (_b == 0 && _c == 0 && _source.IsRaster)
            {
                BlitRow(destinationRow, scanline, x, y, workspace);
                return;
            }

            var count = scanline.Length;
            var overlays = workspace.GetOverlays(count);
            var amounts = workspace.GetAmounts(count);
            var px = x + 0.5;
            var py = y + 0.5;
            var u = (px * _a) + (py * _c) + _e;
            var v = (px * _b) + (py * _d) + _f;
            var tileX = _tiling.X;
            var tileY = _tiling.Y;
            for (var i = 0; i < count; i++, u += _a, v += _b)
            {
                var coverage = scanline[i];
                if (coverage <= 0 || !TryLocal(u, tileX, _clamp.X, out var lx) || !TryLocal(v, tileY, _clamp.Y, out var ly))
                {
                    amounts[i] = 0;
                    overlays[i] = default;
                    continue;
                }

                var color = _source.Sample(lx / tileX.Size, ly / tileY.Size);
                overlays[i] = TPixel.FromRgba32(color);
                amounts[i] = color.A == 0 ? 0 : coverage;
            }

            _blender.Blend(Configuration, destinationRow, destinationRow, overlays, amounts, workspace.GetBlendScratch(count, 3));
        }

        // An axis-aligned row over a raster tile: the tile row is found once,
        // and the column steps through it, wrapping at each tile.
        private void BlitRow(Span<TPixel> destination, ReadOnlySpan<float> scanline, int x, int y, BrushWorkspace<TPixel> workspace)
        {
            var count = scanline.Length;
            var tileX = _tiling.X;
            if (!TryLocal(((y + 0.5) * _d) + _f, _tiling.Y, _clamp.Y, out var ly))
            {
                var empty = workspace.GetAmounts(count);
                empty.Clear();
                _blender.Blend(Configuration, destination, destination, workspace.GetOverlays(count), empty, workspace.GetBlendScratch(count, 3));
                return;
            }

            var row = _source.Row(ly / _tiling.Y.Size);
            var u = ((x + 0.5) * _a) + _e - tileX.Origin;
            if (tileX.Repeats)
            {
                u -= Math.Floor(u / tileX.Step) * tileX.Step;
            }

            if (!_normalOver || !TryMapColumns(u, row.Length, count, out var column))
            {
                var overlays = workspace.GetOverlays(count);
                var amounts = workspace.GetAmounts(count);
                SampleRow(row, u, scanline, overlays, amounts);
                _blender.Blend(Configuration, destination, destination, overlays, amounts, workspace.GetBlendScratch(count, 3));
                return;
            }

            var source = MemoryMarshal.Cast<Rgba32, TPixel>(row);
            if (_source.IsOpaque && !MemoryMarshal.Cast<float, int>(scanline).ContainsAnyExcept(BitConverter.SingleToInt32Bits(1f)))
            {
                CopyTile(source, column, destination);
                return;
            }

            if (count <= source.Length - column)
            {
                source = source.Slice(column, count);
            }
            else
            {
                var repeated = workspace.GetOverlays(count);
                CopyTile(source, column, repeated);
                source = repeated;
            }

            _blender.Blend(Configuration, destination, destination, source, scanline, workspace.GetBlendScratch(count, 3));
        }

        private bool TryMapColumns(double u, int columns, int count, out int column)
        {
            // A power-of-two step keeps half-pixel positions exact as the sampler advances.
            var start = u / _a;
            column = (int)start;
            if (!double.IsPow2(_a) || start < 0 || start >= columns || (start != column && start != column + 0.5))
            {
                return false;
            }

            var tile = _tiling.X;
            var width = tile.Size / _a;
            var fits = count <= columns - column;
            if (width == columns)
            {
                return fits || (tile.Repeats && tile.Step == tile.Size);
            }

            // Rounding the width preserves the column at each pixel center until the first wrap.
            return fits && start == column + 0.5 && Math.Abs(width - columns) < 0.5;
        }

        private void SampleRow(ReadOnlySpan<Rgba32> row, double u, ReadOnlySpan<float> scanline, Span<TPixel> overlays, Span<float> amounts)
        {
            var tileX = _tiling.X;
            var columns = row.Length / tileX.Size;
            for (var i = 0; i < scanline.Length; i++)
            {
                var coverage = scanline[i];
                if (coverage <= 0 || (!_clamp.X && (u < 0 || u >= tileX.Size)))
                {
                    amounts[i] = 0;
                    overlays[i] = default;
                }
                else
                {
                    var color = row[Math.Clamp((int)(u * columns), 0, row.Length - 1)];
                    overlays[i] = TPixel.FromRgba32(color);
                    amounts[i] = color.A == 0 ? 0 : coverage;
                }

                u += _a;
                if (tileX.Repeats && (u >= tileX.Step || u < 0))
                {
                    u -= Math.Floor(u / tileX.Step) * tileX.Step;
                }
            }
        }

        private static void CopyTile(ReadOnlySpan<TPixel> source, int column, Span<TPixel> destination)
        {
            var first = Math.Min(source.Length - column, destination.Length);
            source.Slice(column, first).CopyTo(destination);
            if (first == destination.Length)
            {
                return;
            }

            var next = Math.Min(column, destination.Length - first);
            source[..next].CopyTo(destination[first..]);
            for (var filled = first + next; filled < destination.Length;)
            {
                var length = Math.Min(filled, destination.Length - filled);
                destination[..length].CopyTo(destination[filled..]);
                filled += length;
            }
        }

        private static bool TryLocal(double coordinate, BackgroundTileAxis axis, bool clamp, out double local)
        {
            local = coordinate - axis.Origin;
            if (axis.Repeats)
            {
                local -= Math.Floor(local / axis.Step) * axis.Step;
            }
            else if (clamp)
            {
                local = Math.Clamp(local, 0, axis.Size);
                return true;
            }

            return local >= 0 && local < axis.Size;
        }
    }
}

/// <summary>The pixels of one tile, sampled by fraction of the tile box.</summary>
internal sealed class TileSource
{
    private readonly Rgba32[]? _pixels;
    private readonly int _width;
    private readonly int _height;
    private readonly GradientShader? _shader;
    private readonly Layout.Rect _shaderArea;

    private TileSource(Rgba32[]? pixels, int width, int height, GradientShader? shader, Layout.Rect shaderArea)
    {
        _pixels = pixels;
        _width = width;
        _height = height;
        _shader = shader;
        _shaderArea = shaderArea;
        IsOpaque = pixels is not null && BitConverter.IsLittleEndian
            && !MemoryMarshal.Cast<Rgba32, uint>(pixels).ContainsAnyInRange(0u, 0xfeffffffu);
    }

    public static TileSource Empty { get; } = new(null, 0, 0, null, default);

    public long Bytes => _pixels is null ? 0 : _pixels.LongLength * 4;

    /// <summary>A straight-alpha raster of <paramref name="width"/> by <paramref name="height"/> pixels.</summary>
    public static TileSource FromPixels(Rgba32[] pixels, int width, int height) => new(pixels, width, height, null, default);

    /// <summary>The gradient evaluated per sample; empty when <paramref name="shader"/> is null.</summary>
    public static TileSource FromShader(GradientShader? shader)
        => shader is null ? Empty : new(null, 0, 0, shader, new Layout.Rect(0, 0, shader.Width, shader.Height));

    /// <summary>The part <paramref name="area"/> of the gradient's box, evaluated per sample; empty when <paramref name="shader"/> is null.</summary>
    public static TileSource FromShader(GradientShader? shader, Layout.Rect area)
        => shader is null ? Empty : new(null, 0, 0, shader, area);

    /// <summary>Whether the tile is a raster, so <see cref="Row"/> applies.</summary>
    public bool IsRaster => _pixels is not null;

    public bool IsOpaque { get; }

    /// <summary>The raster row at fraction <paramref name="fy"/> (0..1) of the tile.</summary>
    public ReadOnlySpan<Rgba32> Row(double fy)
    {
        var iy = Math.Min((int)(fy * _height), _height - 1);
        return _pixels.AsSpan(iy * _width, _width);
    }

    /// <summary>The straight-alpha color at fractions <paramref name="fx"/>, <paramref name="fy"/> (0..1) of the tile.</summary>
    public Rgba32 Sample(double fx, double fy)
    {
        if (_pixels is not null)
        {
            var ix = Math.Min((int)(fx * _width), _width - 1);
            var iy = Math.Min((int)(fy * _height), _height - 1);
            return _pixels[(iy * _width) + ix];
        }

        if (_shader is not null)
        {
            return ToStraight(_shader.Sample(_shaderArea.X + (fx * _shaderArea.Width), _shaderArea.Y + (fy * _shaderArea.Height)));
        }

        return default;
    }

    public static Rgba32 ToStraight(PremultipliedColor c)
    {
        if (c.A <= 0)
        {
            return default;
        }

        var inverse = 255f / c.A;
        return new Rgba32(
            (byte)Math.Clamp((c.R * inverse) + 0.5f, 0, 255),
            (byte)Math.Clamp((c.G * inverse) + 0.5f, 0, 255),
            (byte)Math.Clamp((c.B * inverse) + 0.5f, 0, 255),
            (byte)Math.Clamp((c.A * 255f) + 0.5f, 0, 255));
    }
}

/// <summary>
/// Tile rasters keyed by image and device size, bounded by bytes and evicted
/// least recently used first. Identical gradients on different boxes share a
/// tile. Owners that outlive one frame, such as <see cref="Painter"/>, keep
/// one so repeat frames reuse the rasters.
/// </summary>
internal sealed class BackgroundTileCache
{
    /// <summary>The budget a <see cref="Painter"/> gives its cache.</summary>
    public const long DefaultBudgetBytes = 128L * 1024 * 1024;

    private readonly long _budgetBytes;
    private readonly object _gate = new();
    private readonly Dictionary<object, LinkedListNode<Entry>> _entries = [];
    private readonly LinkedList<Entry> _recency = new();
    private readonly Dictionary<object, Lazy<TileSource>> _building = [];
    private long _bytes;

    /// <summary>A cache keeping at most <paramref name="budgetBytes"/> bytes of pixels; a larger tile is not kept.</summary>
    public BackgroundTileCache(long budgetBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budgetBytes);
        _budgetBytes = budgetBytes;
    }

    /// <summary>Bytes of pixels held now.</summary>
    public long Bytes
    {
        get
        {
            lock (_gate)
            {
                return _bytes;
            }
        }
    }

    public TileSource GetRaster(Common.Image.DecodedImage image, int width, int height, IResampler resampler,
        ImageRendering rendering = ImageRendering.Auto)
        => GetRaster(image, width, height, resampler, new Rectangle(0, 0, image.Width, image.Height), rendering);

    /// <summary>The pixels <paramref name="crop"/> of <paramref name="image"/> resized to <paramref name="width"/> by <paramref name="height"/>.</summary>
    public TileSource GetRaster(Common.Image.DecodedImage image, int width, int height, IResampler resampler,
        Rectangle crop, ImageRendering rendering = ImageRendering.Auto)
    {
        var key = new RasterKey(image, width, height, crop, rendering);
        if (TryGet(key, out var cached))
        {
            return cached;
        }

        return GetOrBuild(key, () => Resample(image, width, height, resampler, crop, rendering));
    }

    private static TileSource Resample(Common.Image.DecodedImage image, int width, int height, IResampler resampler,
        Rectangle crop, ImageRendering rendering)
    {
        var pixels = new Rgba32[width * height];
        var source = MemoryMarshal.Cast<byte, Rgba32>(image.Pixels.Span);
        var whole = crop.X == 0 && crop.Y == 0 && crop.Width == image.Width && crop.Height == image.Height;
        if (whole && width == image.Width && height == image.Height)
        {
            source[..pixels.Length].CopyTo(pixels);
        }
        else if (!PixelScaling.TryScale(source, image.Width, image.Height, crop, pixels, width, height, rendering))
        {
            using var decoded = Image.LoadPixelData<Rgba32>(source[..(image.Width * image.Height)], image.Width, image.Height);
            decoded.Mutate(ctx =>
            {
                if (!whole)
                {
                    ctx.Crop(crop);
                }

                if (width != crop.Width || height != crop.Height)
                {
                    ctx.Resize(new ResizeOptions
                    {
                        Size = new Size(width, height),
                        Mode = ResizeMode.Stretch,
                        Sampler = rendering == ImageRendering.HighQuality ? KnownResamplers.Lanczos3 : resampler,
                        PremultiplyAlpha = true,
                    });
                }
            });
            decoded.CopyPixelDataTo(pixels);
        }

        return TileSource.FromPixels(pixels, width, height);
    }

    /// <summary>The tile of <paramref name="gradient"/> for the page <paramref name="partition"/>.
    /// Equal gradients of different pages do not share a tile, so a page cannot time another's paint.</summary>
    public TileSource GetGradient(object? partition, Css.Values.CssGradient gradient, double width, double height, int deviceWidth, int deviceHeight)
    {
        var key = new GradientKey(partition, gradient, width, height, deviceWidth, deviceHeight);
        if (TryGet(key, out var cached))
        {
            return cached;
        }

        return GetOrBuild(key, () =>
        {
            var shader = GradientShader.Create(gradient, width, height, Math.Max(deviceWidth / width, deviceHeight / height));
            if (shader is null)
            {
                return TileSource.Empty;
            }

            var pixels = new Rgba32[deviceWidth * deviceHeight];
            var stepX = width / deviceWidth;
            var stepY = height / deviceHeight;
            Parallel.For(0, deviceHeight, row =>
            {
                var cy = (row + 0.5) * stepY;
                var line = pixels.AsSpan(row * deviceWidth, deviceWidth);
                for (var col = 0; col < line.Length; col++)
                {
                    line[col] = TileSource.ToStraight(shader.Sample((col + 0.5) * stepX, cy));
                }
            });

            return TileSource.FromPixels(pixels, deviceWidth, deviceHeight);
        });
    }

    // Builds a missing tile once: concurrent renderers that miss the same key
    // wait for the first one's raster instead of each rasterizing it.
    private TileSource GetOrBuild(object key, Func<TileSource> build)
    {
        Lazy<TileSource> pending;
        bool owner;
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                return node.Value.Tile;
            }

            owner = !_building.TryGetValue(key, out pending!);
            if (owner)
            {
                pending = new Lazy<TileSource>(build, LazyThreadSafetyMode.ExecutionAndPublication);
                _building[key] = pending;
            }
        }

        if (!owner)
        {
            return pending.Value;
        }

        try
        {
            return Remember(key, pending.Value);
        }
        finally
        {
            lock (_gate)
            {
                _building.Remove(key);
            }
        }
    }

    private bool TryGet(object key, out TileSource tile)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                _recency.Remove(node);
                _recency.AddFirst(node);
                tile = node.Value.Tile;
                return true;
            }
        }

        tile = TileSource.Empty;
        return false;
    }

    private TileSource Remember(object key, TileSource tile)
    {
        if (tile.Bytes > _budgetBytes)
        {
            return tile;
        }

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                return existing.Value.Tile;
            }

            while (_bytes + tile.Bytes > _budgetBytes && _recency.Last is { } oldest)
            {
                _recency.RemoveLast();
                _entries.Remove(oldest.Value.Key);
                _bytes -= oldest.Value.Tile.Bytes;
            }

            _entries[key] = _recency.AddFirst(new Entry(key, tile));
            _bytes += tile.Bytes;
        }

        return tile;
    }

    private sealed record Entry(object Key, TileSource Tile);

    private readonly record struct RasterKey(Common.Image.DecodedImage Image, int Width, int Height, Rectangle Crop, ImageRendering Rendering);

    // Compares the gradient by value: the stop lists of equal gradients on
    // different boxes are different list instances.
    private sealed class GradientKey(object? partition, Css.Values.CssGradient gradient, double width, double height, int deviceWidth, int deviceHeight)
        : IEquatable<GradientKey>
    {
        private readonly int _hash = HashCode.Combine(
            partition is null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(partition),
            Hash(gradient, width, height, deviceWidth, deviceHeight));

        public bool Equals(GradientKey? other)
            => other is not null
                && _hash == other._hash
                && ReferenceEquals(partition, other.Partition)
                && width == other.Width
                && height == other.Height
                && deviceWidth == other.DeviceWidth
                && deviceHeight == other.DeviceHeight
                && gradient.Kind == other.Gradient.Kind
                && gradient.Repeating == other.Gradient.Repeating
                && Equals(gradient.Line, other.Gradient.Line)
                && Equals(gradient.Position, other.Gradient.Position)
                && Equals(gradient.Interpolation, other.Gradient.Interpolation)
                && Equals(gradient.Shape, other.Gradient.Shape)
                && gradient.Stops.SequenceEqual(other.Gradient.Stops);

        public override bool Equals(object? obj) => obj is GradientKey other && Equals(other);

        public override int GetHashCode() => _hash;

        private object? Partition => partition;

        private Css.Values.CssGradient Gradient => gradient;

        private double Width => width;

        private double Height => height;

        private int DeviceWidth => deviceWidth;

        private int DeviceHeight => deviceHeight;

        private static int Hash(Css.Values.CssGradient gradient, double width, double height, int deviceWidth, int deviceHeight)
        {
            var hash = new HashCode();
            hash.Add(gradient.Kind);
            hash.Add(gradient.Repeating);
            hash.Add(gradient.Line);
            hash.Add(gradient.Position);
            hash.Add(gradient.Interpolation);
            hash.Add(gradient.Shape);
            foreach (var stop in gradient.Stops)
            {
                hash.Add(stop);
            }

            hash.Add(width);
            hash.Add(height);
            hash.Add(deviceWidth);
            hash.Add(deviceHeight);
            return hash.ToHashCode();
        }
    }
}

/// <summary>
/// The part <see cref="Area"/> of an image of <see cref="ImageWidth"/> by
/// <see cref="ImageHeight"/> CSS px that each tile shows. A gradient is drawn
/// at that size; a raster maps it onto its pixels.
/// </summary>
internal readonly record struct TileWindow(Layout.Rect Area, double ImageWidth, double ImageHeight)
{
    /// <summary>The window in the pixels of a <paramref name="width"/> by <paramref name="height"/> raster.</summary>
    public Rectangle PixelRect(int width, int height)
    {
        var sx = width / ImageWidth;
        var sy = height / ImageHeight;
        var left = Math.Clamp((int)Math.Round(Area.X * sx), 0, width);
        var top = Math.Clamp((int)Math.Round(Area.Y * sy), 0, height);
        var right = Math.Clamp((int)Math.Round(Area.Right * sx), left, width);
        var bottom = Math.Clamp((int)Math.Round(Area.Bottom * sy), top, height);
        return new Rectangle(left, top, right - left, bottom - top);
    }
}
