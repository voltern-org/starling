// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Collections.Frozen;
using Starling.Paint.Vello;

namespace Starling.Paint;

/// <summary>A single sfnt face at a CSS pixel size. Metrics are signed design units.</summary>
internal sealed class Font
{
    private readonly float[] _metrics;

    internal Font(FontSource source, float size, IReadOnlyDictionary<string, float> variations)
    {
        Source = source;
        Size = size;
        Variations = variations;
        _metrics = source.Metrics;
        if (variations.Count != 0)
        {
            var axes = source.Description.Axes;
            var values = new float[axes.Length];
            for (var i = 0; i < axes.Length; i++)
            {
                values[i] = variations.GetValueOrDefault(axes[i].Tag, axes[i].Default);
            }

            _metrics = source.ReadMetrics(values);
        }
    }

    public static Font FromBytes(byte[] bytes, float size) =>
        new(FontSource.Decode(bytes), size, FrozenDictionary<string, float>.Empty);

    internal FontSource Source { get; }
    internal Func<int, Font?>? Fallback { get; init; }
    public byte[] Data => Source.Data;
    public string FamilyName => Source.Description.Names.Family;
    public float Size { get; }
    public bool SyntheticBold { get; init; }
    public bool SyntheticOblique { get; init; }
    public IReadOnlyDictionary<string, float> Variations { get; }
    public float UnitsPerEm => _metrics[0];
    public float Ascender => _metrics[1];
    public float Descender => _metrics[2];
    public float LineGap => _metrics[3];
    public float XHeight => _metrics[4];
    public float UnderlinePosition => _metrics[5];
    public float UnderlineThickness => _metrics[6];
    public float StrikeoutPosition => _metrics[7];

    public Font Resolve(int codePoint) => Fallback?.Invoke(codePoint) ?? this;

    public ReadOnlyMemory<byte> Table(string tag)
    {
        if (tag.Length != 4)
        {
            return default;
        }

        var key = ((uint)tag[0] << 24) | ((uint)tag[1] << 16) | ((uint)tag[2] << 8) | tag[3];
        var count = BinaryPrimitives.ReadUInt16BigEndian(Data.AsSpan(4));
        for (var i = 0; i < count; i++)
        {
            var entry = Data.AsSpan(12 + (16 * i));
            if (BinaryPrimitives.ReadUInt32BigEndian(entry) == key)
            {
                return Data.AsMemory(BinaryPrimitives.ReadInt32BigEndian(entry[8..]), BinaryPrimitives.ReadInt32BigEndian(entry[12..]));
            }
        }

        return default;
    }
}

internal sealed class FontSource
{
    private FontSource(byte[] data, SfntFaces.Description description)
    {
        Data = data;
        Description = description;
        Metrics = ReadMetrics([]);
    }

    public byte[] Data { get; }
    public SfntFaces.Description Description { get; }
    public float[] Metrics { get; }

    public static FontSource Decode(byte[] bytes)
    {
        var data = Woff2Decoder.IsWoff2(bytes) ? Woff2Decoder.Decode(bytes)
            : bytes.AsSpan().StartsWith("wOFF"u8) ? Woff2Decoder.DecodeWoff(bytes) : bytes;
        using var stream = new MemoryStream(data, writable: false);
        if (data.AsSpan().StartsWith("ttcf"u8) || SfntFaces.ReadFaces(stream) is not [{ } description])
        {
            throw new InvalidDataException("Expected one OpenType face.");
        }

        return new FontSource(data, description);
    }

    public float[] ReadMetrics(ReadOnlySpan<float> values)
    {
        var metrics = new float[8];
        if (VelloNative.FontMetrics(Data, (nuint)Data.Length, values, (nuint)values.Length, metrics) == 0)
        {
            throw new InvalidDataException("Unreadable OpenType face.");
        }

        return metrics;
    }

    public bool HasGlyph(int codePoint) => VelloNative.FontGlyph(Data, (nuint)Data.Length, codePoint) != 0;
}
