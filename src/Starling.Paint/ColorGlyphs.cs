// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;

namespace Starling.Paint;

internal sealed class ColorGlyphs
{
    internal readonly record struct Layer(IPathCollection Paths, Brush Fill);

    private static readonly ConditionalWeakTable<byte[], ColorGlyphs> s_faces = new();
    private readonly ReadOnlyMemory<byte> _bases;
    private readonly ReadOnlyMemory<byte> _layers;
    private readonly ReadOnlyMemory<byte> _palette;
    private readonly int _glyphCount;

    private ColorGlyphs(byte[] data)
    {
        var colr = Table(data, "COLR"u8);
        if (colr.Length < 14 || U16(colr.Span, 0) > 1)
        {
            return;
        }

        var cpal = Table(data, "CPAL"u8);
        var maxp = Table(data, "maxp"u8);
        if (cpal.Length < 14 || U16(cpal.Span, 0) > 1 || maxp.Length < 6)
        {
            return;
        }

        // OpenType COLR v1 keeps the v0 base and layer arrays for older readers.
        var header = U16(colr.Span, 0) == 0 ? 14 : 34;
        var bases = Records(colr, 4, header, U16(colr.Span, 2) * 6);
        var layers = Records(colr, 8, header, U16(colr.Span, 12) * 4);
        var palettes = U16(cpal.Span, 4);
        var entries = U16(cpal.Span, 2);
        var first = U16(cpal.Span, 12);
        var paletteHeader = 12 + palettes * 2 + (U16(cpal.Span, 0) == 1 ? 12 : 0);
        var colors = Records(cpal, 8, paletteHeader, U16(cpal.Span, 6) * 4);
        if (bases.IsEmpty || layers.IsEmpty || palettes == 0 || entries == 0 || first + entries > colors.Length / 4)
        {
            return;
        }

        _glyphCount = U16(maxp.Span, 4);
        _palette = colors.Slice(first * 4, entries * 4);
        _bases = bases;
        _layers = layers;
    }

    private static ColorGlyphs For(Font font) => s_faces.GetValue(font.Data, static data => new ColorGlyphs(data));

    internal static bool HasLayers(ImageSharpShapedRun run)
    {
        foreach (var face in run.Faces)
        {
            var colors = For(face);
            if (colors._bases.IsEmpty)
            {
                continue;
            }

            foreach (var glyph in run.PaintGlyphs)
            {
                if (ReferenceEquals(run.Faces[glyph.Face], face) && !colors.Lookup(glyph.GlyphId).IsEmpty)
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static Layer[] PaintLayers(Font font, ushort glyphId, Vector2 origin, Brush foreground)
    {
        var colors = For(font);
        var records = colors.Lookup(glyphId);
        if (!records.IsEmpty)
        {
            var layers = new Layer[records.Length / 4];
            for (var i = 0; i < layers.Length; i++)
            {
                var index = U16(records, i * 4 + 2);
                var fill = foreground;
                if (index != ushort.MaxValue)
                {
                    var bgra = colors._palette.Span[(index * 4)..];
                    fill = Brushes.Solid(Color.FromPixel(new Rgba32(bgra[2], bgra[1], bgra[0], bgra[3])));
                }

                layers[i] = new Layer(BloodFonts.Paths(font, U16(records, i * 4), origin), fill);
            }

            return layers;
        }

        return [new Layer(BloodFonts.Paths(font, glyphId, origin), foreground)];
    }

    private ReadOnlySpan<byte> Lookup(ushort glyphId)
    {
        var bases = _bases.Span;
        var low = 0;
        var high = bases.Length / 6;
        while (low < high)
        {
            var mid = (low + high) / 2;
            var record = bases[(mid * 6)..];
            var id = U16(record, 0);
            if (id < glyphId)
            {
                low = mid + 1;
            }
            else if (id > glyphId)
            {
                high = mid;
            }
            else
            {
                var first = U16(record, 2);
                var count = U16(record, 4);
                if (id >= _glyphCount || first + count > _layers.Length / 4)
                {
                    return [];
                }

                var layers = _layers.Span.Slice(first * 4, count * 4);
                for (var i = 0; i < layers.Length; i += 4)
                {
                    var index = U16(layers, i + 2);
                    if (U16(layers, i) >= _glyphCount || (index != ushort.MaxValue && index >= _palette.Length / 4))
                    {
                        return [];
                    }
                }

                return layers;
            }
        }

        return [];
    }

    private static ReadOnlyMemory<byte> Table(byte[] data, ReadOnlySpan<byte> tag)
    {
        if (data.Length < 12 || U16(data, 4) > (data.Length - 12) / 16)
        {
            return default;
        }

        var end = 12 + U16(data, 4) * 16;
        for (var i = 12; i < end; i += 16)
        {
            if (data.AsSpan(i, 4).SequenceEqual(tag))
            {
                var length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(i + 12));
                return Records(data, i + 8, end, length);
            }
        }

        return default;
    }

    private static ReadOnlyMemory<byte> Records(ReadOnlyMemory<byte> table, int field, int header, int length)
    {
        var offset = BinaryPrimitives.ReadInt32BigEndian(table.Span[field..]);
        return offset >= header && length > 0 && length <= table.Length - offset ? table.Slice(offset, length) : default;
    }

    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
}
