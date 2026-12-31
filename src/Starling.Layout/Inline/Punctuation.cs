// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Box;
using Starling.Layout.Text;

namespace Starling.Layout.Inline;

internal sealed partial class InlineLayout
{
    [Flags]
    private enum Punctuation
    {
        None = 0,
        TrimPrevious = 2,
        TrimCurrent = 4,
        Opening = 8,
        Closing = 16,
        Middle = 32,
        HangFirst = 64,
        HangLast = 128,
        Stop = 256,
    }

    private static bool FullWidthPunctuation(char c)
        => c is >= '\u3000' and <= '\u303f' or '\u30fb' or >= '\uff01' and <= '\uff65'
            or '\u00b7' or '\u2018' or '\u2019' or '\u201c' or '\u201d' or '\u2027';

    private static Punctuation PunctuationPair(int left, int right, int mode)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.PunctuationEdges(left, right, mode, SpacingData.Changes) is { } native)
        {
            return (Punctuation)(native & ~1);
        }
#endif
        var a = (mode & 11) == 8 && left is 0x2019 or 0x201d ? 6 : Kind(left, mode & 3, out _);
        var b = Kind(right, mode & 3, out var result);
        if (a == 2 && (b is 2 or 3 or 4 or 6 || b == 1 && (mode & 4) != 0))
        {
            result |= Punctuation.TrimPrevious;
        }
        if (b == 1 && (a is 1 or 3 or 4 or 5 || a == 2 && (mode & 4) == 0))
        {
            result |= Punctuation.TrimCurrent;
        }
        return result | (b switch
        {
            1 => Punctuation.Opening,
            2 => Punctuation.Closing,
            3 => Punctuation.Middle,
            _ => Punctuation.None,
        });

        static int Kind(int code, int language, out Punctuation hang)
        {
            hang = Punctuation.None;
            if (code < 0)
            {
                return 0;
            }
            var bits = SpacingBits(code);
            var category = bits & 15;
            var wide = code is >= 0x3000 and <= 0x303f || (bits & 64) != 0;
            if (category is 6 or 7 || code is 34 or 39)
            {
                hang = Punctuation.HangFirst | Punctuation.HangLast;
            }
            else if (category == 4 || code == 0x3000)
            {
                hang = Punctuation.HangFirst;
            }
            else if (category == 5)
            {
                hang = Punctuation.HangLast;
            }
            if (code is ',' or '.' or 0x60c or 0x6d4 or 0x3001 or 0x3002 or 0xff0c or 0xff0e
                or >= 0xfe50 and <= 0xfe52 or 0xff61 or 0xff64)
            {
                hang |= Punctuation.Stop;
            }
            return code switch
            {
                0x3000 => 4,
                0x2018 or 0x201c => 1,
                0x2019 or 0x201d => 2,
                0xb7 or 0x2027 or 0x30fb => 3,
                0xff1a or 0xff1b => language == 1 ? 2 : 3,
                0x3001 or 0x3002 or 0xff0c or 0xff0e => language == 2 ? 3 : 2,
                _ when category == 4 => wide ? 1 : 5,
                _ when category == 5 => wide ? 2 : 6,
                _ => 0,
            };
        }
    }

    private static int DotConvention(TextBox owner)
    {
        var element = owner.TextNode?.ParentNode as Element ?? owner.Element ?? owner.Parent?.Element;
        if (element is null)
        {
            return 0;
        }
        var lang = HtmlLanguage.Resolve(element);
        if (!lang.Equals("zh", StringComparison.OrdinalIgnoreCase) && !lang.StartsWith("zh-", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }
        return lang.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase)
            || lang.StartsWith("zh-TW", StringComparison.OrdinalIgnoreCase)
            || lang.StartsWith("zh-HK", StringComparison.OrdinalIgnoreCase)
            || lang.StartsWith("zh-MO", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
    }

    private static bool TrimsOpening(CssValue? trim, LineState line)
        => trim is CssKeyword { Name: "trim-all" or "trim-both" or "trim-start" }
            || trim is CssKeyword { Name: "space-first" } && line.Lines.Count != 0 && !line.Lines[^1].ForcedBreak;

    private Punctuation TrimPunctuation(TextBox owner, ref Token token, ComputedStyle? style,
        List<(TextBox Owner, int Index)> fragments, double size, FontSpec font, double tracking,
        bool atStart, bool adjacent, ref double x, double y)
    {
        var c = token.Text[0];
        if (!FullWidthPunctuation(c) && c is not (')' or ']' or '}'))
        {
            return Punctuation.None;
        }
        var trim = style?.Get(PropertyId.TextSpacingTrim);
        if (trim is CssKeyword { Name: "space-all" })
        {
            return Punctuation.None;
        }
        var prior = -1;
        var mode = DotConvention(owner);
        TextBox? previous = null;
        var previousIndex = -1;
        if (!atStart && adjacent && fragments.Count > 0)
        {
            (previous, previousIndex) = fragments[^1];
            var fragment = previous.Fragments[previousIndex];
            if (fragment.Text.Length > 0 && fragment.Y == y && Math.Abs(fragment.X + fragment.Width - x) <= WrapTolerance)
            {
                prior = fragment.Text[^1];
                var previousSize = previous != owner ? ResolveFontSize(previous.Style) : size;
                if (previousSize < size)
                {
                    mode |= 4;
                }
                if (prior is 0x2019 or 0x201d && fragment.Width - ResolveSpacing(previous.Style, PropertyId.LetterSpacing, previousSize) <= previousSize * 0.55)
                {
                    mode |= 8;
                }
            }
        }
        var pair = PunctuationPair(prior, c, mode);
        if ((pair & Punctuation.TrimPrevious) != 0 && previous is not null
            && previous.Style?.Get(PropertyId.TextSpacingTrim) is not CssKeyword { Name: "space-all" })
        {
            x -= TrimClosing(previous, previousIndex);
        }
        if ((pair & Punctuation.TrimCurrent) != 0
            || (pair & Punctuation.Opening) != 0 && atStart && TrimsOpening(trim, _lineStates.Peek())
            || (pair & (Punctuation.Opening | Punctuation.Closing | Punctuation.Middle)) != 0 && trim is CssKeyword { Name: "trim-all" }
            || (pair & Punctuation.Closing) != 0 && x + token.Advance > LineRight + WrapTolerance)
        {
            if (HalfWidthShape(token.Text, token.Advance, size, font, tracking) is { } half)
            {
                token = token with { Advance = half.Advance, Shaped = half };
            }
        }
        return pair;
    }

    private double TrimClosing(TextBox box, int index)
    {
        var f = box.Fragments[index];
        var style = index < box.FirstLineFragments ? box.FirstLineStyle ?? box.Style : box.Style;
        var size = ResolveFontSize(style);
        if (HalfWidthShape(f.Text, f.Width, size, ResolveFontSpec(style), ResolveSpacing(style, PropertyId.LetterSpacing, size)) is not { } half)
        {
            return 0;
        }
        box.Fragments[index] = f with { Shaped = half, Width = half.Advance };
        return f.Width - half.Advance;
    }

    private ShapedRun? HalfWidthShape(string text, double width, double size, FontSpec spec, double tracking)
    {
        if (width - tracking <= size * 0.55 || text.Length != 1)
        {
            return null;
        }
        // The horizontal shaper measures the logical inline axis. The
        // OpenType halt feature changes bearings without substituting hwid.
        const uint Halt = 0x68616c74;
        foreach (var feature in spec.Features)
        {
            if (feature.Tag is Halt or 0x70616c74 or 0x7668616c or 0x7670616c)
            {
                return null;
            }
        }
        var font = spec with { Features = spec.Features.Add(new FontFeature(Halt, 1)) };
        var half = _measurer.Shape(text, size, font).WithLetterSpacing(text, tracking);
        return half.Advance > 0 && half.Advance < width - WrapTolerance ? half : null;
    }

    private void TrimLinePunctuation(List<(TextBox Owner, int Index)> fragments)
    {
        var line = double.NaN;
        for (var i = fragments.Count - 1; i >= 0; i--)
        {
            var (owner, index) = fragments[i];
            var f = owner.Fragments[index];
            if (f.Y == line || f.Width == 0 || f.Text.Length == 0)
            {
                continue;
            }
            line = f.Y;
            if (FullWidthPunctuation(f.Text[^1]) && owner.Style?.Get(PropertyId.TextSpacingTrim) is CssKeyword { Name: "trim-both" }
                && (PunctuationPair(-1, f.Text[^1], DotConvention(owner)) & Punctuation.Closing) != 0)
            {
                TrimClosing(owner, index);
            }
        }
    }
}
