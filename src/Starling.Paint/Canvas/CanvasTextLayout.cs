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
        text = SingleLine(text);
        Factor = factor;
        var options = ImageSharpFontLookup.BaselineTextOptions(font, !style.Kerning, style.LetterSpacing != 0, text);
        // Editor mode retains every trailing breaking space.
        options.TextInteractionMode = TextInteractionMode.Editor;
        options.TextDirection = style.RightToLeft ? TextDirection.RightToLeft : TextDirection.LeftToRight;
        options.Tracking += (float)(style.LetterSpacing / factor / font.Size);
        _colorSupport = options.ColorFontSupport;
        _block = new TextBlock(text, options);
        if (text.Length == 0)
        {
            return;
        }

        var measured = _block.Measure(-1);
        var metrics = measured.GetGlyphMetrics().Span;
        var sum = 0d;
        var move = false;
        foreach (ref readonly var glyph in metrics)
        {
            sum += glyph.Advance.Width;
            var kind = Kind(glyph.CodePoint.Value);
            move |= kind == 2 || (kind == 1 && style.WordSpacing != 0);
        }
        Advance = ImageSharpTextMeasurer.StableAdvance(measured.Advance.Width, sum, metrics.Length);
        if (metrics.IsEmpty || (!move && !char.IsWhiteSpace(text[0]) && !char.IsWhiteSpace(text[^1])))
        {
            Ink = _block.MeasureBounds(-1);
            return;
        }

        // The run's visual ink excludes blank cells even at its edges.
        // Keep drawing the entire shaped block if no glyphs move.
        var length = checked(metrics.Length * 6);
        var scratch = checked(length + (move ? 0 : metrics.Length + 5));
        double[]? rented = null;
        Span<double> buffer = scratch <= 384 ? stackalloc double[scratch]
            : (rented = ArrayPool<double>.Shared.Rent(scratch)).AsSpan(0, scratch);
        var input = buffer[..length];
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

            Span<double> shifts = buffer[length..];
            if (move)
            {
                _shifts = new double[metrics.Length + 5];
                shifts = _shifts;
            }
            Adjust(input, style.WordSpacing / factor, shifts);
            var bounds = shifts[metrics.Length..];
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
