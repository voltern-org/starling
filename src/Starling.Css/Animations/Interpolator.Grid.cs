// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Tokenizer;
using Starling.Css.Values;

namespace Starling.Css.Animations;

public static partial class Interpolator
{
    // CSS Grid 2 §7.2.3.3. Pair actual tracks. The line name lists between
    // them switch discretely and do not contribute to the track count.
    // Null progress combines a keyframe additively with the underlying list.
    private static CssValue? InterpolateGridTracks(CssValue from, CssValue to, double? progress)
    {
        if (from is CssKeyword { Name: "none" or "subgrid" } || to is CssKeyword { Name: "none" or "subgrid" })
        {
            return null;
        }

        if (from is not CssValueList && to is not CssValueList)
        {
            return CombineGridTrack(from, to, progress);
        }

        IReadOnlyList<CssValue> a = from is CssValueList left ? left.Values : [from];
        IReadOnlyList<CssValue> b = to is CssValueList right ? right.Values : [to];
        if (a is [CssKeyword { Name: "subgrid" }, ..] || b is [CssKeyword { Name: "subgrid" }, ..])
        {
            return null;
        }

        var keepStart = progress is < 0.5;
        var unchanged = progress is 0 or 1;
        var result = new CssValue[keepStart ? a.Count : b.Count];
        int i = 0, j = 0;
        while (true)
        {
            SkipLineNames(a, ref i, keepStart);
            SkipLineNames(b, ref j, !keepStart);
            if (i == a.Count || j == b.Count)
            {
                if (i != a.Count || j != b.Count)
                {
                    return null;
                }

                return unchanged ? (keepStart ? from : to) : new CssValueList(result);
            }

            var combined = CombineGridTrack(a[i], b[j], progress);
            if (combined is null)
            {
                return null;
            }
            unchanged = unchanged && combined == (keepStart ? a[i] : b[j]);
            result[keepStart ? i : j] = combined;
            i++;
            j++;
        }

        void SkipLineNames(IReadOnlyList<CssValue> list, ref int index, bool keep)
        {
            while (index < list.Count && list[index] is CssFunctionValue { Name: nameof(CssTokenType.LeftSquare) })
            {
                if (keep)
                {
                    result[index] = list[index];
                }

                index++;
            }
        }
    }

    private static CssValue? CombineGridTrack(CssValue from, CssValue to, double? progress)
    {
        if (from is CssFunctionValue { Name: "repeat" } || to is CssFunctionValue { Name: "repeat" })
        {
            // The repetition count and the number of tracks in each copy
            // must agree. An automatic repetition has no computed count.
            if (from is not CssFunctionValue { Name: "repeat", Arguments: [CssNumber n, var a] }
                || to is not CssFunctionValue { Name: "repeat", Arguments: [CssNumber m, var b] }
                || n.Value != m.Value || InterpolateGridTracks(a, b, progress) is not { } body)
            {
                return null;
            }

            return new CssFunctionValue("repeat", [n, body]);
        }

        if (from is CssFunctionValue { Name: "minmax" or "fit-content" } x
            && to is CssFunctionValue y && x.Name == y.Name && x.Arguments.Count == y.Arguments.Count)
        {
            var args = new CssValue[x.Arguments.Count];
            for (var i = 0; i < args.Length; i++)
            {
                args[i] = CombineGridBreadth(x.Arguments[i], y.Arguments[i], progress);
            }
            return new CssFunctionValue(x.Name, args);
        }

        return CombineGridBreadth(from, to, progress);
    }

    private static CssValue CombineGridBreadth(CssValue from, CssValue to, double? progress)
    {
        if (from is CssDimension { Unit: "fr" } a && to is CssDimension { Unit: "fr" } b)
        {
            var factor = progress is { } p ? Lerp(a.Value, b.Value, p) : a.Value + b.Value;
            return new CssDimension(Math.Max(0, factor), "fr");
        }

        if (from is CssLength or CssPercentage or CssCalc or CssNumber { Value: 0 }
            && to is CssLength or CssPercentage or CssCalc or CssNumber { Value: 0 })
        {
            return progress is { } t ? InterpolateDimensions(from, to, t, pair: false)
                : Sum(from, to) ?? CombineSizes(from, to, null)?.Calculation ?? to;
        }

        return progress is < 0.5 ? from : to;
    }
}
