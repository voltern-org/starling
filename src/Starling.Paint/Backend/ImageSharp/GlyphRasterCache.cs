// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Starling.Paint.Backend;

/// <summary>
/// The coverage of one glyph at one size and sub-pixel phase, drawn wherever that glyph lands at that phase.
/// Blood fills the mask directly. <see cref="GlyphMaskBatch"/> fills outline fallbacks before use.
/// </summary>
/// <remarks>
/// A mask is a pure function of its <see cref="GlyphRasterKey"/>. The outline is flattened at the glyph origin
/// and every point is rounded to the rasterizer's 1/256 px grid, and the phase is a whole number of grid
/// steps, so the edges are exact in single precision at any whole-pixel offset. The rasterizer then computes
/// the same coverage wherever on its scratch canvas the mask is made, so what was drawn before, which masks
/// share a batch and which were evicted cannot change a glyph's pixels.
/// </remarks>
internal sealed class GlyphMask
{
    public static readonly GlyphMask Empty = new(0, 0, 0, 0) { RowSpans = [0], Spans = [] };

    public GlyphMask(int left, int top, int width, int height)
    {
        Left = left;
        Top = top;
        Width = width;
        Height = height;
        Coverage = width * height == 0 ? [] : new float[width * height];
    }

    /// <summary>Device pixels from the glyph's origin pixel to the mask's left column.</summary>
    public int Left { get; }

    /// <summary>Device pixels from the glyph's origin pixel to the mask's top row.</summary>
    public int Top { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Row-major coverage, 0 to 1, with the text contrast already applied.</summary>
    public float[] Coverage { get; }

    /// <summary>For row r, the spans of nonzero coverage are <see cref="Spans"/> pairs RowSpans[r] to RowSpans[r + 1].
    /// Empty until the coverage is filled in.</summary>
    public int[] RowSpans { get; private set; } = [];

    /// <summary>Start column and length of each span of nonzero coverage.</summary>
    public int[] Spans { get; private set; } = [];

    public long Bytes => (Coverage.Length * sizeof(float)) + ((RowSpans.Length + Spans.Length) * sizeof(int)) + 64;

    /// <summary>Records the spans of nonzero coverage once <see cref="Coverage"/> is filled in.</summary>
    public void Seal(List<int> spans)
    {
        var rowSpans = new int[Height + 1];
        spans.Clear();
        for (var y = 0; y < Height; y++)
        {
            rowSpans[y] = spans.Count / 2;
            var row = Coverage.AsSpan(y * Width, Width);
            var x = 0;
            while (x < Width)
            {
                if (row[x] <= 0f)
                {
                    x++;
                    continue;
                }

                var start = x;
                while (x < Width && row[x] > 0f)
                {
                    x++;
                }

                spans.Add(start);
                spans.Add(x - start);
            }
        }

        rowSpans[Height] = spans.Count / 2;
        Spans = [.. spans];
        RowSpans = rowSpans;
    }
}

/// <summary>A glyph of a face at a device size, at a sub-pixel phase in steps of the rasterizer's grid.</summary>
internal readonly record struct GlyphRasterKey(Font Font, ushort GlyphId, float Scale, byte PhaseX, byte PhaseY)
{
    public GlyphOutlineKey Outline => new(Font, GlyphId, Scale);

    public bool Equals(GlyphRasterKey other)
        => ReferenceEquals(Font, other.Font) && GlyphId == other.GlyphId && Scale == other.Scale
            && PhaseX == other.PhaseX && PhaseY == other.PhaseY;

    public override int GetHashCode()
        => HashCode.Combine(RuntimeHelpers.GetHashCode(Font), GlyphId, Scale, PhaseX, PhaseY);
}

/// <summary>A glyph of a face scaled to device pixels.</summary>
internal readonly record struct GlyphOutlineKey(Font Font, ushort GlyphId, float Scale)
{
    public bool Equals(GlyphOutlineKey other)
        => ReferenceEquals(Font, other.Font) && GlyphId == other.GlyphId && Scale == other.Scale;

    public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Font), GlyphId, Scale);
}

/// <summary>The flattened outline of a glyph in device pixels from its origin, on the rasterizer's grid.</summary>
internal sealed class GlyphOutline(PointF[][] contours, RectangleF bounds)
{
    public PointF[][] Contours { get; } = contours;

    public RectangleF Bounds { get; } = bounds;

    public bool IsEmpty => Contours.Length == 0;

