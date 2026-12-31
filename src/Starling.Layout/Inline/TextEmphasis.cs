// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;
using Starling.Layout.Text;

namespace Starling.Layout.Inline;

internal sealed partial class InlineLayout
{
    private RubyMetrics FontBand(double size, FontSpec font)
    {
        var height = size * font.SizeScale;
        var above = Math.Clamp(_measurer.Baseline(size, font, height), 0, height);
        return new RubyMetrics(above, height - above);
    }

    private void ApplyEmphasis(TextBox text, int start, int end, ComputedStyle? style, LineState line)
    {
        if (start == end || ResolveEmphasis(text, style) is not { } mark)
        {
            return;
        }
        var extent = mark.Extent;
        for (int i = start; i < end; i++)
        {
            var source = text.Fragments[i];
            if (source.Width > 0 && mark.AppliesTo(source.Text))
            {
                text.Fragments[i] = source with { Emphasis = mark };
                line.Texts.Add(new InlineText(text, i, i + 1, -extent.Above, extent.Above + extent.Below, 0));
            }
        }
    }

    private EmphasisMark? ResolveEmphasis(TextBox text, ComputedStyle? style, RubyMetrics? ruby = null)
    {
        if (style is null || style.Get(PropertyId.TextEmphasisStyle) is not { } markStyle
            || markStyle is CssKeyword { Name: "none" } || RubyMetrics.Mark(markStyle) is not { } symbol)
        {
            return null;
        }
        var size = ResolveFontSize(style);
        if (size <= 0)
        {
            return null;
        }

        var font = ResolveFontSpec(style);
        var markFont = FontFeatures.ForEmphasis(font);
        var markSize = size / 2;
        var occupied = ruby ?? FontBand(size, font);
        var band = FontBand(markSize, markFont);
        var shaped = _measurer.Shape(symbol, markSize, markFont);
        if (shaped.FallbackBounds is { } bounds)
        {
            band = band.WithFallback(bounds.Ascent, bounds.Descent);
        }
        var under = UnderText(text, style);
        var extent = occupied.WithAnnotation(band, under, out var baseline);
        return new EmphasisMark(symbol, markFont, markSize * markFont.SizeScale, shaped,
            baseline, band.Above, SkipMask(style.Get(PropertyId.TextEmphasisSkip)), extent);
    }

    private static bool UnderText(TextBox text, ComputedStyle style)
    {
        var position = style.Get(PropertyId.TextEmphasisPosition);
        if (style.Get(PropertyId.WritingMode) is CssKeyword { Name: "vertical-rl" or "vertical-lr" })
        {
            return position is CssValueList { Values: [_, CssKeyword { Name: "left" }] };
        }
        if (position is not CssKeyword { Name: "auto" })
        {
            return position is CssKeyword { Name: "under" } or CssValueList { Values: [CssKeyword { Name: "under" }, _] };
        }
        var element = text.TextNode?.ParentElement;
        for (var parent = text.Parent; element is null && parent is not null; parent = parent.Parent)
        {
            element = parent.Element;
        }
        return TextTransforms.PrimaryLanguage(element).Equals("zh", StringComparison.OrdinalIgnoreCase);
    }

    [Flags]
    internal enum SkipMarks
    {
        None = 0,
        Spaces = 1,
        Punctuation = 2,
        Symbols = 4,
        Narrow = 8,
    }

    private static SkipMarks SkipMask(CssValue value)
    {
        if (value is CssValueList list)
        {
            var flags = SkipMarks.None;
            foreach (var item in list.Values)
            {
                flags |= SkipMask(item);
            }
            return flags;
        }
        return value switch
        {
            CssKeyword { Name: "spaces" } => SkipMarks.Spaces,
            CssKeyword { Name: "punctuation" } => SkipMarks.Punctuation,
            CssKeyword { Name: "symbols" } => SkipMarks.Symbols,
            CssKeyword { Name: "narrow" } => SkipMarks.Narrow,
            _ => SkipMarks.None,
        };
    }

