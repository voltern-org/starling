// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;

using Starling.Css.FontFace;

namespace Starling.Paint;

internal sealed class Font
{
    private readonly Func<int, Font?> _fallback;
    private readonly List<FontFaceHandle>? _earlier;

    internal Font(FontFaceHandle face, float size, Func<int, Font?> fallback, List<FontFaceHandle>? earlier)
    {
        Face = face;
        Size = size;
        RequestedSize = size;
        _fallback = fallback;
        _earlier = earlier;
        Data = face.Data ?? throw new InvalidOperationException("Font not loaded.");
    }

    public FontFaceHandle Face { get; }

    public byte[] Data { get; }
    public float Size { get; }
    public float RequestedSize { get; init; }
    public FontFaceMetrics? DescriptorMetrics { get; init; }
    public required bool SyntheticBold { get; init; }
    public required bool SyntheticItalic { get; init; }
    public required (uint Tag, float Value)[] Variations { get; init; }
    public uint[] FeatureSettings { get; init; } = [];
    public string LanguageName { get; init; } = "";
    public byte[] LanguageBytes { get; init; } = [];
    public SfntMetrics FontMetrics => Face.Source.Metrics;

    public Font Fallback(int codePoint)
    {
        if (_earlier is not null)
        {
            foreach (var candidate in _earlier)
            {
                if (candidate.HasGlyph(codePoint))
                {
                    return _fallback(codePoint) ?? this;
                }
            }
        }

        return Face.HasGlyph(codePoint) ? this : _fallback(codePoint) ?? this;
    }

    internal Font WithSize(float size) => new(Face, size, _fallback, _earlier)
    {
        DescriptorMetrics = DescriptorMetrics,
        SyntheticBold = SyntheticBold,
        SyntheticItalic = SyntheticItalic,
        Variations = Variations,
        FeatureSettings = FeatureSettings,
        LanguageName = LanguageName,
        LanguageBytes = LanguageBytes,
        RequestedSize = RequestedSize,
    };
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
    public int CapHeight { get; }
    public int IdeographicOver { get; private set; } = int.MinValue;
    public int IdeographicUnder { get; private set; } = int.MinValue;
    public int IdeographicInkOver { get; private set; } = int.MinValue;
    public int IdeographicInkUnder { get; private set; } = int.MinValue;
    public int RomanBaseline { get; private set; } = int.MinValue;

    public SfntMetrics(ReadOnlySpan<byte> head, ReadOnlySpan<byte> hhea, ReadOnlySpan<byte> os2, ReadOnlySpan<byte> post,
        ReadOnlySpan<byte> baseTable = default)
    {
        UnitsPerEm = Read(head, 18);
        MaxCharWidth = Read(head, 40) - Read(head, 36);
        AverageCharWidth = Read(os2, 2);
        XHeight = Read(os2, 0) >= 2 ? Read(os2, 86) : 0;
        CapHeight = Read(os2, 0) >= 2 ? Read(os2, 88) : 0;
        StrikeoutPosition = Read(os2, 28);
        StrikeoutSize = Read(os2, 26);
        UnderlinePosition = Read(post, 8);
        UnderlineThickness = Read(post, 10);

        // OpenType OS/2.fsSelection bit 7 requests typographic line metrics.
        HorizontalMetrics = os2.Length >= 74 && (Read(os2, 62) & 0x80) != 0
            ? (Read(os2, 68), Read(os2, 70), Read(os2, 72))
            : (Read(hhea, 4), Read(hhea, 6), Read(hhea, 8));
        ReadBaselines(baseTable);
    }

    // OpenType BASE §4.2 horizontal axis: icfb/icft are the ideographic ink
    // edges and ideo/idtp the ideographic em-box edges, in design units.
    private void ReadBaselines(ReadOnlySpan<byte> table)
    {
        if (table.Length < 8)
        {
            return;
        }

        var axisOffset = BinaryPrimitives.ReadUInt16BigEndian(table[4..]);
        if (axisOffset == 0 || axisOffset + 4 > table.Length)
        {
            return;
        }

        var axis = table[axisOffset..];
        var tagListOffset = BinaryPrimitives.ReadUInt16BigEndian(axis);
        var scriptListOffset = BinaryPrimitives.ReadUInt16BigEndian(axis[2..]);
        if (tagListOffset == 0 || scriptListOffset == 0 || axisOffset + tagListOffset + 2 > table.Length
            || axisOffset + scriptListOffset + 2 > table.Length)
        {
            return;
        }

        var tagList = table[(axisOffset + tagListOffset)..];
        var tagCount = BinaryPrimitives.ReadUInt16BigEndian(tagList);
        if (2 + (tagCount * 4) > tagList.Length)
        {
            return;
        }

        var scriptList = table[(axisOffset + scriptListOffset)..];
        var scriptCount = BinaryPrimitives.ReadUInt16BigEndian(scriptList);
        for (var s = 0; s < scriptCount; s++)
        {
            var record = 2 + (s * 6);
            if (record + 6 > scriptList.Length)
            {
                return;
            }

            var scriptOffset = BinaryPrimitives.ReadUInt16BigEndian(scriptList[(record + 4)..]);
            if (scriptOffset + 6 > scriptList.Length)
            {
                continue;
            }

            var script = scriptList[scriptOffset..];
            var valuesOffset = BinaryPrimitives.ReadUInt16BigEndian(script);
            if (valuesOffset == 0 || valuesOffset + 4 > script.Length)
            {
                continue;
            }

            var values = script[valuesOffset..];
            var coordCount = BinaryPrimitives.ReadUInt16BigEndian(values[2..]);
            if (4 + (coordCount * 2) > values.Length)
            {
                continue;
            }

            for (var c = 0; c < coordCount && c < tagCount; c++)
            {
                var coordOffset = BinaryPrimitives.ReadUInt16BigEndian(values[(4 + (c * 2))..]);
                if (coordOffset + 4 > values.Length)
                {
                    continue;
                }

                var coordinate = BinaryPrimitives.ReadInt16BigEndian(values[(coordOffset + 2)..]);
                switch (BinaryPrimitives.ReadUInt32BigEndian(tagList[(2 + (c * 4))..]))
                {
                    case 0x69647470: // idtp
                        IdeographicOver = coordinate;
                        break;
                    case 0x6964656F: // ideo
                        IdeographicUnder = coordinate;
                        break;
                    case 0x69636674: // icft
                        IdeographicInkOver = coordinate;
                        break;
                    case 0x69636662: // icfb
                        IdeographicInkUnder = coordinate;
                        break;
                    case 0x726F6D6E: // romn
                        RomanBaseline = coordinate;
                        break;
                }
            }

            return;
        }
    }

    private static int Read(ReadOnlySpan<byte> table, int offset) =>
        table.Length >= offset + 2 ? BinaryPrimitives.ReadInt16BigEndian(table[offset..]) : 0;
}
