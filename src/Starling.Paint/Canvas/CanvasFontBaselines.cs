// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Starling.Paint.Canvas;

/// <summary>Default horizontal OpenType BASE coordinates in design units.</summary>
internal sealed record CanvasFontBaselines(double Roman, double Hanging, double Ideographic)
{
    private const uint Base = 0x42415345;
    private static readonly ConditionalWeakTable<FontFaceHandle, CanvasFontBaselines> s_cache = new();
    private static readonly CanvasFontBaselines Missing = new(double.NaN, double.NaN, double.NaN);

    internal static CanvasFontBaselines For(Font font) =>
        s_cache.GetValue(font.Face, static face =>
            face.Data is { } data && SfntFaces.ReadTable(data, Base) is { Length: > 0 } table ? Read(table) : Missing);

    internal static CanvasFontBaselines Read(ReadOnlySpan<byte> table)
    {
#if STARLING_BLOOD_ENGINE
        Span<double> coordinates = stackalloc double[3];
        if (Starling.Codecs.BloodNative.TryCanvasFontTable(table, coordinates))
        {
            return new(coordinates[0], coordinates[1], coordinates[2]);
        }
#endif
        if (table.Length < 8 || U16(table, 0) != 1 || U16(table, 2) > 1)
        {
            return Missing;
        }

        var axis = U16(table, 4);
        if (axis < 8 + 4 * U16(table, 2) || axis + 4 > table.Length)
        {
            return Missing;
        }

        var tags = axis + U16(table, axis);
        var scripts = axis + U16(table, axis + 2);
        if (tags < axis + 4 || scripts < axis + 4 || tags + 2 > table.Length || scripts + 2 > table.Length)
        {
            return Missing;
        }

        var count = U16(table, tags);
        var records = U16(table, scripts);
        if (count == 0 || records == 0 || tags + 2 + 4 * count > table.Length || scripts + 2 + 6 * records > table.Length)
        {
            return Missing;
        }

        // Prefer the default script and fall back to Latin or the first entry.
        var chosen = scripts + 2;
        for (var i = 0; i < records; i++)
        {
            var at = scripts + 2 + 6 * i;
            var tag = table.Slice(at, 4);
            if (tag.SequenceEqual("DFLT"u8))
            {
                chosen = at;
                break;
            }
            if (tag.SequenceEqual("latn"u8))
            {
                chosen = at;
            }
        }

        var script = scripts + U16(table, chosen + 4);
        if (script < scripts + 2 + 6 * records || script + 6 > table.Length)
        {
            return Missing;
        }

        var values = script + U16(table, script);
        if (values < script + 6 + 6 * U16(table, script + 4) || values + 4 + 2 * count > table.Length
            || U16(table, values) >= count || U16(table, values + 2) != count)
        {
            return Missing;
        }

        double roman = double.NaN, hanging = double.NaN, ideographic = double.NaN;
        for (var i = 0; i < count; i++)
        {
            var position = values + U16(table, values + 4 + 2 * i);
            if (position < values + 4 + 2 * count || position + 4 > table.Length)
            {
                return Missing;
            }

            var format = U16(table, position);
            if (format is < 1 or > 3 || (format == 2 && position + 8 > table.Length)
                || (format == 3 && position + 6 > table.Length))
            {
                return Missing;
            }

            var coordinate = BinaryPrimitives.ReadInt16BigEndian(table[(position + 2)..]);
            switch (table.Slice(tags + 2 + 4 * i, 4))
            {
                case var tag when tag.SequenceEqual("romn"u8): roman = coordinate; break;
                case var tag when tag.SequenceEqual("hang"u8): hanging = coordinate; break;
                case var tag when tag.SequenceEqual("ideo"u8): ideographic = coordinate; break;
            }
        }

        return new(roman, hanging, ideographic);
    }

    private static ushort U16(ReadOnlySpan<byte> table, int offset) => BinaryPrimitives.ReadUInt16BigEndian(table[offset..]);
}
