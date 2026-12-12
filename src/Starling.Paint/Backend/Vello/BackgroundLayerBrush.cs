// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Starling.Paint.DisplayList;
using Starling.Paint.Gradients;
using Starling.Paint.Vello;

namespace Starling.Paint.Backend;

/// <summary>
/// Fills a shape with a tiled background layer or border image region. Each
/// device pixel maps back to page CSS px and then into the tile grid, so one
/// fill covers every tile. The tile is a raster at about device resolution,
/// built once per image and size, or for a large gradient tile the gradient
/// itself. A <see cref="TileWindow"/> makes each tile show one part of the
/// image instead of all of it.
/// </summary>
internal sealed class BackgroundLayerBrush : Brush
{
    // Above this many device pixels a gradient tile is evaluated per pixel
    // instead of rasterized, so a page-sized gradient allocates nothing. A
    // smaller one is rasterized once and reused by later frames.
    private const long MaxGradientTilePixels = 1L << 22;

    // A raster tile larger than this many device pixels samples the decoded
    // image at its own resolution.
    private const long MaxRasterTilePixels = 1L << 24;

    private readonly BackgroundTileImage _image;
    private readonly BackgroundTiling _tiling;
    private readonly BackgroundTileCache _cache;
    private readonly object? _partition;
    private readonly TileWindow? _window;
    private readonly Matrix4x4 _toDevice;
    private Renderer? _renderer;

    /// <summary>A brush whose every tile shows the whole of <paramref name="image"/>.</summary>
    public BackgroundLayerBrush(BackgroundTileImage image, BackgroundTiling tiling, BackgroundTileCache cache, object? partition)
        : this(image, tiling, cache, partition, window: null, Matrix4x4.Identity)
    {
    }

    /// <summary>A brush whose every tile shows the part <paramref name="window"/> of <paramref name="image"/>.</summary>
    public BackgroundLayerBrush(BackgroundTileImage image, BackgroundTiling tiling, BackgroundTileCache cache, object? partition, TileWindow window)
        : this(image, tiling, cache, partition, window, Matrix4x4.Identity)
    {
    }

    private BackgroundLayerBrush(BackgroundTileImage image, BackgroundTiling tiling, BackgroundTileCache cache, object? partition, TileWindow? window, Matrix4x4 toDevice)
    {
        _image = image;
        _tiling = tiling;
        _cache = cache;
        _partition = partition;
        _window = window;
        _toDevice = toDevice;
    }

    internal override Brush Transform(Matrix4x4 matrix)
        => new BackgroundLayerBrush(_image, _tiling, _cache, _partition, _window, _toDevice * matrix);

    internal override void Apply(Span<Rgba32> destination, ReadOnlySpan<byte> coverage, int x, int y, float opacity)
        => (_renderer ??= CreateRenderer()).Apply(destination, coverage, x, y, opacity);

    private Renderer CreateRenderer()
    {
        var m = _toDevice;
        var scaleX = Math.Sqrt((m.M11 * (double)m.M11) + (m.M12 * (double)m.M12));
        var scaleY = Math.Sqrt((m.M21 * (double)m.M21) + (m.M22 * (double)m.M22));
        var deviceWidth = Math.Max(1, (int)Math.Round(_tiling.X.Size * scaleX));
        var deviceHeight = Math.Max(1, (int)Math.Round(_tiling.Y.Size * scaleY));

        TileSource source;
        if (_window is { } window)
        {
            source = WindowSource(window, deviceWidth, deviceHeight, Math.Max(scaleX, scaleY));
        }
        else if (_image is BackgroundTileImage.Raster raster)
        {
            source = (long)deviceWidth * deviceHeight <= MaxRasterTilePixels
                ? _cache.GetRaster(raster.Source, deviceWidth, deviceHeight)
                : _cache.GetRaster(raster.Source, raster.Source.Width, raster.Source.Height);
        }
        else if (_image is BackgroundTileImage.Vector vector)
        {
            // The image reduces an oversize raster itself, and the renderer
            // stretches whatever it gets over the tile.
            var tile = vector.Source.Rasterize(deviceWidth, deviceHeight, (float)Math.Max(scaleX, scaleY));
            source = _cache.GetRaster(tile, tile.Width, tile.Height);
        }
        else
        {
            var gradient = ((BackgroundTileImage.Gradient)_image).Value;
            source = (long)deviceWidth * deviceHeight <= MaxGradientTilePixels
                ? _cache.GetGradient(_partition, gradient, _tiling.X.Size, _tiling.Y.Size, deviceWidth, deviceHeight)
                : TileSource.FromShader(GradientShader.Create(gradient, _tiling.X.Size, _tiling.Y.Size, Math.Max(scaleX, scaleY)));
        }

        return new Renderer(_tiling, source, m);
    }

