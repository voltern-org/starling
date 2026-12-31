// SPDX-License-Identifier: Apache-2.0
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Values;

namespace Starling.Css.Cssom;

internal static class AnimationText
{
    internal static bool Handles(PropertyId id) => id is PropertyId.TransitionProperty or PropertyId.AnimationName
        or PropertyId.AnimationTimeline or PropertyId.AnimationRangeStart or PropertyId.AnimationRangeEnd
        or PropertyId.AnimationPlayState or PropertyId.AnimationFillMode or PropertyId.AnimationDirection
        or PropertyId.AnimationDuration or PropertyId.AnimationIterationCount or PropertyId.AnimationDelay
        or PropertyId.AnimationTimingFunction;

    // Each value is one layer. Direct longhand parsing also retains the
    // comma tokens. A range boundary can have both a name and an offset.
    internal static string Serialize(PropertyId id, CssValue value, bool resolveAuto = false)
    {
        if (id is PropertyId.AnimationRangeStart or PropertyId.AnimationRangeEnd)
        {
            return RangeBoundary(value, id == PropertyId.AnimationRangeStart);
        }
        if (value is not CssValueList list)
        {
            return Item(id, value, resolveAuto);
        }

        var text = new StringBuilder();
        foreach (var item in list.Values)
        {
            if (item is CssKeyword { Name: "" })
            {
                continue;
            }
            if (text.Length != 0)
            {
                text.Append(", ");
            }
            text.Append(Item(id, item, resolveAuto));
        }

        return text.ToString();
    }

    private static string Item(PropertyId id, CssValue value, bool resolveAuto)
    {
        if (value is CssString name && id == PropertyId.AnimationName)
        {
            return Reserved(name.Value) ? SelectorSerializer.SerializeString(name.Value) : SelectorSerializer.SerializeIdent(name.Value);
        }

        if (value is CssKeyword keyword && !PropertyRegistry.IsCssWideKeyword(keyword.Name))
        {
            switch (id)
            {
                case PropertyId.TransitionProperty:
                    return keyword.Name is "none" or "all" || PropertyRegistry.TryGetPropertyId(keyword.Name, out _)
                        || PropertyRegistry.TryGetLonghands(keyword.Name, out _)
                        ? keyword.Name : SelectorSerializer.SerializeIdent(keyword.Ident);
                case PropertyId.AnimationName:
                    return keyword.Name == "none" ? "none" : SelectorSerializer.SerializeIdent(keyword.Ident);
                case PropertyId.AnimationTimeline:
                    return keyword.Name is "none" or "auto" ? keyword.Name : SelectorSerializer.SerializeIdent(keyword.Ident);
                case PropertyId.AnimationDuration when keyword.Name == "auto" && resolveAuto:
                    return "0s";
            }
        }

        return ComputedStyle.ToCssText(value);
    }

    internal static bool Reserved(string name) => name.Length == 0 || name.Equals("none", StringComparison.OrdinalIgnoreCase)
        || name.Equals("default", StringComparison.OrdinalIgnoreCase) || PropertyRegistry.IsCssWideKeyword(name);

    private static string RangeBoundary(CssValue value, bool start)
    {
        if (value is not CssValueList list)
        {
            if (value is not CssCalc calc)
            {
                return Offset(value);
            }
            var calculation = new StringBuilder();
            CalculationText.AppendCalculation(calculation, calc.Expression);
            return calculation.ToString();
        }

        var text = new StringBuilder();
        var named = false;
        foreach (var item in list.Values)
        {
            if (item is CssKeyword { Name: "" })
            {
                text.Append(", ");
                named = false;
                continue;
            }
            if (named)
            {
                if (item is CssPercentage percent && percent.Value == (start ? 0 : 100))
                {
                    continue;
                }
                text.Append(' ');
            }

            if (item is CssCalc offset)
            {
                CalculationText.AppendCalculation(text, offset.Expression);
            }
            else
            {
                text.Append(Offset(item));
            }
            named = item is CssKeyword;
        }

        return text.ToString();

        static string Offset(CssValue item) => item is CssNumber { Value: 0 } ? "0px" : ComputedStyle.ToCssText(item);
    }
}
