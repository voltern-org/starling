// SPDX-License-Identifier: Apache-2.0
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
    // CSS Text 4 §8.4.1. A spacing boundary can occur inside a word
    // even when line breaking is suppressed (pre, nowrap or keep-all).
    private static bool SpacingBoundary(string text, int offset, bool punctuation)
    {
        if (offset == text.Length || char.IsLowSurrogate(text[offset]))
        {
            return false;
        }
        var before = text[offset - 1];
        var after = text[offset];
        if ((FullWidthPunctuation(before) || FullWidthPunctuation(after)) && !IsSpacingMark(after))
        {
            return true;
        }
        if (punctuation && (before == '«' || after is '»' or ':' or ';' or '!' or '?'))
        {
            return true;
        }
        if (before < 0x2e80 && after < 0x2e80 && (before < 0x300 || !IsSpacingMark(before)))
        {
            return false;
        }
        var left = SpacingScalar(text.AsSpan(0, offset), last: true);
        var right = SpacingScalar(text.AsSpan(offset), last: false);
        return left >= 0 && right >= 0 && SpacingPair(left, right, 3) == 2;
    }

    private static int SpacingScalar(ReadOnlySpan<char> text, bool last)
    {
        while (!text.IsEmpty)
        {
            Rune rune;
            var status = last
                ? Rune.DecodeLastFromUtf16(text, out rune, out var count)
                : Rune.DecodeFromUtf16(text, out rune, out count);
            if (status != System.Buffers.OperationStatus.Done)
            {
                return -1;
            }
            if (rune.Value < 0x300 || !IsSpacingMark(rune.Value))
            {
                return rune.Value;
            }
            // A mark at a fragment boundary belongs to the previous base.
            if (!last)
            {
                return -1;
            }
            text = text[..^count];
        }
        return -1;
    }

    private static bool IsSpacingMark(int code) => (SpacingBits(code) & 15) == 3;

    private static int SpacingBits(int code)
    {
        var changes = SpacingData.Changes;
        var left = 0;
        var right = changes.Length;
        while (left + 1 < right)
        {
            var mid = (left + right) / 2;
            if (changes[mid] >> 8 <= code)
            {
                left = mid;
            }
            else
            {
                right = mid;
            }
        }
        return changes[left] & 255;
    }

    private static int SpacingPair(int left, int right, int mode)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.AutoSpacing(left, right, mode, SpacingData.Changes) is { } native)
        {
            return native;
        }