    /// <summary>The extent of this outline's mask at a phase, from the glyph's origin pixel.</summary>
    public GlyphMask NewMask(byte phaseX, byte phaseY)
    {
        if (IsEmpty)
        {
            return GlyphMask.Empty;
        }

        var dx = phaseX / GlyphRasterCache.Grid;
        var dy = phaseY / GlyphRasterCache.Grid;
        var left = (int)MathF.Floor(Bounds.Left + dx);
        var top = (int)MathF.Floor(Bounds.Top + dy);
        return new GlyphMask(left, top, (int)MathF.Ceiling(Bounds.Right + dx) - left + 1,
            (int)MathF.Ceiling(Bounds.Bottom + dy) - top + 1);
    }
}

/// <summary>
/// Glyph outlines and coverage masks a painter keeps across frames, bounded by bytes. Paint draws horizontal
/// text from these, so a glyph's pixels depend only on its key and position.
/// </summary>
internal sealed class GlyphRasterCache
{
    /// <summary>The budget a <see cref="Painter"/> gives its cache.</summary>
    public const long DefaultBudgetBytes = 32L * 1024 * 1024;

    /// <summary>The rasterizer's fixed-point grid: edges and phases are kept in 1/256 px.</summary>
    public const int Grid = 256;

    private const int MaxOutlines = 16384;

    private readonly long _budgetBytes;
    private readonly object _gate = new();
    private readonly Dictionary<GlyphRasterKey, Entry> _masks = [];
    private readonly Dictionary<GlyphOutlineKey, GlyphOutline> _outlines = [];
    private long _bytes;
    private long _clock;

