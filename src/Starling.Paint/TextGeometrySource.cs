// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using System.Runtime.CompilerServices;
using SixLabors.Fonts;
using SixLabors.ImageSharp.Drawing.Text;
using Starling.Layout;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;

namespace Starling.Paint;

public static class TextGeometrySource
{
    // Share the mask backend's face classification without allocating glyph masks.
    private static readonly GlyphRasterCache s_faceChecks = new(budgetBytes: 0);

    // Keep neither the document's font selector nor layout's prepared runs alive.
    private static readonly ConditionalWeakTable<object, object> s_identities = new();
    private readonly record struct RunKey(object Source, string Text, float Size, bool DisableKerning, double Spacing, bool? RightToLeft);
    private readonly record struct GlyphKey(object Face, float Size, ushort GlyphId);
    private sealed record Geometry(ClipShape.Polygon Outline, Rect Bounds, int Points);
    private static readonly Lock s_gate = new();
    private static readonly Dictionary<GlyphKey, Geometry> s_outlines = [];
    private static readonly Dictionary<RunKey, PositionedGlyph[]> s_runs = [];
    private const int PointBudget = 1024 * 1024;
    private static int s_outlinePoints;
    private static int s_runCost;

    /// <summary>Offsets from the run baseline in CSS pixels. Outline and bounds are glyph-local.</summary>
    public readonly record struct PositionedGlyph(ClipShape.Polygon Outline, Rect Bounds, float X, float Y);

    /// <summary>
    /// Returns nonzero-fill contours in CSS pixels before display-list transforms.
    /// Runs without ink have no contours. A null registry selects installed fonts only.
    /// </summary>
    /// <exception cref="NotSupportedException">A face uses color or bitmap glyphs.</exception>
    public static ClipShape.Polygon GetOutline(DrawText text, FontFaceRegistry? webFonts)
    {
        var glyphs = GetGlyphs(text, webFonts);
        var contours = new List<IReadOnlyList<(double X, double Y)>>(glyphs.Length);
        foreach (var glyph in glyphs)
        {
            var x = text.X + glyph.X;
            var y = text.BaselineY + glyph.Y;
            foreach (var points in glyph.Outline.Contours)
            {
                var contour = new (double X, double Y)[points.Count];
                for (var i = 0; i < points.Count; i++)
                {
                    contour[i] = (x + points[i].X, y + points[i].Y);
                }

                contours.Add(contour);
            }
        }

        return new ClipShape.Polygon(contours, EvenOdd: false);
    }

    /// <summary>Returns only glyphs with ink. A null registry selects installed fonts only.</summary>
    /// <exception cref="NotSupportedException">A face uses color or bitmap glyphs.</exception>
    public static ReadOnlySpan<PositionedGlyph> GetGlyphs(DrawText text, FontFaceRegistry? webFonts)
        => GetGlyphs(text, webFonts, decorations: false);

    internal static ReadOnlySpan<PositionedGlyph> GetDecorationGlyphs(DrawText text)
        => GetGlyphs(text, null, decorations: true);

    private static ReadOnlySpan<PositionedGlyph> GetGlyphs(DrawText text, FontFaceRegistry? webFonts, bool decorations)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrEmpty(text.Text) || text.FontSize == 0)
        {
            return [];
        }

        var size = (float)text.FontSize;
        if (!float.IsFinite(size) || size <= 0 || !double.IsFinite(text.X) || !double.IsFinite(text.BaselineY))
        {
            throw new ArgumentOutOfRangeException(nameof(text));
        }

        var prepared = text.Shaped as ImageSharpShapedRun;
        if (prepared?.CanReuseAtSize(size) != true)
        {
            if (decorations)
            {
                return [];
            }
            prepared = null;
        }

        var font = prepared?.Font ?? FontSelector.For(webFonts).Resolve(text.Font, size);
        var source = s_identities.GetOrCreateValue((object?)prepared ?? font);
        var key = new RunKey(source, text.Text, size, text.Font.DisableKerning, text.Shaped?.LetterSpacing ?? 0, text.Font.RightToLeft);
        lock (s_gate)
        {
            if (s_runs.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var run = prepared ?? ImageSharpTextMeasurer.ShapeRun(text.Text, font, key.DisableKerning, key.Spacing, key.RightToLeft);
        if (run.PaintGlyphs.Length != 0)
        {
            foreach (var face in run.Faces)
            {
                if (s_faceChecks.IsColored(face))
                {
                    if (decorations)
                    {
                        return [];
                    }
                    throw new NotSupportedException("Solid text outlines cannot represent color or bitmap glyphs.");
                }
            }
        }

        var glyphs = new List<PositionedGlyph>(run.PaintGlyphs.Length);
        // Runs can retain geometry after the outline cache evicts it.
        long cost = text.Text.Length;
        foreach (var glyph in run.PaintGlyphs)
        {
            var geometry = GetGeometry(run.Faces[glyph.Face], glyph.GlyphId);
            if (geometry.Points != 0)
            {
                glyphs.Add(new(geometry.Outline, geometry.Bounds, glyph.X, glyph.Y));
                cost += geometry.Points;
            }
        }

        var result = glyphs.ToArray();
        if (cost <= PointBudget)
        {
            lock (s_gate)
            {
                if (s_runs.Count >= 8192 || s_runCost + cost > PointBudget)
                {
                    s_runs.Clear();
                    s_runCost = 0;
                }

                if (s_runs.TryAdd(key, result))
                {
                    s_runCost += (int)cost;
                }
            }
        }

        return result;
    }

    private static Geometry GetGeometry(Font font, ushort glyphId)
    {
        var key = new GlyphKey(s_identities.GetOrCreateValue(font), font.Size, glyphId);
        lock (s_gate)
        {
            if (s_outlines.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var contours = new List<IReadOnlyList<(double X, double Y)>>();
        var count = 0;
        var options = new GlyphOptions { Font = font, TextBaseline = TextBaseline.Alphabetic };
        foreach (var path in TextBuilder.GeneratePaths([glyphId], [Vector2.Zero], options))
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
                    contour[i] = (points[i].X, points[i].Y);
                }

                contours.Add(Array.AsReadOnly(contour));
                count += points.Length;
            }
        }

        var outline = new ClipShape.Polygon(contours.AsReadOnly(), EvenOdd: false);
        var geometry = new Geometry(outline, outline.BoundingBox, count);
        if (count <= PointBudget)
        {
            lock (s_gate)
            {
                if (s_outlines.Count >= 16384 || s_outlinePoints + count > PointBudget)
                {
                    s_outlines.Clear();
                    s_outlinePoints = 0;
                }

                if (s_outlines.TryAdd(key, geometry))
                {
                    s_outlinePoints += count;
                }
            }
        }

        return geometry;
    }
}
