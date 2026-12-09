// SPDX-License-Identifier: Apache-2.0
using Starling.Layout.Text;

namespace Starling.Ui;

/// <summary>A font at one size, with the line box single-line text sits in.</summary>
internal sealed class UiFont
{
    private ShapedRun? _ellipsis;

    public UiFont(ITextMeasurer measurer, double size, FontSpec spec, double lineHeight)
    {
        Size = size;
        Spec = spec;
        LineHeight = lineHeight;
        Baseline = measurer.Baseline(size, spec, lineHeight);
    }

    public double Size { get; }

    public FontSpec Spec { get; }

    public double LineHeight { get; }

    /// <summary>The baseline's distance from the top of the line box.</summary>
    public double Baseline { get; }

    public ShapedRun Ellipsis(ITextMeasurer measurer) => _ellipsis ??= measurer.Shape(TextFitter.EllipsisText, Size, Spec);
}

internal enum LineEnd
{
    Unknown = 0,
    Whole,

    /// <summary>The text was cut at a glyph and an ellipsis follows it.</summary>
    Ellipsis,

    /// <summary>The run cannot be cut safely, so paint clips it to the line's width.</summary>
    Clipped,
}

/// <summary>Single-line text fitted to a width.</summary>
internal readonly struct TextLine
{
    public TextLine(string source, double width, string text, ShapedRun run, LineEnd end)
    {
        Source = source;
        Width = width;
        Text = text;
        Run = run;
        End = end;
    }

    /// <summary>The text before fitting; with <see cref="Width"/> it identifies a reusable result.</summary>
    public string Source { get; }

    public double Width { get; }

    /// <summary>The text to draw: <see cref="Source"/>, or its kept prefix when cut.</summary>
    public string Text { get; }

    public ShapedRun Run { get; }

    public LineEnd End { get; }

    public bool IsSet => Source is not null;

    /// <summary>Whether this result is valid for <paramref name="source"/> at <paramref name="width"/>.
    /// Uncut text stays valid at any width it still fits in.</summary>
    public bool Fits(string source, double width) =>
        ReferenceEquals(Source, source) && (Width == width || (End == LineEnd.Whole && Run.Advance <= width));
}

internal static class TextFitter
{
    public const string EllipsisText = "…";

    public static TextLine Fit(ITextMeasurer measurer, UiFont font, string text, double width)
    {
        var run = measurer.Shape(text, font.Size, font.Spec);
        if (run.Advance <= width)
        {
            return new TextLine(text, width, text, run, LineEnd.Whole);
        }

        if (!CanSliceByCharacter(text, run))
        {
            return new TextLine(text, width, text, run, LineEnd.Clipped);
        }

        var limit = width - font.Ellipsis(measurer).Advance;
        var end = LastFittingGlyph(run.Glyphs, limit);
        while (end > 0 && char.IsWhiteSpace(text[end - 1]))
        {
            end--;
        }

        if (end == 0 && limit < 0)
        {
            // Too narrow even for the ellipsis: draw nothing rather than spill past the box.
            return new TextLine(text, width, string.Empty, run.Slice(0, 0), LineEnd.Whole);
        }

        return new TextLine(text, width, text[..end], run.Slice(0, end), LineEnd.Ellipsis);
    }

    // The number of leading glyphs whose trailing pen position stays within limit.
    private static int LastFittingGlyph(ShapedGlyph[] glyphs, double limit)
    {
        var low = 0;
        var high = glyphs.Length - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (glyphs[mid].X <= limit)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        return glyphs.Length > 0 && glyphs[low].X <= limit ? low : 0;
    }

    // ShapedRun.Slice assumes one glyph per character in source order. A run that may break that
    // (surrogate pairs, right-to-left text, a measurer that returns no glyphs) is clipped instead.
    // Trailing whitespace may produce no glyphs, which leaves the mapping of the rest intact.
    private static bool CanSliceByCharacter(string text, ShapedRun run)
    {
        var glyphs = run.Glyphs;
        if (glyphs.Length == 0 || (glyphs.Length != text.Length && glyphs.Length != text.AsSpan().TrimEnd().Length))
        {
            return false;
        }

        var previous = float.NegativeInfinity;
        for (var i = 0; i < glyphs.Length; i++)
        {
            var c = text[i];
            if (char.IsSurrogate(c) || IsRightToLeft(c) || glyphs[i].X < previous)
            {
                return false;
            }

            previous = glyphs[i].X;
        }

        return true;
    }

    internal static bool IsRightToLeft(char c) =>
        c is (>= '\u0590' and <= '\u08FF') or (>= '\uFB1D' and <= '\uFDFF') or (>= '\uFE70' and <= '\uFEFF') or '\u200F' or '\u202B' or '\u202E';
}
