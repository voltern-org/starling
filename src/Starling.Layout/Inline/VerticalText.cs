// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout.Box;
using Starling.Layout.Text;

namespace Starling.Layout.Inline;

internal sealed partial class InlineLayout
{
    private const int ContinuesBefore = 32;
    private const int ContinuesAfter = 64;

    private static int Combination(ComputedStyle? style)
        => style?.Get(PropertyId.TextCombineUpright) switch
        {
            CssKeyword { Name: "all" } => 1,
            CssValueList { Values: [CssKeyword { Name: "digits" }, CssNumber n] } => (int)Math.Clamp(n.Value, 2, 4),
            _ => 0,
        };

    private static int VerticalMode(ComputedStyle? style, TextRun run)
    {
        if (style?.Get(PropertyId.WritingMode) is not CssKeyword { Name: "vertical-rl" or "vertical-lr" })
        {
            return 0;
        }
        var orientation = style.Get(PropertyId.TextOrientation) switch
        {
            CssKeyword { Name: "sideways" } => 0,
            CssKeyword { Name: "upright" } => 1,
            _ => 2,
        };
        return orientation | (Combination(style) << 2) | run.Continuation;
    }

    private static void MarkTextBoundaries(List<InlineRun> runs, bool vertical)
    {
        TextRun? before = null;
        foreach (var item in runs)
        {
            if (item is InlineBoxEdgeRun or OutOfFlowRun or FloatRun)
            {
                continue;
            }
            if (item is not TextRun { Text.Length: > 0 } after)
            {
                before = null;
                continue;
            }
            if (after.SourceOffset == 0)
            {
                after.Owner.TransformContext = TransformMode.None;
            }
            if (before is not null && !ReferenceEquals(before.Owner, after.Owner))
            {
                if ((TextTransforms.Mode(after.Style) & TransformMode.Case) != 0)
                {
                    after.Owner.TransformContext |= CharacterTransform.Context(before.Text, before: true);
                }
                if (before.Text.Contains('Σ') || before.Text.Contains('ή'))
                {
                    before.Owner.TransformContext |= CharacterTransform.Context(after.Text, before: false);
                }
                if (after.Text[0] is ' ' or '\t' or '\r' or '\n' && after.Text.AsSpan().ContainsAny('\n', '\r'))
                {
                    after.Owner.TransformContext |= CharacterTransform.SegmentContext(before.Text, before: true);
                }
                if (before.Text[^1] is ' ' or '\t' or '\r' or '\n' && before.Text.AsSpan().ContainsAny('\n', '\r'))
                {
                    before.Owner.TransformContext |= CharacterTransform.SegmentContext(after.Text, before: false);
                }
            }
            // A shared combining ancestor cannot combine part of a sequence
            // interrupted by a box boundary. Independent siblings can still do so.
            if (vertical && before is not null && Combination(before.Style) != 0 && Combination(after.Style) != 0)
            {
                var shared = Combination(CommonStyle(before.Owner, after.Owner));
                if (shared == 1 || shared > 1 && char.IsAsciiDigit(before.Text[^1]) && char.IsAsciiDigit(after.Text[0]))
                {
                    before.Continuation |= ContinuesAfter;
                    after.Continuation |= ContinuesBefore;
                }
            }
            before = after;
        }
    }