    public GlyphRasterCache(long budgetBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budgetBytes);
        _budgetBytes = budgetBytes;
    }

    /// <summary>Bytes of coverage held now.</summary>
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

    /// <summary>
    /// Fills <paramref name="masks"/> and queues unsupported glyphs in <paramref name="batch"/>.
    /// </summary>
    public void GetMasks(ReadOnlySpan<GlyphRasterKey> keys, Span<GlyphMask> masks, GlyphMaskBatch batch)
    {
        lock (_gate)
        {
            var stamp = ++_clock;
            for (var i = 0; i < keys.Length; i++)
            {
                if (_masks.TryGetValue(keys[i], out var entry))
                {
                    entry.LastUse = stamp;
                    masks[i] = entry.Mask;
                    continue;
                }

                var count = RenderMisses(keys[i..], masks[i..], batch, stamp);
                if (count > 0)
                {
                    i += count - 1;
                    continue;
                }

                masks[i] = batch.Add(keys[i], OutlineLocked(keys[i].Outline));
            }
        }
    }

    private readonly List<int> _spanScratch = [];

    private int RenderMisses(ReadOnlySpan<GlyphRasterKey> keys, Span<GlyphMask> masks, GlyphMaskBatch batch, long stamp)
    {
        var first = keys[0];
        var size = first.Font.Size * first.Scale;
        if (!(size > 0 && size <= 256) || first.Font.SyntheticBold || first.Font.SyntheticItalic)
        {
            return 0;
        }

        // Each slot changes from (glyph, phase X, phase Y, unused) to (left, top, width, height).
        Span<int> slots = stackalloc int[64 * 4];
        Span<int> indices = stackalloc int[64];
        var count = 0;
        var scanned = 0;
        for (; scanned < keys.Length && count < indices.Length; scanned++)
        {
            ref readonly var key = ref keys[scanned];
            if (!ReferenceEquals(first.Font, key.Font) || first.Scale != key.Scale)
            {
                break;
            }

            if (scanned != 0 && _masks.TryGetValue(key, out var entry))
            {
                entry.LastUse = stamp;
                masks[scanned] = entry.Mask;
                continue;
            }

            indices[count] = scanned;
            slots[count * 4] = key.GlyphId;
            slots[count * 4 + 1] = key.PhaseX;
            slots[count * 4 + 2] = key.PhaseY;
            count++;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            var done = BloodFonts.Raster(first.Font, size, slots[..(count * 4)], buffer);
            if (done <= 0 || done > count)
            {
                return 0;
            }

            var offset = 0;
            for (var i = 0; i < done; i++)
            {
                var index = indices[i];
                var key = keys[index];
                var slot = slots[(i * 4)..];
                if (slot[3] == 0)
                {
                    masks[index] = batch.Add(key, OutlineLocked(key.Outline));
                    continue;
                }

                var pixels = buffer.AsSpan(offset, checked(slot[2] * slot[3]));
                offset += pixels.Length;
                // A repeated glyph can share a mask made earlier in this batch.
                if (_masks.TryGetValue(key, out var cached))
                {
                    masks[index] = cached.Mask;
                    continue;
                }

                var mask = new GlyphMask(slot[0], slot[1], slot[2], slot[3]);
                for (var j = 0; j < pixels.Length; j++)
                {
                    mask.Coverage[j] = pixels[j] / 255f;
                }

                mask.Seal(_spanScratch);
                masks[index] = mask;
                Store(key, mask, stamp);
            }

            if (_bytes > _budgetBytes)
            {
                EvictLocked();
            }

            return done == count ? scanned : indices[done];
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void Store(GlyphRasterKey key, GlyphMask mask, long stamp)
    {
        if (mask.Bytes <= _budgetBytes && _masks.TryAdd(key, new Entry(mask) { LastUse = stamp }))
        {
            _bytes += mask.Bytes;
        }
    }

    /// <summary>Keeps masks whose coverage is filled in.</summary>
    public void Add(IReadOnlyList<(GlyphRasterKey Key, GlyphMask Mask)> masks)
    {
        lock (_gate)
        {
            var stamp = ++_clock;
            foreach (var (key, mask) in masks)
            {
                Store(key, mask, stamp);
            }

            if (_bytes > _budgetBytes)
            {
                EvictLocked();
            }
        }
    }

    private GlyphOutline OutlineLocked(GlyphOutlineKey key)
    {
        if (_outlines.TryGetValue(key, out var outline))
        {
            return outline;
        }

        if (_outlines.Count >= MaxOutlines)
        {
            _outlines.Clear();
        }

        outline = BuildOutline(key);
        _outlines[key] = outline;
        return outline;
    }

    private static GlyphOutline BuildOutline(GlyphOutlineKey key)
    {
        var paths = BloodFonts.Paths(key.Font, key.GlyphId, Vector2.Zero);
        var contours = new List<PointF[]>();
        var scale = Matrix4x4.CreateScale(key.Scale);
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (var path in paths)
        {
            foreach (var simple in path.Transform(scale).Flatten())
            {
                var source = simple.Points.Span;
                if (source.Length < 3)
                {
                    continue;
                }

                var points = new PointF[source.Length];
                for (var p = 0; p < source.Length; p++)
                {
                    var point = new PointF(OnGrid(source[p].X), OnGrid(source[p].Y));
                    points[p] = point;
                    minX = MathF.Min(minX, point.X);
                    minY = MathF.Min(minY, point.Y);
                    maxX = MathF.Max(maxX, point.X);
                    maxY = MathF.Max(maxY, point.Y);
                }

                contours.Add(points);
            }
        }

        return contours.Count == 0
            ? new GlyphOutline([], default)
            : new GlyphOutline([.. contours], RectangleF.FromLTRB(minX, minY, maxX, maxY));
    }

    private static float OnGrid(float value) => MathF.Round(value * Grid) / Grid;

    private void EvictLocked()
    {
        var target = _budgetBytes * 3 / 4;
        var byAge = new List<KeyValuePair<GlyphRasterKey, Entry>>(_masks);
        byAge.Sort(static (a, b) => a.Value.LastUse.CompareTo(b.Value.LastUse));
        foreach (var (key, entry) in byAge)
        {
            if (_bytes <= target)
            {
                break;
            }

            _masks.Remove(key);
            _bytes -= entry.Mask.Bytes;
        }
    }

    private sealed class Entry(GlyphMask mask)
    {
        public GlyphMask Mask { get; } = mask;

        public long LastUse { get; set; }
    }
}

/// <summary>
/// The masks one backend needs that its cache does not hold. They are rasterized together, on one scratch
/// canvas, when the first canvas that draws one of them renders, and then kept in the cache.
/// </summary>
internal sealed class GlyphMaskBatch(GlyphRasterCache cache)
{
    // Cells wrap at this width on the scratch canvas.
    private const int RowWidth = 2048;

    private readonly object _gate = new();
    private readonly Dictionary<GlyphRasterKey, (GlyphOutline Outline, GlyphMask Mask)> _pending = [];

    public GlyphMask Add(GlyphRasterKey key, GlyphOutline outline)
    {
        lock (_gate)
        {
            if (_pending.TryGetValue(key, out var held))
            {
                return held.Mask;
            }

            var mask = outline.NewMask(key.PhaseX, key.PhaseY);
            if (mask.Width == 0)
            {
                return mask;
            }

            _pending[key] = (outline, mask);
            return mask;
        }
    }

    /// <summary>Fills in the coverage of every mask added since the last call.</summary>
    public void Rasterize()
    {
        lock (_gate)
        {
            if (_pending.Count == 0)
            {
                return;
            }

            var masks = new List<(GlyphRasterKey Key, GlyphMask Mask)>(_pending.Count);
            var cells = new List<(GlyphOutline Outline, GlyphMask Mask, int X, int Y, float PhaseX, float PhaseY)>(_pending.Count);
            int x = 0, y = 0, rowHeight = 0, width = 1;
            foreach (var (key, (outline, mask)) in _pending)
            {
                if (x > 0 && x + mask.Width > RowWidth)
                {
                    x = 0;
                    y += rowHeight + 1;
                    rowHeight = 0;
                }

                cells.Add((outline, mask, x, y, key.PhaseX / (float)GlyphRasterCache.Grid, key.PhaseY / (float)GlyphRasterCache.Grid));
                masks.Add((key, mask));
                x += mask.Width + 1;
                width = Math.Max(width, x);
                rowHeight = Math.Max(rowHeight, mask.Height);
            }

            _pending.Clear();
            // The brush writes coverage to each mask. It never reads or writes the canvas pixels.
            using (var scratch = new Image<L8>(width, y + rowHeight + 1))
            {
                scratch.Mutate(context => context.Paint(canvas =>
                {
                    canvas.Save(new DrawingOptions { IntersectionRule = IntersectionRule.NonZero });
                    foreach (var cell in cells)
                    {
                        Fill(canvas, cell.Outline, cell.Mask, cell.X, cell.Y, cell.PhaseX, cell.PhaseY);
                    }

                    canvas.Restore();
                }));
            }

            var spans = new List<int>();
            foreach (var (_, mask) in masks)
            {
                mask.Seal(spans);
            }

            cache.Add(masks);
        }
    }

    private static void Fill(DrawingCanvas canvas, GlyphOutline outline, GlyphMask mask, int cellX, int cellY, float phaseX, float phaseY)
    {
        var dx = cellX - mask.Left + phaseX;
        var dy = cellY - mask.Top + phaseY;
        var polygons = new IPath[outline.Contours.Length];
        for (var c = 0; c < polygons.Length; c++)
        {
            var source = outline.Contours[c];
            var points = new PointF[source.Length];
            for (var p = 0; p < source.Length; p++)
            {
                points[p] = new PointF(source[p].X + dx, source[p].Y + dy);
            }

            polygons[c] = new Polygon(points);
        }

        canvas.Fill(new CoverageCaptureBrush(mask, cellX, cellY), new ComplexPolygon(polygons));
    }

    /// <summary>Writes the coverage a fill produces into a mask instead of painting pixels.</summary>
    private sealed class CoverageCaptureBrush(GlyphMask mask, int cellX, int cellY) : Brush
    {
        public GlyphMask Mask { get; } = mask;

        public int CellX { get; } = cellX;

        public int CellY { get; } = cellY;

        public override BrushRenderer<TPixel> CreateRenderer<TPixel>(Configuration configuration, GraphicsOptions options,
            int canvasWidth, RectangleF region)
            => new Renderer<TPixel>(configuration, options, canvasWidth, this);

        public override bool Equals(Brush? other) => ReferenceEquals(this, other);

        public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);

        private sealed class Renderer<TPixel>(Configuration configuration, GraphicsOptions options, int canvasWidth,
            CoverageCaptureBrush brush)
            : BrushRenderer<TPixel>(configuration, options, canvasWidth)
            where TPixel : unmanaged, IPixel<TPixel>
        {
            public override void Apply(Span<TPixel> destinationRow, ReadOnlySpan<float> scanline, int x, int y,
                BrushWorkspace<TPixel> workspace)
            {
                var mask = brush.Mask;
                var rowIndex = y - brush.CellY;
                if ((uint)rowIndex >= (uint)mask.Height)
                {
                    return;
                }

                // Text draws apply this contrast curve to raw coverage.
                var boost = DrawingOptions.DefaultTextContrast;
                var row = mask.Coverage.AsSpan(rowIndex * mask.Width, mask.Width);
                for (var i = 0; i < scanline.Length; i++)
                {
                    var column = x + i - brush.CellX;
                    if ((uint)column >= (uint)mask.Width)
                    {
                        continue;
                    }

                    var c = scanline[i];
                    row[column] = c + (boost * c * (1f - c) * ((2f * c) - 1f));
                }
            }
        }
    }
}
