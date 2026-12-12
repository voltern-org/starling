// SPDX-License-Identifier: Apache-2.0
global using Point = System.Drawing.Point;
global using PointF = System.Drawing.PointF;
global using Rectangle = System.Drawing.Rectangle;
global using RectangleF = System.Drawing.RectangleF;
using System.Numerics;
using System.Runtime.InteropServices;
using Starling.Css.Values;

namespace Starling.Paint.Vello;

[StructLayout(LayoutKind.Sequential)]
internal record struct Rgba32(byte R, byte G, byte B, byte A)
{
    public readonly Vector4 ToScaledVector4() => new Vector4(R, G, B, A) / 255f;

    public static Rgba32 FromScaledVector4(Vector4 value)
    {
        var bytes = (Vector4.Clamp(value, Vector4.Zero, Vector4.One) * 255f) + new Vector4(0.5f);
        return new Rgba32((byte)bytes.X, (byte)bytes.Y, (byte)bytes.Z, (byte)bytes.W);
    }
}

internal readonly record struct Color(Rgba32 Pixel)
{
    public static Color Transparent => default;
    public static Color Black => new(new Rgba32(0, 0, 0, 255));
    public static Color White => new(new Rgba32(255, 255, 255, 255));

    public static Color FromPixel(Rgba32 pixel) => new(pixel);

    public static bool TryParse(string value, out Color color)
    {
        if (NamedColors.TryGet(value, out var named))
        {
            color = new Color(new Rgba32(named.R, named.G, named.B, named.A));
            return true;
        }

        color = default;
        return false;
    }
}

internal static class PixelBlend
{
    // Vello supplies area coverage only. Keep source channels straight until composition
    // so translucent colors never round-trip through an eight-bit premultiplied surface.
    internal static void Over(ref Rgba32 destination, Rgba32 source, float coverage)
    {
        var alpha = source.A * coverage;
        if (alpha <= 0)
        {
            return;
        }

        if (alpha >= 255 || destination.A == 0)
        {
            destination = source with { A = (byte)(alpha + 0.5f) };
            return;
        }

        var remaining = destination.A * (1 - (alpha / 255f));
        var total = alpha + remaining;
        destination = new Rgba32(
            (byte)((((source.R * alpha) + (destination.R * remaining)) / total) + 0.5f),
            (byte)((((source.G * alpha) + (destination.G * remaining)) / total) + 0.5f),
            (byte)((((source.B * alpha) + (destination.B * remaining)) / total) + 0.5f),
            (byte)(total + 0.5f));
    }
}
