// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

/// <summary>
/// Value equality for <see cref="CssValue"/> that looks inside list members. A record's own
/// <c>Equals</c> compares a list member by reference, so two computations of the same
/// <c>transform</c> or <c>font-family</c> are unequal to it.
/// </summary>
internal static class CssValueEquality
{
    // A kind missing here falls back to record equality, which can only report a false difference.
    public static bool DeepEquals(CssValue? a, CssValue? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        switch (a, b)
        {
            case (CssValueList la, CssValueList lb):
                return AllDeepEqual(la.Values, lb.Values);
            case (CssPositionOption pa, CssPositionOption pb):
                return pa.Name == pb.Name && pa.Tactics.Span.SequenceEqual(pb.Tactics.Span) && DeepEquals(pa.Area, pb.Area);
            case (CssFunctionValue fa, CssFunctionValue fb):
                return string.Equals(fa.Name, fb.Name, StringComparison.Ordinal)
                    && AllDeepEqual(fa.Arguments, fb.Arguments);
            case (CssBoxShadow sa, CssBoxShadow sb):
                return sa.Layers.SequenceEqual(sb.Layers);
            case (CssTextShadow sa, CssTextShadow sb):
                return sa.Layers.SequenceEqual(sb.Layers);
            case (CssGradient ga, CssGradient gb):
                return ga.Stops.SequenceEqual(gb.Stops) && (ga with { Stops = gb.Stops }).Equals(gb);
            default:
                return a.Equals(b);
        }
    }

    private static bool AllDeepEqual(IReadOnlyList<CssValue> a, IReadOnlyList<CssValue> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (!DeepEquals(a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }
}
