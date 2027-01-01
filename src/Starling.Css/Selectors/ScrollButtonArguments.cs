// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using Starling.Common.Text;

namespace Starling.Css.Selectors;

/// <summary>CSS Overflow 5 §3.2: the argument of <c>::scroll-button()</c>.
/// Logical arguments select a physical button according to the originating
/// element's writing mode and direction.</summary>
internal static class ScrollButtonArguments
{
    internal const string All = "*";

    private static readonly FrozenSet<string> s_directions = FrozenSet.ToFrozenSet(
        ["up", "down", "left", "right", "block-start", "block-end", "inline-start", "inline-end", "prev", "next"],
        StringComparer.Ordinal);

    internal static bool IsValid(string direction) => direction == All || s_directions.Contains(direction);

    internal static string Normalize(string direction) => AsciiCase.Lowercase(direction);

    /// <summary>Whether a selector argument selects the queried pseudo-element
    /// in the originating element's writing mode.</summary>
    internal static bool Matches(string selectorArgument, string queriedArgument, string? writingMode, string? direction)
    {
        if (selectorArgument == All)
        {
            return true;
        }

        if (queriedArgument == All)
        {
            return false;
        }

        return AsciiCase.EqualsIgnoreCase(
            Physical(selectorArgument, writingMode, direction),
            Physical(queriedArgument, writingMode, direction));
    }

    /// <summary>The physical direction keyword of a logical direction.
    /// <c>prev</c> and <c>next</c> depend on scrollable overflow, so they keep
    /// their keyword and match only the same keyword.</summary>
    internal static string Physical(string argument, string? writingMode, string? direction)
    {
        var lower = AsciiCase.Lowercase(argument);
        if (lower is not ("block-start" or "block-end" or "inline-start" or "inline-end"))
        {
            return lower;
        }

        var mode = writingMode is null ? "horizontal-tb" : AsciiCase.Lowercase(writingMode);
        var textDirection = direction is null ? "ltr" : AsciiCase.Lowercase(direction);
        var vertical = mode.StartsWith("vertical", StringComparison.Ordinal)
            || mode.StartsWith("sideways", StringComparison.Ordinal);
        var rightToLeft = mode is "vertical-rl" or "sideways-rl";
        var ltr = !AsciiCase.EqualsIgnoreCase(textDirection, "rtl") ^ (mode == "sideways-lr");
        int blockStart;
        int blockEnd;
        int inlineStart;
        int inlineEnd;
        if (!vertical)
        {
            blockStart = 0;
            blockEnd = 2;
            (inlineStart, inlineEnd) = ltr ? (3, 1) : (1, 3);
        }
        else if (rightToLeft)
        {
            blockStart = 1;
            blockEnd = 3;
            (inlineStart, inlineEnd) = ltr ? (0, 2) : (2, 0);
        }
        else
        {
            blockStart = 3;
            blockEnd = 1;
            (inlineStart, inlineEnd) = ltr ? (0, 2) : (2, 0);
        }

        var side = lower switch
        {
            "block-start" => blockStart,
            "block-end" => blockEnd,
            "inline-start" => inlineStart,
            _ => inlineEnd,
        };
        return side switch
        {
            0 => "up",
            1 => "right",
            2 => "down",
            _ => "left",
        };
    }
}
