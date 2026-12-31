// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing.Processing;
using Starling.Common.Canvas;
using Starling.Layout.Text;

namespace Starling.Paint.Canvas;

/// <summary>One visual glyph order for canvas metrics, bounds and ink.</summary>
internal sealed class CanvasTextLayout
{
    private readonly ImageSharpShapedRun _run;
    private readonly double[]? _shifts;

    public CanvasTextLayout(string text, Font font, double factor, CanvasTextOptions style)
    {
        Font = font;
        Factor = factor;
        text = SingleLine(text);
        var spacing = style.LetterSpacing / factor;
        var word = style.WordSpacing / factor;
        _run = ImageSharpTextMeasurer.ShapeRun(text, font, disableKerning: !style.Kerning, letterSpacing: spacing, rtl: style.RightToLeft);
        var glyphs = _run.Glyphs;
        var count = glyphs.Length;
        if (count == 0)
        {
            Advance = _run.Advance;
            Ink = RectangleF.Empty;
            return;
        }

        var paint = new int[count];
        Array.Fill(paint, -1);
        for (var i = 0; i < _run.PaintGlyphs.Length; i++)
        {
            var glyph = _run.PaintGlyphs[i];
            if ((uint)glyph.GlyphIndex < (uint)count)
            {
                paint[glyph.GlyphIndex] = i;
            }
        }

        var length = checked(count * 6);
        Span<double> input = count <= 64 ? stackalloc double[length] : new double[length];
        var move = false;
        for (var i = 0; i < count; i++)
        {
            var glyph = glyphs[i];
            var cp = (int)glyph.GlyphId;
            var kind = Kind(cp);
            var advance = (i + 1 < count ? glyphs[i + 1].X : (float)_run.Advance) - glyph.X;
            move |= kind == 2 || (kind == 1 && word != 0);
            var offset = i * 6;
            input[offset + 4] = advance;
            input[offset + 5] = kind;
            if ((uint)paint[i] < (uint)_run.PaintGlyphs.Length)
            {
                var placed = _run.PaintGlyphs[paint[i]];
                var bounds = BloodFonts.Paths(_run.Faces[placed.Face], placed.GlyphId, Vector2.Zero).Bounds;
                if (!bounds.IsEmpty)
                {
                    input[offset] = placed.X + bounds.X;
                    input[offset + 1] = placed.Y + bounds.Y;
                    input[offset + 2] = bounds.Width;
                    input[offset + 3] = bounds.Height;
                }
            }
        }

        // The run's visual ink excludes blank cells even at its edges.
        // Keep drawing the entire shaped run if no glyphs move.
        if (!move && !char.IsWhiteSpace(text[0]) && !char.IsWhiteSpace(text[^1]))
        {
            Advance = _run.Advance;
            var ink = BloodFonts.Paths(_run, Vector2.Zero).Bounds;
            Ink = ink.IsEmpty ? RectangleF.Empty : new RectangleF(ink.X, ink.Y, ink.Width, ink.Height);
            return;
        }

        Span<double> result = count <= 64 ? stackalloc double[count + 5] : new double[count + 5];
        Adjust(input, word, result);
        Advance = _run.Advance + result[count];
        Ink = new RectangleF((float)result[count + 1], (float)result[count + 2],
            (float)(result[count + 3] - result[count + 1]), (float)(result[count + 4] - result[count + 2]));
        _shifts = result[..count].ToArray();
    }

    public Font Font { get; }
    public double Factor { get; }
    public RectangleF Ink { get; }
    public double Advance { get; }

    public void Draw(DrawingCanvas canvas, Brush? brush, Pen? pen)
    {
        if (_shifts is null)
        {
            var paths = BloodFonts.Paths(_run, Vector2.Zero);
            if (brush is not null)
            {
                canvas.Fill(brush, paths);
            }
            if (pen is not null)
            {
                canvas.Draw(pen, paths);
            }
            return;
        }

        foreach (var glyph in _run.PaintGlyphs)
        {
            var shift = (uint)glyph.GlyphIndex < (uint)_shifts.Length ? _shifts[glyph.GlyphIndex] : 0;
            var paths = BloodFonts.Paths(_run.Faces[glyph.Face], glyph.GlyphId, new Vector2((float)(glyph.X + shift), glyph.Y));
            if (brush is not null)
            {
                canvas.Fill(brush, paths);
            }
            if (pen is not null)
            {
                canvas.Draw(pen, paths);
            }
        }
    }

    // CSS Text 3 §7.1 excludes fixed-width spaces such as U+3000.
    private static int Kind(int code) => code switch
    {
        0x20 or 0xA0 or 0x1361 or 0x10100 or 0x10101 or 0x1039F or 0x1091F => 1,
        _ => ShapedRun.IsBidiControl(code) ? 2 : 0,
    };

    private static readonly SearchValues<char> LineControls = SearchValues.Create("\0\v\u0085\u2028\u2029");

    // Canvas text occupies one line. Suppress zero-width controls before
    // shaping so they cannot add a missing-glyph box or a tracking gap.
    private static string SingleLine(string text)
    {
        if (!text.AsSpan().ContainsAny(LineControls))
        {
            return text;
        }

        var length = 0;
        foreach (var ch in text)
        {
            if (ch is not ('\0' or '\u2028' or '\u2029'))
            {
                length++;
            }
        }
        return string.Create(length, text, static (result, source) =>
        {
            var i = 0;
            foreach (var ch in source)
            {
                if (ch is not ('\0' or '\u2028' or '\u2029'))
                {
                    result[i++] = ch is '\v' or '\u0085' ? ' ' : ch;
                }
            }
        });
    }

    private static void Adjust(ReadOnlySpan<double> glyphs, double spacing, Span<double> result)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryCanvasText(glyphs, spacing, result))
        {
            return;
        }
#endif
        double shift = 0, left = 0, top = 0, right = 0, bottom = 0;
        var ink = false;
        var count = glyphs.Length / 6;
        for (var i = 0; i < count; i++)
        {
            var p = i * 6;
            var separator = glyphs[p + 5] == 1;
            var w = glyphs[p + 2];
            var h = glyphs[p + 3];
            result[i] = shift + (separator && w > 0 && h > 0 ? spacing / 2 : 0);
            if (glyphs[p + 5] == 2)
            {
                shift -= glyphs[p + 4];
                continue;
            }
            if (w > 0 && h > 0)
            {
                var x = glyphs[p] + result[i];
                var y = glyphs[p + 1];
                left = ink ? Math.Min(left, x) : x;
                right = ink ? Math.Max(right, x + w) : x + w;
                top = ink ? Math.Min(top, y) : y;
                bottom = ink ? Math.Max(bottom, y + h) : y + h;
                ink = true;
            }

            if (separator)
            {
                shift += spacing;
            }
        }
        result[count] = shift;
        result[count + 1] = left;
        result[count + 2] = top;
        result[count + 3] = right;
        result[count + 4] = bottom;
    }
}
