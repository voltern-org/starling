// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;
using System.Text;
using SixLabors.ImageSharp.Metadata.Profiles.Icc;
using Starling.Common.Image;
using Starling.Css.Values;

namespace Starling.Paint.Canvas;

/// <summary>ICC.1 §§7–10. Matrix and transfer curve profiles for the
/// canvas RGB color spaces. Profile coordinates use the D50 white point.</summary>
internal static class CanvasColorProfile
{
    private static readonly byte[][] Profiles =
    [
        Create(false, false), Create(false, true),
        Create(true, false), Create(true, true),
    ];

    internal static IccProfile For(RgbPixelFormat format)
    {
        int index = (format.DisplayP3 ? 2 : 0) + (format.Linear ? 1 : 0);
        return new IccProfile(Profiles[index]);
    }

    private static byte[] Create(bool p3, bool linear)
    {
        const int count = 10;
        var bytes = new byte[768];
        int data = 132 + 12 * count;
        int entry = 132;
        Write(bytes, 8, 0x04400000);
        "mntrRGB XYZ "u8.CopyTo(bytes.AsSpan(12));
        // Date of the profile definition. Repeated encodes are deterministic.
        Write(bytes, 24, (2026 << 16) | 12);
        Write(bytes, 28, 31 << 16);
        "acsp"u8.CopyTo(bytes.AsSpan(36));
        Write(bytes, 64, 1);
        WhitePoint(bytes.AsSpan(68));
        Write(bytes, 128, count);

        string name = (p3 ? "Display P3" : "sRGB") + (linear ? " Linear" : "");
        WriteText("desc"u8, name);
        WriteText("cprt"u8, "Apache-2.0");
        WhitePoint(Tag("wtpt"u8, "XYZ "u8, 20));
        var adaptation = Tag("chad"u8, "sf32"u8, 44);
        for (int column = 0; column < 3; column++)
        {
            var (x, y, z) = ColorConversion.XyzD65ToXyzD50(column == 0 ? 1 : 0, column == 1 ? 1 : 0, column == 2 ? 1 : 0);
            Fixed(adaptation, column * 4, x);
            Fixed(adaptation, column * 4 + 12, y);
            Fixed(adaptation, column * 4 + 24, z);
        }

        WritePrimary("rXYZ"u8, 1, 0, 0);
        WritePrimary("gXYZ"u8, 0, 1, 0);
        WritePrimary("bXYZ"u8, 0, 0, 1);
        WriteCurve("rTRC"u8);
        WriteCurve("gTRC"u8);
        WriteCurve("bTRC"u8);
        Write(bytes, 0, data);
        return bytes[..data];

        Span<byte> Tag(ReadOnlySpan<byte> key, ReadOnlySpan<byte> type, int length)
        {
            key.CopyTo(bytes.AsSpan(entry));
            Write(bytes, entry + 4, data);
            Write(bytes, entry + 8, length);
            entry += 12;
            var body = bytes.AsSpan(data, length);
            type.CopyTo(body);
            data += (length + 3) & ~3;
            return body[8..];
        }

        void WriteText(ReadOnlySpan<byte> key, string text)
        {
            var tag = Tag(key, "mluc"u8, 28 + text.Length * 2);
            Write(tag, 0, 1);
            Write(tag, 4, 12);
            "enUS"u8.CopyTo(tag[8..]);
            Write(tag, 12, text.Length * 2);
            Write(tag, 16, 28);
            Encoding.BigEndianUnicode.GetBytes(text, tag[20..]);
        }

        void WritePrimary(ReadOnlySpan<byte> key, double r, double g, double b)
        {
            var (x, y, z) = ColorConversion.ToXyzD65(p3 ? ColorSpace.DisplayP3Linear : ColorSpace.SrgbLinear, r, g, b);
            var xyz = ColorConversion.XyzD65ToXyzD50(x, y, z);
            var tag = Tag(key, "XYZ "u8, 20);
            Fixed(tag, 0, xyz.X);
            Fixed(tag, 4, xyz.Y);
            Fixed(tag, 8, xyz.Z);
        }

        void WriteCurve(ReadOnlySpan<byte> key)
        {
            var tag = Tag(key, "para"u8, linear ? 16 : 32);
            if (linear)
            {
                Fixed(tag, 4, 1);
                return;
            }

            Write(tag, 0, 3 << 16);
            Fixed(tag, 4, 2.4);
            Fixed(tag, 8, 1 / 1.055);
            Fixed(tag, 12, 0.055 / 1.055);
            Fixed(tag, 16, 1 / 12.92);
            Fixed(tag, 20, 0.04045);
        }
    }

    private static void WhitePoint(Span<byte> target)
    {
        Write(target, 0, 0xf6d6);
        Write(target, 4, 0x10000);
        Write(target, 8, 0xd32d);
    }

    private static void Write(Span<byte> bytes, int offset, int value) =>
        BinaryPrimitives.WriteInt32BigEndian(bytes[offset..], value);

    private static void Fixed(Span<byte> bytes, int offset, double value) =>
        Write(bytes, offset, (int)Math.Round(value * 65536));
}
