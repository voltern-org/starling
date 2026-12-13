// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.Fonts;
using SixLabors.ImageSharp.Drawing.Text;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;

namespace Starling.Paint;

public static class TextGeometrySource
{
    // Share the mask backend's face classification without allocating glyph masks.
    private static readonly GlyphRasterCache s_faceChecks = new(budgetBytes: 0);

    /// <summary>
    /// Returns nonzero-fill contours in CSS pixels before display-list transforms.
    /// Runs without ink have no contours. A null registry selects installed fonts only.
    /// </summary>
    /// <exception cref="NotSupportedException">A face uses color or bitmap glyphs.</exception>
    public static ClipShape.Polygon GetOutline(DrawText text, FontFaceRegistry? webFonts)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrEmpty(text.Text) || text.FontSize == 0)
        {
            return new ClipShape.Polygon([], EvenOdd: false);
        }

        var size = (float)text.FontSize;
        if (!float.IsFinite(size) || size <= 0 || !double.IsFinite(text.X) || !double.IsFinite(text.BaselineY))
        {
            throw new ArgumentOutOfRangeException(nameof(text));
        }

        var run = text.Shaped is ImageSharpShapedRun prepared && prepared.CanReuseAtSize(size)
            ? prepared
            : ImageSharpTextMeasurer.ShapeRun(text.Text, FontSelector.For(webFonts).Resolve(text.Font, size),
                text.Font.DisableKerning, text.Shaped?.LetterSpacing ?? 0);
        if (run.PaintGlyphs.Length == 0)
        {
            return new ClipShape.Polygon([], EvenOdd: false);
        }

        foreach (var face in run.Faces)
        {
            if (s_faceChecks.IsColored(face))
            {
                throw new NotSupportedException("Solid text outlines cannot represent color or bitmap glyphs.");
            }
        }

        var contours = new List<IReadOnlyList<(double X, double Y)>>(run.PaintGlyphs.Length);
        foreach (var glyph in run.PaintGlyphs)
        {
            var options = new GlyphOptions { Font = run.Faces[glyph.Face], TextBaseline = TextBaseline.Alphabetic };
            var x = text.X + glyph.X;
            var y = text.BaselineY + glyph.Y;
            foreach (var path in TextBuilder.GeneratePaths([glyph.GlyphId], [Vector2.Zero], options))
            {
                foreach (var figure in path.Flatten())
                {
                    var points = figure.Points.Span;
                    if (points.Length < 3)
                    {
                        continue;
                    }

                    var contour = new (double X, double Y)[points.Length];
                    for (var i = 0; i < points.Length; i++)
                    {
                        contour[i] = (x + points[i].X, y + points[i].Y);
                    }

                    contours.Add(contour);
                }
            }
        }

        return new ClipShape.Polygon(contours, EvenOdd: false);
    }
}
