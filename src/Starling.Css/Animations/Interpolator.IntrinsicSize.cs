// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Css.Animations;

public static partial class Interpolator
{
    private static bool IsIntrinsicSize(PropertyId id)
        => id is PropertyId.ContainIntrinsicWidth or PropertyId.ContainIntrinsicHeight
            or PropertyId.ContainIntrinsicInlineSize or PropertyId.ContainIntrinsicBlockSize;

    // CSS Sizing 4 §5.2. Only matching prefixes with two length fallbacks
    // can blend. The auto keyword itself remains in the computed result.
    private static CssValue? CombineIntrinsicSize(CssValue from, CssValue to, double? progress)
    {
        CssKeyword? prefix = null;
        if (from is CssValueList { Values: [CssKeyword { Name: "auto" } automatic, var start] }
            && to is CssValueList { Values: [CssKeyword { Name: "auto" }, var end] })
        {
            prefix = automatic;
            from = start;
            to = end;
        }

        if (from is not (CssLength or CssCalc or CssNumber { Value: 0 }) || to is not (CssLength or CssCalc or CssNumber { Value: 0 }))
        {
            return null;
        }

        var length = progress is { } t ? InterpolateDimensions(from, to, t, pair: false)
            : Sum(from, to) ?? CombineSizes(from, to, null)?.Calculation;
        return length is null || prefix is null ? length : new CssValueList([prefix, length]);
    }
}