    private static byte[]? VerticalForms(string text, int mode)
    {
        if (mode == 0 || text.Length == 0)
        {
            return null;
        }
        var forms = new byte[text.Length];
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.TryVerticalForms(text, mode, SpacingData.Changes, forms))
        {
            return forms;
        }
#endif
        var limit = (mode >> 2) & 7;
        var orientation = mode & 3;
        if (limit == 1 && (mode & (ContinuesBefore | ContinuesAfter)) == 0)
        {
            forms[0] = 2;
            return forms;
        }
        for (var i = 0; i < text.Length;)
        {
            if (limit >= 2 && IsDigit(text[i]))
            {
                var start = i;
                do
                {
                    forms[i++] = (byte)(orientation == 1 ? 1 : 0);
                }
                while (i < text.Length && IsDigit(text[i]));
                if (i - start <= limit && (start > 0 || (mode & ContinuesBefore) == 0)
                    && (i < text.Length || (mode & ContinuesAfter) == 0))
                {
                    forms[start] = (byte)(i - start + 2);
                }
                continue;
            }
            Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var length);
            var intrinsicTurn = VerticalTurn(rune.Value) || text[i] == ' ' && i > 0 && i + 1 < text.Length
                && VerticalTurn(text[i - 1]) && VerticalTurn(text[i + 1]);
            if (!intrinsicTurn && (orientation == 1 || orientation == 2 && (SpacingBits(rune.Value) & 128) != 0))
            {
                forms[i] = 1;
            }
            i += length;
        }
        return forms;

        static bool IsDigit(char c) => char.IsAsciiDigit(c) || c is >= '０' and <= '９';

        static bool VerticalTurn(int code) => code is >= 0x1800 and <= 0x18aa or >= 0xa840 and <= 0xa877 or >= 0x11660 and <= 0x1166c;
    }

    private Token Compose(string text, double size, FontSpec spec, bool directionalOverride = false)
    {
        if (StringInfo.GetNextTextElementLength(text) < text.Length && !Ascii.IsValid(text))
        {
            text = CharacterTransform.Apply(text, TransformMode.Narrow);
        }
        // Inside a combination, preserved trailing spaces occupy their full width.
        var source = text.EndsWith(' ') ? text.Replace(' ', '\u00a0') : text;
        var shaped = _measurer.Shape(source, size, spec);
        if (shaped.Advance > size)
        {
            // Prefer a width variant over mechanical compression if it
            // fits the entire composition in the available square.
            ReadOnlySpan<uint> tags = [0x68776964, 0x74776964, 0x71776964]; // hwid, twid, qwid
            foreach (var tag in tags)
            {
                var candidate = _measurer.Shape(source, size, spec with { Features = spec.Features.Add(new FontFeature(tag, 1)) });
                if (candidate.Advance > 0 && candidate.Advance <= size + WrapTolerance)
                {
                    shaped = candidate;
                    break;
                }
            }
        }
        if (directionalOverride)
        {
            shaped = shaped.WithBidiDirection(spec.RightToLeft == true, null, false, false);
        }
        return new Token(text, shaped, size, false, false, 0, Form: VerticalForm.Combined);
    }

    // Choose a hyphenation point for the word as a whole. Each upright
    // grapheme, including the inserted mark, still occupies its own cell.
    private Token UprightWord(string text, double size, FontSpec spec, double tracking)
    {
        using var cells = new TokenBuffer();
        var advance = 0d;
        var offset = 0;
        while (offset < text.Length)
        {
            var cell = UprightUnit(text, ref offset, size, spec, tracking);
            cells.Add(cell);
            advance += cell.Advance;
        }
        return new Token(text, new GlyphShapedRun([], advance), advance, false, false, 0,
            Form: VerticalForm.Upright, Cells: cells.ToArray());
    }

    private Token UprightUnit(string segment, ref int offset, double size, FontSpec spec, double tracking)
    {
        var length = StringInfo.GetNextTextElementLength(segment.AsSpan(offset));
        var unit = segment.Substring(offset, length);
        offset += length;
        var shaped = _measurer.Shape(unit, size, spec);
        if (unit == "\u00a0" && shaped.Advance < size && _measurer.Shape(" ", size, spec) is { } space && space.Advance == size)
        {
            shaped = space;
        }
        var advance = shaped.Advance == 0 ? 0 : size + tracking;
        foreach (var feature in spec.Features)
        {
            if (feature.Enabled && feature.Tag is 0x68616c74 or 0x7668616c or 0x70616c74 or 0x7670616c)
            {
                advance = shaped.Advance + tracking;
                break;
            }
        }
        return new Token(unit, shaped, advance, false, false, 0, Form: VerticalForm.Upright);
    }
}
