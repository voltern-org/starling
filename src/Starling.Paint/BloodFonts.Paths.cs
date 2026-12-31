// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.ImageSharp.Drawing;
using Starling.Common.Text;

namespace Starling.Paint;

internal static partial class BloodFonts
{
    private const int OnCurve = 1;
    private const int LastInContour = 2;
    private const int Cubic = 4;
    private static readonly float s_italicShear = MathF.Tan(FontStyleRequest.DefaultObliqueAngle * MathF.PI / 180);

    internal static IPathCollection Paths(Font font, ushort glyphId, Vector2 origin) =>
        GlyphPath(font, glyphId, origin) is { } path ? new PathCollection(path) : new PathCollection();

    internal static IPathCollection Paths(ImageSharpShapedRun run, Vector2 origin)
    {
        var paths = new List<IPath>(run.PaintGlyphs.Length);
        foreach (var glyph in run.PaintGlyphs)
        {
            if ((uint)glyph.Face < (uint)run.Faces.Length &&
                GlyphPath(run.Faces[glyph.Face], glyph.GlyphId, origin + new Vector2(glyph.X, glyph.Y)) is { } path)
            {
                paths.Add(path);
            }
        }

        return new PathCollection(paths);
    }

    private static IPath? GlyphPath(Font font, ushort glyphId, Vector2 origin)
    {
        Span<float> slots = stackalloc float[3 * 128];
        var count = Outline(font, glyphId, slots);
        if (count < 0)
        {
            if (count < -65536)
            {
                return null;
            }

            slots = new float[-count * 3];
            count = Outline(font, glyphId, slots);
        }

        var scale = font.Size / font.FontMetrics.UnitsPerEm;
        if (count <= 0 || count > slots.Length / 3 || !float.IsFinite(scale) || scale <= 0)
        {
            return null;
        }

        var shear = font.SyntheticItalic ? s_italicShear : 0f;
        var builder = new PathBuilder();
        var start = 0;
        var hasContour = false;
        for (var i = 0; i < count * 3; i += 3)
        {
            var flags = (int)slots[i + 2];
            var x = origin.X + (slots[i] + shear * slots[i + 1]) * scale;
            var y = origin.Y - slots[i + 1] * scale;
            if (!float.IsFinite(x) || !float.IsFinite(y) || flags is < 0 or > 7 || slots[i + 2] != flags ||
                (flags & Cubic) != ((int)slots[2] & Cubic))
            {
                return null;
            }

            slots[i] = x;
            slots[i + 1] = y;
            if ((flags & LastInContour) == 0)
            {
                continue;
            }

            if (i > start)
            {
                if (!AddContour(builder, slots[start..(i + 3)], (flags & Cubic) != 0))
                {
                    return null;
                }

                hasContour = true;
            }

            start = i + 3;
        }

        if (!hasContour || start != count * 3)
        {
            return null;
        }

        var path = builder.Build();
        return font.SyntheticBold ? path.Clip(BooleanOperation.Union, IntersectionRule.NonZero, path.GenerateOutline(font.Size / 31f)) : path;
    }

    private static bool AddContour(PathBuilder builder, ReadOnlySpan<float> points, bool cubic)
    {
        var start = Point(points);
        if (IsOnCurve(points))
        {
            points = points[3..];
        }
        else if (cubic)
        {
            return false;
        }
        else if (IsOnCurve(points[^3..]))
        {
            start = Point(points[^3..]);
            points = points[..^3];
        }
        else
        {
            // TrueType implies an on-curve midpoint across the contour seam too.
            start = Vector2.Lerp(start, Point(points[^3..]), 0.5f);
        }

        builder.MoveTo(start);
        while (!points.IsEmpty)
        {
            var current = Point(points);
            if (IsOnCurve(points))
            {
                builder.LineTo(current);
                points = points[3..];
            }
            else if (cubic)
            {
                if (points.Length < 9 || IsOnCurve(points[3..]) || !IsOnCurve(points[6..]))
                {
                    return false;
                }

                builder.CubicBezierTo(current, Point(points[3..]), Point(points[6..]));
                points = points[9..];
            }
            else
            {
                points = points[3..];
                if (points.IsEmpty)
                {
                    builder.QuadraticBezierTo(current, start);
                }
                else if (IsOnCurve(points))
                {
                    builder.QuadraticBezierTo(current, Point(points));
                    points = points[3..];
                }
                else
                {
                    builder.QuadraticBezierTo(current, Vector2.Lerp(current, Point(points), 0.5f));
                }
            }
        }

        builder.CloseFigure();
        return true;

        static Vector2 Point(ReadOnlySpan<float> data) => new(data[0], data[1]);
        static bool IsOnCurve(ReadOnlySpan<float> data) => ((int)data[2] & OnCurve) != 0;
    }
}
