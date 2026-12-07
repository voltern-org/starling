// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Inline;

internal readonly record struct WhiteSpaceMode
{
    private enum CollapseMode
    {
        Collapse = 0,
        Discard,
        Preserve,
        PreserveBreaks,
        PreserveSpaces,
        BreakSpaces,
    }

    private CollapseMode Collapse { get; init; }
    public bool Wrap { get; private init; }
    public bool CollapseSpaces => Collapse is CollapseMode.Collapse or CollapseMode.PreserveBreaks or CollapseMode.Discard;
    public bool DiscardSpaces => Collapse == CollapseMode.Discard;
    public bool PreserveSpaces => !CollapseSpaces;
    public bool PreserveNewlines => Collapse is CollapseMode.Preserve or CollapseMode.PreserveBreaks or CollapseMode.BreakSpaces;
    public bool BreakSpaces => Collapse == CollapseMode.BreakSpaces;

    public static bool IsOtherSpaceSeparator(char c)
        => c is '\u1680' or (>= '\u2000' and <= '\u200A') or '\u202F' or '\u205F' or '\u3000';

    public static bool IsTrimmableSpace(string text)
    {
        foreach (var c in text)
        {
            if (c is not (' ' or '\t' or '\u1680'))
            {
                return false;
            }
        }

        return text.Length > 0;
    }

    public static WhiteSpaceMode Resolve(ComputedStyle? style)
    {
        var collapse = (style?.Get(PropertyId.WhiteSpaceCollapse) as CssKeyword)?.Name switch
        {
            "discard" => CollapseMode.Discard,
            "preserve" => CollapseMode.Preserve,
            "preserve-breaks" => CollapseMode.PreserveBreaks,
            "preserve-spaces" => CollapseMode.PreserveSpaces,
            "break-spaces" => CollapseMode.BreakSpaces,
            _ => CollapseMode.Collapse,
        };

        return new WhiteSpaceMode
        {
            Collapse = collapse,
            Wrap = style?.Get(PropertyId.TextWrapMode) is not CssKeyword { Name: "nowrap" },
        };
    }
}
