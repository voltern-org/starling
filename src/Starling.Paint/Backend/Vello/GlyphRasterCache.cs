// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.CompilerServices;
using SixLabors.Fonts;
using SixLabors.Fonts.Tables.AdvancedTypographic;
using Starling.Paint.Vello;

namespace Starling.Paint.Backend;

/// <summary>Coverage in device pixels relative to the glyph's origin pixel.</summary>
internal sealed class GlyphMask(Rectangle area, byte[] coverage)
{
    public static readonly GlyphMask Empty = new(default, []);

    public int Left => area.X;
    public int Top => area.Y;
    public int Width => area.Width;
    public int Height => area.Height;
    public byte[] Coverage { get; } = coverage;
    public long Bytes => Coverage.Length + 64L;
}

/// <summary>A glyph of a face at a device size, at a sub-pixel phase in steps of the rasterizer's grid.</summary>
internal readonly record struct GlyphRasterKey(Font Font, ushort GlyphId, float Scale, byte PhaseX, byte PhaseY)
{
    public GlyphOutlineKey Outline => new(Font, GlyphId);

    public bool Equals(GlyphRasterKey other)
        => ReferenceEquals(Font, other.Font) && GlyphId == other.GlyphId && Scale == other.Scale
            && PhaseX == other.PhaseX && PhaseY == other.PhaseY;

    public override int GetHashCode()
        => HashCode.Combine(RuntimeHelpers.GetHashCode(Font), GlyphId, Scale, PhaseX, PhaseY);
}

internal readonly record struct GlyphOutlineKey(Font Font, ushort GlyphId)
{
    public bool Equals(GlyphOutlineKey other)
        => ReferenceEquals(Font, other.Font) && GlyphId == other.GlyphId;

    public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Font), GlyphId);
}

/// <summary>Glyph outlines and coverage masks a painter keeps across frames.</summary>
internal sealed class GlyphRasterCache
{
    public const long DefaultBudgetBytes = 32L * 1024 * 1024;
    public const int Grid = 256;

    private const int MaxOutlines = 16384;

    private static readonly Tag[] ColorTables = [Tag.Parse("COLR"), Tag.Parse("sbix"), Tag.Parse("CBDT"), Tag.Parse("SVG ")];

    private readonly long _budgetBytes;
    private readonly object _gate = new();
    private readonly Dictionary<GlyphRasterKey, Entry> _masks = [];
    private readonly Dictionary<GlyphOutlineKey, VectorPath> _outlines = [];
    private readonly ConditionalWeakTable<Font, StrongBox<bool>> _colored = new();
    private long _bytes;
    private long _clock;

    public GlyphRasterCache(long budgetBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budgetBytes);
        _budgetBytes = budgetBytes;
    }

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

    /// <summary>Color and bitmap glyphs can paint layers that a coverage mask cannot hold.</summary>
    public bool IsColored(Font font)
        => _colored.GetValue(font, static f =>
        {
            foreach (var table in ColorTables)
            {
                if (f.FontMetrics.TryGetTableData(table, out _))
                {
                    return new StrongBox<bool>(true);
                }
            }

            return new StrongBox<bool>(false);
        }).Value;

    public void GetMasks(ReadOnlySpan<GlyphRasterKey> keys, Span<GlyphMask> masks)
    {
        lock (_gate)
        {
            var stamp = ++_clock;
            for (var i = 0; i < keys.Length; i++)
            {
                var key = keys[i];
                if (_masks.TryGetValue(key, out var entry))
                {
                    entry.LastUse = stamp;
                    masks[i] = entry.Mask;
                    continue;
                }

                var mask = Rasterize(key, OutlineLocked(key.Outline));
                masks[i] = mask;
                if (mask.Bytes <= _budgetBytes)
                {
                    _masks.Add(key, new Entry(mask) { LastUse = stamp });
                    _bytes += mask.Bytes;
                }
            }

            if (_bytes > _budgetBytes)
            {
                EvictLocked();
            }
        }
    }

    private VectorPath OutlineLocked(GlyphOutlineKey key)
    {
        if (_outlines.TryGetValue(key, out var outline))
        {
            return outline;
        }

        if (_outlines.Count >= MaxOutlines)
        {
            _outlines.Clear();
        }

        outline = TextPathRenderer.Outline(key.Font, key.GlyphId);
        _outlines[key] = outline;
        return outline;
    }

    private static GlyphMask Rasterize(GlyphRasterKey key, VectorPath outline)
    {
        if (outline.Commands.IsEmpty)
        {
            return GlyphMask.Empty;
        }

        // Rasterize at the phase alone so whole-pixel translations never affect coverage.
        var dx = key.PhaseX / (float)Grid;
        var dy = key.PhaseY / (float)Grid;
        var bounds = outline.Bounds;
        var left = (int)MathF.Floor((bounds.Left * key.Scale) + dx);
        var top = (int)MathF.Floor((bounds.Top * key.Scale) + dy);
        var right = (int)MathF.Ceiling((bounds.Right * key.Scale) + dx);
        var bottom = (int)MathF.Ceiling((bounds.Bottom * key.Scale) + dy);
        var area = new Rectangle(left, top, right - left, bottom - top);
        var transform = Matrix4x4.CreateScale(key.Scale) * Matrix4x4.CreateTranslation(dx, dy, 0);
        return new GlyphMask(area, VelloRaster.Fill(outline, transform, IntersectionRule.NonZero, area));
    }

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
