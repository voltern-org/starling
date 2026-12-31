// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;

namespace Starling.Css.Values;

internal static class CssOpacity
{
    internal static bool AppliesTo(PropertyId property)
        => property is PropertyId.Opacity or PropertyId.ShapeImageThreshold or PropertyId.FillOpacity
            or PropertyId.StrokeOpacity or PropertyId.StopOpacity or PropertyId.FloodOpacity;

    // A percentage is a number on the same scale as its numeric counterpart.
    // Keep the unclamped endpoint when interpolating or adding keyframes.
    internal static CssValue Number(CssValue value)
        => value is CssPercentage percent ? new CssNumber(percent.Value / 100) : value;

    internal static CssValue Compute(PropertyId property, CssValue value)
    {
        if (!AppliesTo(property))
        {
            return value;
        }

        return value switch
        {
            CssPercentage percent => new CssNumber(Math.Clamp(percent.Value / 100, 0, 1)),
            CssNumber { Value: < 0 or > 1 } number => new CssNumber(Math.Clamp(number.Value, 0, 1)),
            _ => value,
        };
    }
}
