// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Numerics;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing.Processing;
using Starling.Common.Canvas;
using Starling.Layout.Text;

namespace Starling.Paint.Canvas;

/// <summary>One visual glyph order for canvas metrics, bounds and ink.</summary>
internal sealed class CanvasTextLayout
{
    private readonly TextBlock _block;
    private readonly ColorFontSupport _colorSupport;
    private readonly double[]? _shifts;

    public CanvasTextLayout(string text, Font font, double factor, CanvasTextOptions style)
    {
        Font = font;
        Factor = factor;
        var options = ImageSharpFontLookup.BaselineTextOptions(font, !style.Kerning, style.LetterSpacing != 0, text);
        options.TextDirection = style.RightToLeft ? TextDirection.RightToLeft : TextDirection.LeftToRight;
        options.Tracking += (float)(style.LetterSpacing / factor / font.Size);
        _colorSupport = options.ColorFontSupport;
        _block = new TextBlock(text, options);
        if (text.Length == 0)
        {
            return;
        }

        var measured = _block.Measure(-1);
        Advance = measured.Advance.Width;
        Ink = _block.MeasureBounds(-1);
        if (style.WordSpacing == 0 && style.LetterSpacing == 0)
        {
            return;
        }

        var metrics = measured.GetGlyphMetrics().Span;
        if (metrics.IsEmpty || !NeedsAdjustment(metrics, style.WordSpacing))
        {
            return;
        }

        // Keep shaping, kerning and bidirectional order across the whole
        // string. Only the origins change at word separators and controls.
        var length = checked(metrics.Length * 6);
        double[]? rented = null;
        Span<double> input = length <= 384 ? stackalloc double[length]
            : (rented = ArrayPool<double>.Shared.Rent(length)).AsSpan(0, length);
        try
        {
            for (var i = 0; i < metrics.Length; i++)
            {
                ref readonly var glyph = ref metrics[i];
                var offset = 6 * i;
                input[offset] = glyph.Bounds.X;
                input[offset + 1] = glyph.Bounds.Y;
                input[offset + 2] = glyph.Bounds.Width;
                input[offset + 3] = glyph.Bounds.Height;
                input[offset + 4] = glyph.Advance.Width;
                input[offset + 5] = Kind(glyph.CodePoint.Value);
            }

            _shifts = new double[metrics.Length + 5];
            Adjust(input, style.WordSpacing / factor, _shifts);
            var bounds = _shifts.AsSpan(metrics.Length);
            Advance += bounds[0];
            Ink = new FontRectangle((float)bounds[1], (float)bounds[2], (float)(bounds[3] - bounds[1]), (float)(bounds[4] - bounds[2]));
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<double>.Shared.Return(rented);
            }
        }
    }

    public Font Font { get; }
    public double Factor { get; }
    public FontRectangle Ink { get; }
    public double Advance { get; }

    public void Draw(DrawingCanvas canvas, Brush? brush, Pen? pen)
    {
        if (_shifts is null)
        {
            canvas.DrawText(_block, PointF.Empty, -1, brush, pen);
            return;
        }

        var metrics = _block.Measure(-1).GetGlyphMetrics().Span;
        for (var i = 0; i < metrics.Length; i++)
        {
            ref readonly var glyph = ref metrics[i];
            if (glyph.Bounds.IsEmpty || ShapedRun.IsBidiControl(glyph.CodePoint.Value))
            {
                continue;
            }
            var offset = ImageSharpTextMeasurer.GlyphInkOffset(glyph.Font, glyph.GlyphId, _colorSupport);
            var options = new RichGlyphOptions
            {
                Font = glyph.Font,
                ColorFontSupport = _colorSupport,
                TextBaseline = TextBaseline.Alphabetic,
                Origin = new Vector2((float)(glyph.Bounds.X + _shifts[i]), glyph.Bounds.Y) - offset,
            };
            canvas.DrawText(glyph.GlyphId, options, brush, pen);
        }
    }

    // CSS Text 3 §7.1 excludes fixed-width spaces such as U+3000.
    private static int Kind(int code) => code switch
    {
        0x20 or 0xA0 or 0x1361 or 0x10100 or 0x10101 or 0x1039F or 0x1091F => 1,
        _ => ShapedRun.IsBidiControl(code) ? 2 : 0,
    };

    private static bool NeedsAdjustment(ReadOnlySpan<GlyphMetrics> glyphs, double wordSpacing)
    {
        foreach (ref readonly var glyph in glyphs)
        {
            var kind = Kind(glyph.CodePoint.Value);
            if (kind == 2 || (kind == 1 && wordSpacing != 0))
            {
                return true;
            }
        }
        return false;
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
