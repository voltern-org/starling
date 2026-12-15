// SPDX-License-Identifier: Apache-2.0
using System.Buffers.Binary;

namespace Starling.Html.WebGL;

/// <summary>
/// Decodes the S3TC (DXT1, DXT3, DXT5) block formats of
/// EXT_texture_compression_s3tc and EXT_texture_compression_s3tc_srgb into
/// RGBA8. sRGB formats decode the same bytes; sampling linearizes them.
/// </summary>
internal static class S3tc
{
    public const int RgbDxt1 = 0x83F0;
    public const int RgbaDxt1 = 0x83F1;
    public const int RgbaDxt3 = 0x83F2;
    public const int RgbaDxt5 = 0x83F3;
    public const int SrgbDxt1 = 0x8C4C;
    public const int SrgbAlphaDxt1 = 0x8C4D;
    public const int SrgbAlphaDxt3 = 0x8C4E;
    public const int SrgbAlphaDxt5 = 0x8C4F;

    public static bool IsLinearFormat(int format) => format is >= RgbDxt1 and <= RgbaDxt5;

    public static bool IsSrgbFormat(int format) => format is >= SrgbDxt1 and <= SrgbAlphaDxt5;

    /// <summary>The bytes of one 4×4 block: 8 for DXT1, 16 for DXT3 and DXT5.</summary>
    public static int BlockBytes(int format) => format is RgbDxt1 or RgbaDxt1 or SrgbDxt1 or SrgbAlphaDxt1 ? 8 : 16;

    /// <summary>The byte length the extensions require for a width × height region.</summary>
    public static long DataLength(int format, int width, int height) => (long)((width + 3) / 4) * ((height + 3) / 4) * BlockBytes(format);

    /// <summary>
    /// Writes the blocks of a width × height region into the RGBA8 image at
    /// (x0, y0). Block rows follow image rows upward from row 0, as texImage2D
    /// rows do; texels outside the region are dropped.
    /// </summary>
    public static void Decode(int format, ReadOnlySpan<byte> data, int width, int height, byte[] target, int targetWidth, int x0, int y0)
    {
        var blockBytes = BlockBytes(format);
        var blocksWide = (width + 3) / 4;
        Span<byte> block = stackalloc byte[64];
        for (var by = 0; by < (height + 3) / 4; by++)
        {
            for (var bx = 0; bx < blocksWide; bx++)
            {
                DecodeBlock(format, data.Slice((by * blocksWide + bx) * blockBytes, blockBytes), block);
                for (var y = 0; y < 4 && by * 4 + y < height; y++)
                {
                    for (var x = 0; x < 4 && bx * 4 + x < width; x++)
                    {
                        var at = ((y0 + by * 4 + y) * targetWidth + x0 + bx * 4 + x) * 4;
                        block.Slice((y * 4 + x) * 4, 4).CopyTo(target.AsSpan(at));
                    }
                }
            }
        }
    }

    // Texel i of the block goes to rgba[4i .. 4i + 3].
    private static void DecodeBlock(int format, ReadOnlySpan<byte> source, Span<byte> rgba)
    {
        var dxt1 = BlockBytes(format) == 8;
        var colors = dxt1 ? source : source[8..];
        var (c0, c1) = (BinaryPrimitives.ReadUInt16LittleEndian(colors), BinaryPrimitives.ReadUInt16LittleEndian(colors[2..]));
        var codes = BinaryPrimitives.ReadUInt32LittleEndian(colors[4..]);

        // EXT_texture_compression_s3tc: DXT1 selects three colors and black
        // when color0 <= color1; DXT3 and DXT5 always interpolate four colors.
        var threeColors = dxt1 && c0 <= c1;
        var transparentBlack = threeColors && format is RgbaDxt1 or SrgbAlphaDxt1;
        Span<float> palette = stackalloc float[12];
        Expand(c0, palette[..3]);
        Expand(c1, palette[3..6]);
        for (var c = 0; c < 3; c++)
        {
            var (a, b) = (palette[c], palette[3 + c]);
            palette[6 + c] = threeColors ? (a + b) / 2 : ((2 * a) + b) / 3;
            palette[9 + c] = threeColors ? 0 : (a + (2 * b)) / 3;
        }

        for (var i = 0; i < 16; i++)
        {
            var code = (int)(codes >> (2 * i)) & 3;
            for (var c = 0; c < 3; c++)
            {
                rgba[(i * 4) + c] = ToByte(palette[(code * 3) + c]);
            }

            rgba[(i * 4) + 3] = (byte)(transparentBlack && code == 3 ? 0 : 255);
        }

        if (format is RgbaDxt3 or SrgbAlphaDxt3)
        {
            // Sixteen 4-bit alphas, scaled from [0, 15] to [0, 255].
            var alphas = BinaryPrimitives.ReadUInt64LittleEndian(source);
            for (var i = 0; i < 16; i++)
            {
                rgba[(i * 4) + 3] = (byte)(((int)(alphas >> (4 * i)) & 15) * 17);
            }
        }
        else if (format is RgbaDxt5 or SrgbAlphaDxt5)
        {
            var (a0, a1) = ((int)source[0], (int)source[1]);
            var alphaCodes = (ulong)BinaryPrimitives.ReadUInt16LittleEndian(source[2..]) | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(source[4..]) << 16);
            for (var i = 0; i < 16; i++)
            {
                var code = (int)(alphaCodes >> (3 * i)) & 7;
                rgba[(i * 4) + 3] = code switch
                {
                    0 => (byte)a0,
                    1 => (byte)a1,
                    _ when a0 > a1 => ToByte((((8 - code) * a0) + ((code - 1) * a1)) / (7 * 255f)),
                    6 => 0,
                    7 => 255,
                    _ => ToByte((((6 - code) * a0) + ((code - 1) * a1)) / (5 * 255f)),
                };
            }
        }
    }

    // RGB 5:6:5 to normalized red, green and blue.
    private static void Expand(int color, Span<float> rgb)
    {
        rgb[0] = (color >> 11) / 31f;
        rgb[1] = ((color >> 5) & 63) / 63f;
        rgb[2] = (color & 31) / 31f;
    }

    private static byte ToByte(float value) => (byte)MathF.Round(Math.Clamp(value, 0, 1) * 255);
}
