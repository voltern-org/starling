// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using SixLabors.Fonts;
using Starling.Layout.Text;

namespace Starling.Paint;

// SixLabors enables each feature by tag. For selectors above one, give
// the shaper a face with the chosen glyph first in each alternate set.
// The original GSUB table and the registered face stay immutable.
internal sealed partial class OpenTypeAlternates
{
    private const uint Gsub = 0x47535542;
    private const int MaxVariants = 8;
    private const int MaxBytes = 32 * 1024 * 1024;
    private static readonly ConditionalWeakTable<FontMetrics, OpenTypeAlternates> s_variants = new();

    private sealed record Variant(uint[] Settings, byte[] Table, FontFamily Family, int Size);

    private readonly Lock _gate = new();
    private readonly List<Variant> _variants = [];
    private int _bytes;

    internal static FontFamily Select(FontFaceHandle face, FontFamily family, FontStyle style, ImmutableArray<FontFeature> features)
    {
        var count = 0;
        foreach (var feature in features)
        {
            if (feature.Index > 1)
            {
                count++;
            }
        }

        if (count == 0 || !family.TryGetMetrics(style, out var metrics))
        {
            return family;
        }

        var settings = new uint[count * 2];
        var i = 0;
        foreach (var feature in features)
        {
            if (feature.Index > 1)
            {
                settings[i++] = feature.Tag;
                settings[i++] = feature.Index;
            }
        }

        var cache = s_variants.GetValue(metrics, static _ => new OpenTypeAlternates());
        lock (cache._gate)
        {
            try
            {
                return cache.Lookup(face, metrics, style, settings) ?? family;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A file-backed family can become unavailable after matching.
                return family;
            }
        }
    }

    private FontFamily? Lookup(FontFaceHandle face, FontMetrics metrics, FontStyle style, uint[] settings)
    {
        foreach (var item in _variants)
        {
            if (settings.AsSpan().SequenceEqual(item.Settings))
            {
                return item.Family;
            }
        }

        if (!metrics.TryGetTableData(Gsub, out var source) || source.Length is < 10 or > MaxBytes)
        {
            return null;
        }

        var table = source.ToArray();
        if (!SelectGlyphs(source.Span, settings, table) || source.Span.SequenceEqual(table))
        {
            return null;
        }

        // Different unsupported selectors can produce the same glyph table.
        foreach (var item in _variants)
        {
            if (table.AsSpan().SequenceEqual(item.Table))
            {
                return item.Family;
            }
        }

        using var stream = metrics.OpenStream();
        if (SfntFaces.WithTable(stream, Gsub, table) is not { } data
            || !FontFaceHandle.FromBytes(face.Traits, face.UnicodeRange, data).TryGetFamily(out var family, out var own)
            || own != style)
        {
            return null;
        }

        var size = data.Length + table.Length + settings.Length * sizeof(uint);
        if (size <= MaxBytes)
        {
            while (_variants.Count >= MaxVariants || _bytes + size > MaxBytes)
            {
                _bytes -= _variants[0].Size;
                _variants.RemoveAt(0);
            }

            _variants.Add(new Variant(settings, table, family, size));
            _bytes += size;
        }
        return family;
    }

    private static bool SelectGlyphs(ReadOnlySpan<byte> source, ReadOnlySpan<uint> settings, Span<byte> copy)
    {
#if STARLING_BLOOD_ENGINE
        var applied = Starling.Codecs.BloodNative.FontAlternates(source, settings, copy);
        if (applied != 0)
        {
            return applied == 1;
        }
#endif
        return new Selector(source, copy).Select(settings);
    }
}
