// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout;

/// <summary>The physical direction from a form control's inline start to its inline end.</summary>
internal readonly record struct ControlAxis(bool Vertical, bool Reversed)
{
    internal static ControlAxis For(ComputedStyle style)
    {
        var writingMode = (style.Get(PropertyId.WritingMode) as CssKeyword)?.Name;
        bool vertical = writingMode is "vertical-rl" or "vertical-lr" or "sideways-rl" or "sideways-lr";
        bool rtl = style.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        return new(vertical, rtl ^ (writingMode == "sideways-lr"));
    }
}