#endif
        if ((mode & 48) == 32)
        {
            return 1;
        }
        var a = SpacingBits(left);
        var b = SpacingBits(right);
        if ((mode & 4) != 0 && (a & 15) != 9 && (b & 15) != 9)
        {
            if (right is ':' or '»' || left == '«')
            {
                return 4;
            }
            if (right is ';' or '!' or '?' && left is not (';' or '!' or '?'))
            {
                return 3;
            }
        }
        var first = Kind(left, a, (mode >> 6) & 3);
        var second = Kind(right, b, mode >> 8);
        return (first == 1 || second == 1)
            && (first + second == 3 && (mode & 1) != 0 || first + second == 4 && (mode & 2) != 0) ? 2 : 1;

        static int Kind(int code, int bits, int orientation)
        {
            var category = bits & 15;
            if (category is >= 4 and <= 8)
            {
                return 0;
            }
            if (code is >= 0x3041 and <= 0x30ff or >= 0x31c0 and <= 0x31ff || (bits & 16) != 0)
            {
                return 1;
            }
            if (orientation == 1 || orientation == 2 && bits >= 128 || (bits & 64) != 0)
            {
                return 0;
            }
            return category == 2 ? 3 : category is 1 or 3 && (bits & 32) == 0 ? 2 : 0;
        }
    }

    private static int AutospaceMode(CssValue? value)
    {
        if (value is CssValueList list)
        {
            var mode = 0;
            foreach (var entry in list.Values)
            {
                mode |= Component(entry);
            }
            return mode;
        }
        return Component(value);

        static int Component(CssValue? keyword) => keyword switch
        {
            CssKeyword { Name: "normal" or "auto" } or null => 3,
            CssKeyword { Name: "ideograph-alpha" } => 1,
            CssKeyword { Name: "ideograph-numeric" } => 2,
            CssKeyword { Name: "punctuation" } => 4,
            CssKeyword { Name: "replace" } => 16,
            _ => 0,
        };
    }

    private static bool FrenchSpacing(TextBox owner, int mode)
    {
        if ((mode & 4) == 0 || (owner.TextNode?.ParentNode as Element ?? owner.Element ?? owner.Parent?.Element) is not { } element)
        {
            return false;
        }
        var language = HtmlLanguage.Resolve(element);
        return language.Equals("fr", StringComparison.OrdinalIgnoreCase) || language.StartsWith("fr-", StringComparison.OrdinalIgnoreCase);
    }

    private static int SpacingOrientation(ComputedStyle? style)
    {
        if (style?.Get(PropertyId.WritingMode) is not CssKeyword { Name: "vertical-rl" or "vertical-lr" })
        {
            return 0;
        }
        return style.Get(PropertyId.TextOrientation) switch
        {
            CssKeyword { Name: "upright" } => 1,
            _ when style.Get(PropertyId.TextCombineUpright) is CssKeyword { Name: "all" } => 1,
            CssKeyword { Name: "sideways" } => 0,
            _ => 2,
        };
    }

    // Remove the space before shaping so its kerning pairs cannot
    // affect the remaining text. Cross-element pairs resolve at layout.
    private static string RemoveReplacedSpaces(string text, int mode, int orientation)
    {
        mode |= 32 | (orientation << 6) | (orientation << 8);
        StringBuilder? result = null;
        var start = 0;
        for (var i = text.IndexOf(' '); i >= 0; i = text.IndexOf(' ', i + 1))
        {
            var left = SpacingScalar(text.AsSpan(0, i), last: true);
            var right = SpacingScalar(text.AsSpan(i + 1), last: false);
            if (left >= 0 && right >= 0 && SpacingPair(left, right, mode) > 1)
            {
                result ??= new StringBuilder(text.Length);
                result.Append(text.AsSpan(start, i - start));
                start = i + 1;
            }
        }
        return result is null ? text : result.Append(text.AsSpan(start)).ToString();
    }

    private static double ScriptSpacing(TextBox before, string left, TextBox after, string right,
        ComputedStyle? style, bool replace = false, bool leftRtl = false, bool rightRtl = false)
    {
        if (left.Length == 0 || right.Length == 0)
        {
            return 0;
        }
        var a = leftRtl ? left[0] : left[^1];
        var b = rightRtl ? right[^1] : right[0];
        if (a < 0x300 && b < 0x2e80 && a != '«' && b is not ('»' or ':' or ';' or '!' or '?'))
        {
            return 0;
        }
        if (!ReferenceEquals(before, after))
        {
            style = CommonStyle(before, after) ?? style;
        }
        var mode = AutospaceMode(style?.Get(PropertyId.TextAutospace));
        if (!FrenchSpacing(after, mode))
        {
            mode &= ~4;
        }
        if ((mode & 7) == 0 || replace && (mode & 16) == 0)
        {
            return 0;
        }
        var first = SpacingScalar(left, !leftRtl);
        var second = SpacingScalar(right, rightRtl);
        if (first < 0 || second < 0)
        {
            return 0;
        }
        mode |= SpacingOrientation(before.Style) << 6 | SpacingOrientation(after.Style) << 8;
        var kind = SpacingPair(first, second, mode | (replace ? 32 : 0));
        if (kind == 2)
        {
            return style?.TextAutospacePx ?? 2;
        }
        if (kind is 3 or 4)
        {
            var size = style?.Get(PropertyId.FontSize) is CssLength px ? px.Value : 16;
            return size * (kind == 3 ? 0.2 : 0.25);
        }
        return 0;
    }

    // Account for spacing in the fit test. Commit it only if both
    // characters remain on the same line after breaking.
    private static double SpacingBefore(List<(TextBox Owner, int Index)> fragments, TextBox owner, string text,
        ComputedStyle? style, double x, double y, out bool replacesSpace)
    {
        replacesSpace = false;
        if (fragments.Count == 0 || text.Length == 0)
        {
            return 0;
        }
        var last = fragments.Count - 1;
        var (previous, index) = fragments[last];
        var fragment = previous.Fragments[index];
        if (fragment.Form == VerticalForm.Combined || fragment.Y != y || Math.Abs(fragment.X + fragment.Width - x) > 0.0001)
        {
            return 0;
        }
        if (fragment.Text == " " && last > 0)
        {
            var (prior, position) = fragments[last - 1];
            var word = prior.Fragments[position];
            if (word.Y == y && Math.Abs(word.X + word.Width - fragment.X) <= 0.0001)
            {
                var amount = ScriptSpacing(prior, word.Text, owner, text, style, replace: true);
                if (amount > 0)
                {
                    replacesSpace = true;
                    return amount - fragment.Width;
                }
            }
            return 0;
        }
        return ScriptSpacing(previous, fragment.Text, owner, text, style);
    }
}