    internal sealed record EmphasisMark(string Text, FontSpec Font, double Size, ShapedRun Shaped,
        double BaselineShift, double Ascent, SkipMarks Skip, RubyMetrics Extent)
    {
        internal bool AppliesTo(string text)
        {
            for (var i = 0; i < text.Length;)
            {
                int length = StringInfo.GetNextTextElementLength(text.AsSpan(i));
                if (Visible(text.AsSpan(i, length)))
                {
                    return true;
                }
                i += length;
            }
            return false;
        }

        // Find the visual extent of each grapheme after bidi and
        // justification. Several characters can share one ligature.
        internal List<double> Centers(TextFragment source)
        {
            if (source.Form != VerticalForm.Sideways)
            {
                return [source.Width / 2];
            }
            var text = source.Text;
            var stops = StringInfo.ParseCombiningCharacters(text);
            var centers = new List<double>(stops.Length);
            if (source.Shaped is not { Glyphs.Length: > 0 } run)
            {
                Add(0, stops.Length, 0, source.Width, false);
                return centers;
            }
            if (run.SourceIndices is null && stops.Length == text.Length && run.Glyphs.Length == stops.Length)
            {
                for (int i = 0; i < stops.Length; i++)
                {
                    Add(i, i + 1, run.Glyphs[i].X, Limit(i) - run.LetterSpacing, false);
                }
                return centers;
            }

            var extents = new (double Left, double Right, bool Mapped)[stops.Length];
            for (var i = 0; i < run.Glyphs.Length; i++)
            {
                var offset = run.SourceIndices?[i] ?? i;
                int index = Array.BinarySearch(stops, offset);
                index = index >= 0 ? index : ~index - 1;
                if ((uint)index >= stops.Length)
                {
                    continue;
                }
                ref var entry = ref extents[index];
                var left = run.Glyphs[i].X;
                var right = Limit(i);
                entry = entry.Mapped ? (Math.Min(entry.Left, left), Math.Max(entry.Right, right), true) : (left, right, true);
            }

            var reverse = run.SourceIndices is { Length: > 1 } order && order[0] > order[^1];
            for (int i = 0; i < stops.Length;)
            {
                var next = i + 1;
                while (next < stops.Length && !extents[next].Mapped)
                {
                    next++;
                }
                if (extents[i].Mapped)
                {
                    Add(i, next, extents[i].Left, extents[i].Right - run.LetterSpacing, reverse);
                }
                i = next;
            }
            return centers;

            double Limit(int index) => index + 1 < run.Glyphs.Length ? run.Glyphs[index + 1].X : source.Width;

            void Add(int start, int end, double left, double right, bool reversed)
            {
                var width = (right - left) / (end - start);
                for (var i = start; i < end; i++)
                {
                    int stop = i + 1 < stops.Length ? stops[i + 1] : text.Length;
                    if (Visible(text.AsSpan(stops[i], stop - stops[i])))
                    {
                        centers.Add(left + ((reversed ? end - i - 1 : i - start) + .5) * width);
                    }
                }
            }
        }

        private bool Visible(ReadOnlySpan<char> cluster)
        {
            Rune.DecodeFromUtf16(cluster, out var first, out _);
            if ((Skip & SkipMarks.Narrow) != 0 && (SpacingBits(first.Value) & (32 | 64)) == 0)
            {
                return false;
            }

            var category = Rune.GetUnicodeCategory(first);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.OtherNotAssigned)
            {
                return false;
            }
            if (Rune.IsSeparator(first))
            {
                return cluster.Length > first.Utf16SequenceLength || (Skip & SkipMarks.Spaces) == 0;
            }
            if (Rune.IsPunctuation(first))
            {
                return (Skip & (SymbolPunctuation(first.Value) ? SkipMarks.Symbols : SkipMarks.Punctuation)) == 0;
            }
            return (Skip & SkipMarks.Symbols) == 0 || !Rune.IsSymbol(first);
        }

        // CSS Text Decoration 4 §3.5. These punctuation characters and
        // their fullwidth and small forms follow the symbols policy.
        private static bool SymbolPunctuation(int value)
            => value is '#' or '%' or '&' or '@' or 0x00A7 or 0x00B6 or 0x0609 or 0x060A or 0x066A
                or 0x2030 or 0x2031 or 0x204A or 0x204B or 0x2053 or 0x303D
                or 0xFE5F or 0xFE60 or 0xFE6A or 0xFE6B or 0xFF03 or 0xFF05 or 0xFF06 or 0xFF20;
    }
}
