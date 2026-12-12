// SPDX-License-Identifier: Apache-2.0
using System.Numerics;

namespace Starling.Paint.Vello;

internal static class VelloRaster
{
    internal static byte[] Fill(VectorPath path, Matrix4x4 transform, IntersectionRule rule, Rectangle area)
    {
        var mask = new byte[checked(area.Width * area.Height)];
        Fill(path, transform, rule, area, mask);
        return mask;
    }

    internal static void Fill(VectorPath path, Matrix4x4 transform, IntersectionRule rule, Rectangle area, Span<byte> mask)
    {
        var commands = path.Commands.Span;
        if (mask.IsEmpty || commands.IsEmpty)
        {
            mask.Clear();
            return;
        }

        ReadOnlySpan<double> matrix = [transform.M11, transform.M12, transform.M21, transform.M22,
            (double)transform.M41 - area.X, (double)transform.M42 - area.Y];
        if (VelloNative.Fill(commands, (nuint)commands.Length, matrix, rule == IntersectionRule.EvenOdd ? (byte)1 : (byte)0,
            (nuint)area.Width, (nuint)area.Height, mask, (nuint)mask.Length) == 0)
        {
            throw new InvalidOperationException("Vello CPU could not rasterize the path.");
        }
    }
}
