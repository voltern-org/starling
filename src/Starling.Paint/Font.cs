// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;

using Starling.Css.FontFace;

namespace Starling.Paint;

internal sealed class Font(FontFaceHandle face, float size, Func<int, Font?> fallback, List<FontFaceHandle>? earlier)
{
    public byte[] Data { get; } = face.Data ?? throw new InvalidOperationException("Font not loaded.");
    public float Size { get; } = size;
    public FontFaceMetrics? DescriptorMetrics { get; init; }
    public required bool SyntheticBold { get; init; }
    public required bool SyntheticItalic { get; init; }
    public required (uint Tag, float Value)[] Variations { get; init; }
    public SfntMetrics FontMetrics => face.Source.Metrics;

    public Font Fallback(int codePoint)
    {
        if (earlier is not null)
        {
            foreach (var candidate in earlier)
            {
                if (candidate.HasGlyph(codePoint))
                {
                    return fallback(codePoint) ?? this;
                }
            }
        }

        return face.HasGlyph(codePoint) ? this : fallback(codePoint) ?? this;
    }
}

internal sealed class SfntMetrics
{
    public int UnitsPerEm { get; }
    public (int Ascender, int Descender, int LineGap) HorizontalMetrics { get; }
    public int XHeight { get; }
    public int UnderlinePosition { get; }
    public int UnderlineThickness { get; }
    public int StrikeoutPosition { get; }
    public int StrikeoutSize { get; }
    public int AverageCharWidth { get; }
    public int MaxCharWidth { get; }

    public SfntMetrics(ReadOnlySpan<byte> head, ReadOnlySpan<byte> hhea, ReadOnlySpan<byte> os2, ReadOnlySpan<byte> post)
    {
        UnitsPerEm = Read(head, 18);
        MaxCharWidth = Read(head, 40) - Read(head, 36);
        AverageCharWidth = Read(os2, 2);
        XHeight = Read(os2, 0) >= 2 ? Read(os2, 86) : 0;
        StrikeoutPosition = Read(os2, 28);
        StrikeoutSize = Read(os2, 26);
        UnderlinePosition = Read(post, 8);
        UnderlineThickness = Read(post, 10);

        // OpenType OS/2.fsSelection bit 7 requests typographic line metrics.
        HorizontalMetrics = os2.Length >= 74 && (Read(os2, 62) & 0x80) != 0
            ? (Read(os2, 68), Read(os2, 70), Read(os2, 72))
            : (Read(hhea, 4), Read(hhea, 6), Read(hhea, 8));
    }

    private static int Read(ReadOnlySpan<byte> table, int offset) =>
        table.Length >= offset + 2 ? BinaryPrimitives.ReadInt16BigEndian(table[offset..]) : 0;
}
