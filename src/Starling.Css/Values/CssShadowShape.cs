// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

// CSS Backgrounds 3 §6.1. Color and inset surround a contiguous group
// of two to four lengths. The same order applies to specified and
// computed shadows. Each component fits in two bits.
internal readonly record struct CssShadowShape(int Encoded)
{
    internal int LengthStart => Encoded & 7;
    internal int LengthCount => (Encoded >> 3) & 7;
    internal int ColorIndex => ((Encoded >> 6) & 7) - 1;
    internal bool Inset => (Encoded >> 9) != 0;

    internal static int Component(CssValue value) => value switch
    {
        CssLength or CssNumber { Value: 0 } or CssCalc => 1,
        CssKeyword { Name: "inset" } => 3,
        _ => CssColorExpression.IsColor(value) ? 2 : 0,
    };

    internal static bool TryParse(int kinds, out CssShadowShape shape)
    {
#if STARLING_BLOOD_ENGINE
        int native = Starling.Codecs.BloodNative.CssShadowShape(kinds);
        if (native != 0)
        {
            shape = new CssShadowShape(native);
            return native > 0;
        }
#endif
        shape = default;
        int start = 0, count = 0, color = 0, inset = 0;
        for (var index = 0; kinds != 0; index++, kinds >>= 2)
        {
            switch (kinds & 3)
            {
                case 1 when count == 0 || index == start + count && count < 4:
                    if (count == 0)
                    {
                        start = index;
                    }
                    count++;
                    break;
                case 2 when color == 0:
                    color = index + 1;
                    break;
                case 3 when inset == 0:
                    inset = index + 1;
                    break;
                default:
                    return false;
            }
        }
        shape = new CssShadowShape(start | count << 3 | color << 6 | inset << 9);
        return count >= 2;
    }

    // Keep unresolved lengths and colors in the normal component list so
    // container reads, tree functions and animation frames see their inputs.
    internal static CssValue SpecifiedTextShadow(IReadOnlyList<CssValue> values)
    {
        foreach (var value in values)
        {
            if (value is CssCalc or CssFunctionValue or CssColorExpression
                || value is CssKeyword keyword && SystemColors.TryGet(keyword.Name, out _)
                || value is CssLength length && !length.Unit.IsAbsolute())
            {
                return new CssValueList(values);
            }
        }
        return TextShadow(values);
    }

    internal static CssValue ComputedTextShadow(CssValue value)
        => value is CssValueList list ? TextShadow(list.Values) : value;

    private static CssTextShadow TextShadow(IReadOnlyList<CssValue> values)
    {
        if (values is [CssKeyword { Name: "none" }])
        {
            return CssTextShadow.None;
        }

        var layers = new List<CssTextShadowLayer>();
        int start = 0, kinds = 0;
        for (var i = 0; i <= values.Count; i++)
        {
            if (i < values.Count && values[i] is not CssKeyword { Name: "" or "," })
            {
                var kind = Component(values[i]);
                if (i - start >= 6 || kind == 0)
                {
                    return CssTextShadow.None;
                }
                kinds |= kind << (2 * (i - start));
                continue;
            }

            if (!TryParse(kinds, out var shape))
            {
                return CssTextShadow.None;
            }
            var first = start + shape.LengthStart;
            var color = shape.ColorIndex >= 0 ? values[start + shape.ColorIndex] : null;
            if (color is CssKeyword keyword && SystemColors.TryGet(keyword.Name, out var system))
            {
                color = system;
            }
            layers.Add(new CssTextShadowLayer(Pixels(values[first]), Pixels(values[first + 1]),
                shape.LengthCount < 3 ? 0 : Math.Max(0, Pixels(values[first + 2])), color as CssColor)
            {
                Spread = shape.LengthCount < 4 ? 0 : Math.Max(0, Pixels(values[first + 3])),
                Inset = shape.Inset,
                Expression = color as CssColorExpression,
            });
            start = i + 1;
            kinds = 0;
        }
        return new CssTextShadow(layers);

        static double Pixels(CssValue value)
            => value is CssLength length && length.Unit.IsAbsolute() ? length.Unit.AbsoluteToPx(length.Value) : 0;
    }
}
