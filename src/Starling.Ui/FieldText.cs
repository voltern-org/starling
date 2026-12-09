// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Text;
using Starling.Dom.Editing;
using Starling.Layout.Text;

namespace Starling.Ui;

internal static class FieldValue
{
    /// <summary><paramref name="text"/> with each line break replaced by a space, as a paste into a
    /// single-line field turns it. The edit core's line moves look for line feeds, so field text never
    /// holds one.</summary>
    public static string SingleLine(string text) =>
        text.AsSpan().IndexOfAny('\r', '\n') < 0 ? text : TextEditing.NormalizePaste(text, singleLine: true);
}

/// <summary>A field's text shaped once, with a caret stop at each grapheme cluster boundary. Offsets
/// inside a cluster have no stop, so hit testing never returns one.</summary>
internal sealed class FieldText
{
    private readonly TextControlLine _line;

    public FieldText(string text, ShapedRun run, TextControlLine line, double width)
    {
        Text = text;
        Run = run;
        _line = line;
        Width = width;
    }

    public string Text { get; }

    public ShapedRun Run { get; }

    /// <summary>The pen position after the last character, trailing whitespace included.</summary>
    public double Width { get; }

    /// <summary>The caret's left edge at <paramref name="offset"/>, from the text's start.</summary>
    public double XOf(int offset) => _line.XOf(offset);

    /// <summary>The cluster boundary nearest to <paramref name="x"/>, measured from the text's start.</summary>
    public int OffsetAt(double x) => _line.OffsetAt(x);
}

/// <summary>Shapes field text in one font and places its caret stops.</summary>
internal sealed class FieldShaper
{
    private readonly ITextMeasurer _measurer;
    private readonly UiFont _font;
    private readonly Dictionary<char, float> _whitespaceWidths = [];
    private bool? _trimsTrailingWhitespace;

    public FieldShaper(ITextMeasurer measurer, UiFont font)
    {
        _measurer = measurer;
        _font = font;
    }

    public FieldText Shape(string text)
    {
        var run = _measurer.Shape(text, _font.Size, _font.Spec);
        var stops = new float[text.Length + 1];
        Array.Fill(stops, float.NaN);

        // A measurer built for CSS layout drops trailing whitespace from the run, as at the end of a
        // line. In a field the caret still has to step over it, so those characters get their own widths.
        var core = TrimsTrailingWhitespace() ? CoreLength(text) : text.Length;
        if (core > 0 && MapsOneToOne(text, core, run))
        {
            var glyphs = run.Glyphs;
            for (var b = 0; b < core; b = GraphemeBreaks.Next(text.AsSpan(0, core), b))
            {
                stops[b] = glyphs[b].X;
            }

            stops[core] = Math.Max((float)run.Advance, glyphs[core - 1].X);
        }
        else if (core > 0)
        {
            // Without a cluster map from the shaper, the run's width is shared evenly by its clusters.
            var span = text.AsSpan(0, core);
            var clusters = 0;
            for (var b = 0; b < core; b = GraphemeBreaks.Next(span, b))
            {
                clusters++;
            }

            var index = 0;
            for (var b = 0; b < core; b = GraphemeBreaks.Next(span, b))
            {
                stops[b] = (float)(run.Advance * index / clusters);
                index++;
            }

            stops[core] = (float)run.Advance;
        }
        else
        {
            stops[0] = 0;
        }

        for (var i = core; i < text.Length; i++)
        {
            stops[i + 1] = stops[i] + WhitespaceWidth(text[i]);
        }

        var line = new TextControlLine(0, text.Length, 0, _font.LineHeight, stops);

        return new FieldText(text, run, line, stops[text.Length]);
    }

    // Whether the glyphs follow the characters one for one in source order, so each glyph's pen
    // position is the caret stop before its character.
    private static bool MapsOneToOne(string text, int length, ShapedRun run)
    {
        var glyphs = run.Glyphs;
        if (glyphs.Length != length)
        {
            return false;
        }

        var previous = float.NegativeInfinity;
        for (var i = 0; i < length; i++)
        {
            var c = text[i];
            if (char.IsSurrogate(c) || TextFitter.IsRightToLeft(c) || glyphs[i].X < previous)
            {
                return false;
            }

            previous = glyphs[i].X;
        }

        return true;
    }

    // The length before the trailing run of breaking whitespace; no-break spaces stay in the run.
    private static int CoreLength(string text)
    {
        var core = text.Length;
        while (core > 0 && char.IsWhiteSpace(text[core - 1]) && text[core - 1] is not ('\u00A0' or '\u2007' or '\u202F'))
        {
            core--;
        }

        return core;
    }

    private bool TrimsTrailingWhitespace() =>
        _trimsTrailingWhitespace ??= _measurer.Shape("a ", _font.Size, _font.Spec).Advance <= _measurer.Shape("a", _font.Size, _font.Spec).Advance;

    private float WhitespaceWidth(char c)
    {
        if (!_whitespaceWidths.TryGetValue(c, out var width))
        {
            width = (float)_measurer.Shape(c.ToString(), _font.Size, _font.Spec).Advance;
            _whitespaceWidths.Add(c, width);
        }

        return width;
    }
}
