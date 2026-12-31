// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

// CSS Anchor Positioning 1 §3.1.2. A specified value orders the axes
// and omits redundant words. Only the computed value changes the form
// of logical keywords when an axis can be inferred from their order.
internal static class CssAnchorArea
{
    [Flags]
    private enum Rewrite
    {
        Keep = 1,
        Swap = 2,
        OmitSecond = 4,
        Shorten = 8,
        ExpandBlock = 16,
        ExpandInline = 32,
    }

    internal static string Serialize(CssValue value, bool computed)
    {
        if (value is CssValueList { Values: [CssKeyword first, CssKeyword second] })
        {
            return Serialize(first.Name, second.Name, computed);
        }
        return value is CssKeyword keyword ? keyword.Name : "";
    }

    internal static string Serialize(string first, string second, bool computed)
    {
        var rewrite = Plan(first, second, computed);
        if ((int)rewrite < 0)
        {
            return "";
        }
        if ((rewrite & Rewrite.Swap) != 0)
        {
            (first, second) = (second, first);
        }
        if ((rewrite & Rewrite.Shorten) != 0)
        {
            first = first.Replace("block-", "", StringComparison.Ordinal);
            second = second.Replace("inline-", "", StringComparison.Ordinal);
        }
        else if ((rewrite & (Rewrite.ExpandInline | Rewrite.ExpandBlock)) != 0)
        {
            var edge = first.LastIndexOf('-') + 1;
            first = first.Insert(edge, (rewrite & Rewrite.ExpandInline) != 0 ? "inline-" : "block-");
        }
        return (rewrite & Rewrite.OmitSecond) != 0 ? first : string.Concat(first, " ", second);
    }

    private enum AxisFamily { Either, Physical, Logical, SelfLogical, Ambiguous, SelfAmbiguous }

    private static Rewrite Plan(string first, string second, bool computed)
    {
#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.AnchorAreaSyntax(first, second, computed) is { } plan)
        {
            return (Rewrite)plan;
        }
#endif
        // Both words are valid for <position-area> before serialization.
        var (a, ax) = Classify(first);
        var (b, bx) = Classify(second);
        if (first == second)
        {
            return Rewrite.Keep | Rewrite.OmitSecond;
        }
        if (first == "span-all" || second == "span-all")
        {
            var single = Rewrite.Keep | Rewrite.OmitSecond;
            if (first == "span-all")
            {
                single |= Rewrite.Swap;
            }
            if (ax != 0 || bx != 0)
            {
                return single;
            }
            if (computed && (a >= AxisFamily.Ambiguous || b >= AxisFamily.Ambiguous))
            {
                return single | (first == "span-all" ? Rewrite.ExpandInline : Rewrite.ExpandBlock);
            }
            return Rewrite.Keep;
        }

        var rewrite = Rewrite.Keep;
        if (ax == 2 || bx == 1)
        {
            (first, second) = (second, first);
            rewrite |= Rewrite.Swap;
        }
        if (computed && (a is AxisFamily.Logical or AxisFamily.SelfLogical || b is AxisFamily.Logical or AxisFamily.SelfLogical))
        {
            rewrite |= Rewrite.Shorten;
            if (first.Replace("block-", "", StringComparison.Ordinal) == second.Replace("inline-", "", StringComparison.Ordinal))
            {
                rewrite |= Rewrite.OmitSecond;
            }
        }
        return rewrite;
    }

    private static (AxisFamily, int) Classify(ReadOnlySpan<char> name)
    {
        if (name is "center" or "span-all")
        {
            return (AxisFamily.Either, 0);
        }
        if (name.StartsWith("span-", StringComparison.Ordinal))
        {
            name = name[5..];
        }
        var self = name.StartsWith("self-", StringComparison.Ordinal);
        if (self)
        {
            name = name[5..];
        }
        return name switch
        {
            "left" or "right" or "x-start" or "x-end" => (AxisFamily.Physical, 1),
            "top" or "bottom" or "y-start" or "y-end" => (AxisFamily.Physical, 2),
            "block-start" or "block-end" => (self ? AxisFamily.SelfLogical : AxisFamily.Logical, 1),
            "inline-start" or "inline-end" => (self ? AxisFamily.SelfLogical : AxisFamily.Logical, 2),
            _ => (self ? AxisFamily.SelfAmbiguous : AxisFamily.Ambiguous, 0),
        };
    }
}
