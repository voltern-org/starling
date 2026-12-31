// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Starling.Layout.Text;

namespace Starling.Paint;

// The shaper applies each feature by tag. For selectors above one, give it
// a face with the chosen glyph first in each alternate set. The original GSUB
// table and face stay immutable.
internal sealed partial class OpenTypeAlternates
{
    private const uint Gsub = 0x47535542;
    private const int MaxVariants = 8;
    private const int MaxBytes = 32 * 1024 * 1024;
    private static readonly ConditionalWeakTable<FontFaceHandle, OpenTypeAlternates> s_variants = new();

    private sealed record Variant(uint[] Settings, byte[] Table, FontFaceHandle Face, int Size);

    private readonly Lock _gate = new();
    private readonly List<Variant> _variants = [];
    private int _bytes;

    internal static FontFaceHandle Select(FontFaceHandle face, ImmutableArray<FontFeature> features)
    {
        var count = 0;
        foreach (var feature in features)
        {
            if (feature.Index > 1)
            {
                count++;
            }
        }

        if (count == 0)
        {
            return face;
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

        Sort(settings);
        var cache = s_variants.GetValue(face, static _ => new OpenTypeAlternates());
        lock (cache._gate)
        {
            try
            {
                return cache.Lookup(face, settings) ?? face;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return face;
            }
        }
    }

    // The Blood kernel reads tag pairs in sorted order.
    private static void Sort(uint[] settings)
    {
        for (var i = 2; i < settings.Length; i += 2)
        {
            var tag = settings[i];
            var index = settings[i + 1];
            var j = i - 2;
            while (j >= 0 && settings[j] > tag)
            {
                settings[j + 2] = settings[j];
                settings[j + 3] = settings[j + 1];
                j -= 2;
            }
            settings[j + 2] = tag;
            settings[j + 3] = index;
        }
    }

    private FontFaceHandle? Lookup(FontFaceHandle face, uint[] settings)
    {
        foreach (var item in _variants)
        {
            if (settings.AsSpan().SequenceEqual(item.Settings))
            {
                return item.Face;
            }
        }

        if (face.Data is not { } bytes
            || SfntFaces.ReadTable(bytes, Gsub) is not { Length: >= 10 and <= MaxBytes } original)
        {
            return null;
        }

        var table = original.ToArray();
        if (!SelectGlyphs(original, settings, table) || original.AsSpan().SequenceEqual(table))
        {
            return null;
        }

        // Different unsupported selectors can produce the same glyph table.
        foreach (var item in _variants)
        {
            if (table.AsSpan().SequenceEqual(item.Table))
            {
                return item.Face;
            }
        }

        using var stream = new MemoryStream(bytes, writable: false);
        if (SfntFaces.WithTable(stream, Gsub, table) is not { } data)
        {
            return null;
        }

        var updated = face.WithData(data);
        var size = data.Length + table.Length + (settings.Length * sizeof(uint));
        if (size <= MaxBytes)
        {
            while (_variants.Count >= MaxVariants || _bytes + size > MaxBytes)
            {
                _bytes -= _variants[0].Size;
                _variants.RemoveAt(0);
            }

            _variants.Add(new Variant(settings, table, updated, size));
            _bytes += size;
        }
        return updated;
    }

    private static bool SelectGlyphs(ReadOnlySpan<byte> original, ReadOnlySpan<uint> settings, Span<byte> copy)
    {
#if STARLING_BLOOD_ENGINE
        var applied = Starling.Codecs.BloodNative.FontAlternates(original, settings, copy);
        if (applied != 0)
        {
            return applied == 1;
        }
#endif
        return new Selector(original, copy).Select(settings);
    }
}
