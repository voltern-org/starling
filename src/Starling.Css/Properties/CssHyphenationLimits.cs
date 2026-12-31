// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;

namespace Starling.Css.Properties;

internal static class CssHyphenationLimits
{
    internal static CssValue Specified(CssValue value)
    {
        if (value is not CssValueList { Values.Count: 2 or 3 } list)
        {
            return value;
        }
        var items = list.Values;
        if (items.Count == 3 && !Equals(items[2], items[1]))
        {
            return value;
        }
        if (items[1] is CssKeyword { Name: "auto" })
        {
            return items[0];
        }
        return items.Count == 2 ? value : new CssValueList([items[0], items[1]]);
    }

    internal static CssValue Compute(CssValue value)
    {
        if (value is CssKeyword)
        {
            return value;
        }
        var list = (value as CssValueList)?.Values;
        if (list?.Count is 0 or > 3)
        {
            return value;
        }
        Span<double> limits = stackalloc double[list?.Count ?? 1];
        for (var i = 0; i < limits.Length; i++)
        {
            limits[i] = (list?[i] ?? value) is CssNumber n ? n.Value : double.NaN;
        }
#if STARLING_BLOOD_ENGINE
        var length = Starling.Codecs.BloodNative.CssHyphenLimits(limits) ?? Normalize(limits);
#else
        var length = Normalize(limits);
#endif
        CssValue[]? changed = null;
        for (var i = 0; i < length; i++)
        {
            var component = list?[i] ?? value;
            if (limits[i] >= 0 && component is CssNumber number && number.Value != limits[i])
            {
                component = new CssNumber(limits[i]);
                if (list is not null && length > 1)
                {
                    changed ??= [.. list];
                    changed[i] = component;
                }
            }
            if (length == 1)
            {
                return component;
            }
        }
        if (length == 2 && list?.Count == 3)
        {
            return new CssValueList([changed?[0] ?? list[0], changed?[1] ?? list[1]]);
        }
        return changed is null ? value : new CssValueList(changed);
    }

    private static int Normalize(Span<double> limits)
    {
        for (var i = 0; i < limits.Length; i++)
        {
            limits[i] = double.IsNaN(limits[i]) ? -1 : Math.Max(0, Math.Floor(limits[i] + 0.5));
        }
        if (limits.Length == 3 && limits[1] != limits[2])
        {
            return 3;
        }
        return limits.Length > 1 && limits[1] >= 0 ? 2 : 1;
    }
}
