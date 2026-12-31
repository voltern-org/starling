// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

internal static class CssTextSpacing
{
    // Indexes match the bit positions for spacing and the trim mode
    // in starling_css_text_spacing. The initial value sets no flags.
    private static readonly CssKeyword[] Spacing = [
        new("ideograph-alpha"), new("ideograph-numeric"), new("punctuation"),
        new("insert"), new("replace"), new("no-autospace"), new("auto"), new("normal"),
    ];
    private static readonly CssKeyword[] Trim = [
        new("normal"), new("space-all"), new("space-first"), new("trim-start"),
        new("trim-both"), new("trim-all"), new("auto"),
    ];

    internal static (CssKeyword Trim, CssValue Autospace) Expand(List<CssValue> values)
    {
        var flags = 0;
        foreach (var value in values)
        {
            if (value is CssKeyword keyword && Component(keyword.Name) is > 0 and var component)
            {
                flags |= component;
            }
        }
        var trim = Trim[flags >> 8];
        var mask = flags & 127;
        if (mask == 0)
        {
            return (trim, Spacing[7]);
        }
        if ((mask & (mask - 1)) == 0)
        {
            return (trim, Spacing[System.Numerics.BitOperations.TrailingZeroCount((uint)mask)]);
        }
        var list = new List<CssValue>(values.Count);
        for (var i = 0; mask != 0; i++, mask >>= 1)
        {
            if ((mask & 1) != 0)
            {
                list.Add(Spacing[i]);
            }
        }
        return (trim, new CssValueList(list));
    }

    private static int Component(string name)
    {
#if STARLING_BLOOD_ENGINE
        var component = Starling.Codecs.BloodNative.CssTextSpacing(name);
        if (component != 0)
        {
            return component;
        }
#endif
        return name switch
        {
            "ideograph-alpha" => 1,
            "ideograph-numeric" => 2,
            "punctuation" => 4,
            "insert" => 8,
            "replace" => 16,
            "no-autospace" => 32,
            "normal" => 128,
            "space-all" => 256,
            "space-first" => 512,
            "trim-start" => 768,
            "trim-both" => 1024,
            "trim-all" => 1280,
            "none" => 256 | 32,
            "auto" => 1536 | 64,
            _ => -1,
        };
    }
}