    private TileSource WindowSource(TileWindow window, int deviceWidth, int deviceHeight, double deviceScale)
    {
        var drawn = _image switch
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
                ? _cache.GetRaster(image, deviceWidth, deviceHeight, crop)
                : _cache.GetRaster(image, crop.Width, crop.Height, crop);
        }

        if (_image is not BackgroundTileImage.Gradient { Value: var gradient })
        {
            return TileSource.Empty;
        }

        return TileSource.FromShader(GradientShader.Create(gradient, window.ImageWidth, window.ImageHeight, deviceScale), window.Area);
    }

    private sealed class Renderer
    {
        private readonly BackgroundTiling _tiling;
        private readonly TileSource _source;

        // Device pixel to page CSS px, in double so that tiles deep in a long
        // page keep sub-pixel positions.
        private readonly double _a;
        private readonly double _b;
        private readonly double _c;
        private readonly double _d;
        private readonly double _e;
        private readonly double _f;
        private readonly bool _invertible;

        public Renderer(BackgroundTiling tiling, TileSource source, Matrix4x4 toDevice)
        {
            _tiling = tiling;
            _source = source;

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

        public void Apply(Span<Rgba32> destination, ReadOnlySpan<byte> coverage, int x, int y, float opacity)
        {
            if (!_invertible)
            {
                return;
            }

            if (_b == 0 && _c == 0 && _source.IsRaster)
            {
                BlitRow(destination, coverage, x, y, opacity);
                return;
            }

            var px = x + 0.5;
            var py = y + 0.5;
            var u = (px * _a) + (py * _c) + _e;
            var v = (px * _b) + (py * _d) + _f;
            var tileX = _tiling.X;
            var tileY = _tiling.Y;
            for (var i = 0; i < coverage.Length; i++, u += _a, v += _b)
            {
                if (coverage[i] == 0 || !TryLocal(u, tileX, out var lx) || !TryLocal(v, tileY, out var ly))
                {
                    continue;
                }

                var color = _source.Sample(lx / tileX.Size, ly / tileY.Size);
                PixelBlend.Over(ref destination[i], color, coverage[i] * opacity / 255f);
            }
        }

        // An axis-aligned row over a raster tile: the tile row is found once,
        // and the column steps through it, wrapping at each tile.
        private void BlitRow(Span<Rgba32> destination, ReadOnlySpan<byte> coverage, int x, int y, float opacity)
        {
            var tileX = _tiling.X;
            if (!TryLocal(((y + 0.5) * _d) + _f, _tiling.Y, out var ly))
            {
                return;
            }

            var row = _source.Row(ly / _tiling.Y.Size);
            var columns = row.Length / tileX.Size;
            var u = ((x + 0.5) * _a) + _e - tileX.Origin;
            if (tileX.Repeats)
            {
                u -= Math.Floor(u / tileX.Step) * tileX.Step;
            }

            // Only replace repeated additions with integer steps when every
            // half-pixel and wrap is exact in both coordinate spaces.
            var start = u * columns;
            if (opacity == 1 && double.IsPow2(_a) && tileX.Size == row.Length * _a
                && (!tileX.Repeats || tileX.Step == tileX.Size)
                && start >= 0 && start < row.Length && double.IsInteger(start * 2)
                && !coverage.ContainsAnyExcept(byte.MaxValue))
            {
                BlitFullCoverage(destination[..coverage.Length], row, (int)start, tileX.Repeats);
                return;
            }

            for (var i = 0; i < coverage.Length; i++)
            {
                if (coverage[i] != 0 && u >= 0 && u < tileX.Size)
                {
                    var color = row[Math.Min((int)(u * columns), row.Length - 1)];
                    PixelBlend.Over(ref destination[i], color, coverage[i] * opacity / 255f);
                }

                u += _a;
                if (tileX.Repeats && (u >= tileX.Step || u < 0))
                {
                    u -= Math.Floor(u / tileX.Step) * tileX.Step;
                }
            }
        }

        private static void BlitFullCoverage(Span<Rgba32> destination, ReadOnlySpan<Rgba32> row, int start, bool repeat)
        {
            var visible = destination.Length <= row.Length - start ? row.Slice(start, destination.Length) : row;
            var opaque = BitConverter.IsLittleEndian
                && !MemoryMarshal.Cast<Rgba32, uint>(visible).ContainsAnyExceptInRange(0xff000000u, uint.MaxValue);
            while (!destination.IsEmpty)
            {
                var run = row.Slice(start, Math.Min(row.Length - start, destination.Length));
                if (opaque)
                {
                    run.CopyTo(destination);
                }
                else
                {
                    for (var i = 0; i < run.Length; i++)
                    {
                        if (run[i].A != 0)
                        {
                            PixelBlend.Over(ref destination[i], run[i], 1);
                        }
                    }
                }

                if (!repeat)
                {
                    return;
                }

                destination = destination[run.Length..];
                start = 0;
            }
        }

        private static bool TryLocal(double coordinate, BackgroundTileAxis axis, out double local)
        {
            local = coordinate - axis.Origin;
            if (axis.Repeats)
            {
                local -= Math.Floor(local / axis.Step) * axis.Step;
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

    public TileSource GetRaster(Common.Image.DecodedImage image, int width, int height)
        => GetRaster(image, width, height, new Rectangle(0, 0, image.Width, image.Height));

    /// <summary>The pixels <paramref name="crop"/> of <paramref name="image"/> resized to <paramref name="width"/> by <paramref name="height"/>.</summary>
    public TileSource GetRaster(Common.Image.DecodedImage image, int width, int height, Rectangle crop)
    {
        var key = new RasterKey(image, width, height, crop);
        if (TryGet(key, out var cached))
        {
            return cached;
        }

        return GetOrBuild(key, () => Resample(image, width, height, crop));
    }

    private static TileSource Resample(Common.Image.DecodedImage image, int width, int height, Rectangle crop)
    {
        var pixels = new Rgba32[checked(width * height)];
        var input = image.Pixels;
        var offset = (crop.Y * image.Width) + crop.X;
        if (width == crop.Width && height == crop.Height)
        {
            var source = MemoryMarshal.Cast<byte, Rgba32>(input.Span);
            for (var y = 0; y < height; y++)
            {
                source.Slice(offset + (y * image.Width), width).CopyTo(pixels.AsSpan(y * width, width));
            }

            return TileSource.FromPixels(pixels, width, height);
        }

        // Filter one line at a time in premultiplied RGBA. Reduce before
        // enlarging to avoid an intermediate wider and taller than both images.
        var transpose = width < crop.Width && height > crop.Height;
        var columns = transpose ? crop.Height : crop.Width;
        var rows = transpose ? crop.Width : crop.Height;
        var outputColumns = transpose ? height : width;
        var outputRows = transpose ? width : height;
        var rowStride = transpose ? 1 : image.Width;
        var columnStride = transpose ? image.Width : 1;

        // Reuse the four interior taps on enlargement. Keep very wide,
        // shallow tiles from spending more memory on weights than pixels.
        var taps = columns <= outputColumns && outputRows >= 8 && outputColumns <= 65536
            ? new ColumnTaps[outputColumns] : [];
        for (var x = 0; x < taps.Length; x++)
        {
            var kernel = new CubicKernel(x, columns, outputColumns);
            var start = kernel.Start;
            if (kernel.End - start == 4)
            {
                var weights = new Vector4(kernel.Weight(start), kernel.Weight(start + 1), kernel.Weight(start + 2), kernel.Weight(start + 3));
                taps[x] = new ColumnTaps(start, weights, weights.X + weights.Y + weights.Z + weights.W);
            }
        }

        // Bound both scheduling overhead and the extra Vector4 scanlines.
        const int minPixelsPerBand = 1 << 16;
        const int maxScratchVectors = 1 << 18;
        var bands = Math.Max(1, Math.Min(Math.Min(Environment.ProcessorCount, outputRows),
            Math.Min(pixels.Length / minPixelsPerBand, maxScratchVectors / Math.Max(1, columns))));
        if (bands == 1)
        {
            FilterBand(0);
        }
        else
        {
            Parallel.For(0, bands, FilterBand);
        }

        return TileSource.FromPixels(pixels, width, height);

        void FilterBand(int band)
        {
            var source = MemoryMarshal.Cast<byte, uint>(input.Span);
            var line = new Vector4[columns];
            var first = (int)((long)band * outputRows / bands);
            var end = (int)((long)(band + 1) * outputRows / bands);
            for (var y = first; y < end; y++)
            {
                Array.Clear(line);
                var vertical = new CubicKernel(y, rows, outputRows);
                var rowWeight = 0f;
                for (var j = vertical.Start; j < vertical.End; j++)
                {
                    var weight = vertical.Weight(j);
                    rowWeight += weight;
                    var index = offset + (j * rowStride);
                    for (var i = 0; i < columns; i++, index += columnStride)
                    {
                        var packed = Vector128.CreateScalar(source[index]).AsByte();
                        var channels = Vector128.WidenLower(Vector128.WidenLower(packed));
                        var color = Vector128.ConvertToSingle(channels.AsInt32()).AsVector4();
                        var alpha = color.W;
                        color.W = 1;
                        line[i] += color * (alpha * weight);
                    }
                }

                for (var x = 0; x < outputColumns; x++)
                {
                    Vector4 sum;
                    float columnWeight;
                    if (x < taps.Length && taps[x].Total > 0)
                    {
                        var (start, weights, total) = taps[x];
                        columnWeight = total;
                        sum = (line[start] * weights.X) + (line[start + 1] * weights.Y)
                            + (line[start + 2] * weights.Z) + (line[start + 3] * weights.W);
                    }
                    else
                    {
                        var horizontal = new CubicKernel(x, columns, outputColumns);
                        sum = Vector4.Zero;
                        columnWeight = 0f;
                        for (var i = horizontal.Start; i < horizontal.End; i++)
                        {
                            var weight = horizontal.Weight(i);
                            columnWeight += weight;
                            sum += line[i] * weight;
                        }
                    }

                    if (sum.W > 0)
                    {
                        var straight = sum / new Vector4(sum.W, sum.W, sum.W, rowWeight * columnWeight);
                        pixels[transpose ? (x * width) + y : (y * width) + x] = Rgba32.FromScaledVector4(straight / 255f);
                    }
                }
            }
        }
    }

    private readonly record struct ColumnTaps(int Start, Vector4 Weights, float Total);

    // Widen the bicubic footprint on reduction. Clip it to the crop so
    // neighbouring border-image slices never bleed into this tile.
    private readonly struct CubicKernel
    {
        private readonly double _center;
        private readonly double _scale;

        public CubicKernel(int position, int source, int target)
        {
            var ratio = (double)source / target;
            _center = ((position + 0.5) * ratio) - 0.5;
            _scale = Math.Max(1, ratio);
            Start = Math.Max(0, (int)Math.Ceiling(_center - (2 * _scale)));
            End = (int)Math.Min(source, Math.Ceiling(_center + (2 * _scale)));
        }

        public int Start { get; }
        public int End { get; }

        public float Weight(int index)
        {
            var d = Math.Abs(index - _center) / _scale;
            return (float)(d < 1 ? 1 + (d * d * ((1.5 * d) - 2.5)) : -0.5 * (d - 1) * (d - 2) * (d - 2));
        }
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

    private readonly record struct RasterKey(Common.Image.DecodedImage Image, int Width, int Height, Rectangle Crop);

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
