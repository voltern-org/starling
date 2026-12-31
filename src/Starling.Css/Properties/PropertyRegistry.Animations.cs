// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;

namespace Starling.Css.Properties;

public static partial class PropertyRegistry
{
    private const int TransitionLayers = 1;
    private const int AnimationLayers = 2;
    private const int RangeLayers = 3;

    // Turn the typed values into token classes for the Blood parser. It
    // assigns a longhand slot to every value while preserving the commas.
    private static byte[]? LayerSlots(List<CssValue> values, int mode)
    {
        var kinds = new byte[values.Count];
        for (var i = 0; i < kinds.Length; i++)
        {
            var value = values[i];
            kinds[i] = (byte)(value is CssKeyword { Name: "" } ? ',' : mode == RangeLayers
                ? RangeKind(value) : AnimationKind(value, mode == AnimationLayers));
        }

#if STARLING_BLOOD_ENGINE
        if (Starling.Codecs.BloodNative.CssAnimationLayers(kinds, mode) is { } valid)
        {
            return valid ? kinds : null;
        }
#endif
        return AssignSlots(kinds, mode) ? kinds : null;
    }

    private static char AnimationKind(CssValue value, bool animation) => value switch
    {
        CssTime { Value: < 0 } => '-',
        CssTime or CssCalc { Expression.Type: NumericType.Time } => 't',
        CssFunctionValue fn when IsTimingFunctionName(fn.Name) => 'E',
        CssKeyword keyword when IsTimingFunctionKeyword(keyword.Name) => 'e',
        CssKeyword { Name: "none" } => 'u',
        CssKeyword { Name: "normal" or "allow-discrete" } when !animation => 'b',
        CssString { Value.Length: > 0 } when animation => 'q',
        CssKeyword { Name: "auto" } when animation => 'a',
        CssKeyword { Name: "infinite" } when animation => 'i',
        CssNumber or CssCalc { Expression.Type: NumericType.Number } when animation => 'I',
        CssKeyword { Name: "normal" or "reverse" or "alternate" or "alternate-reverse" } when animation => 'd',
        CssKeyword { Name: "forwards" or "backwards" or "both" } when animation => 'f',
        CssKeyword { Name: "running" or "paused" } when animation => 'p',
        CssFunctionValue { Name: "view" or "scroll" } when animation => 'v',
        CssKeyword keyword when animation && keyword.Ident.StartsWith("--", StringComparison.Ordinal) => 'h',
        CssKeyword => 'n',
        _ => '?',
    };

    private static char RangeKind(CssValue value) => value switch
    {
        CssKeyword { Name: "normal" } => 'N',
        CssKeyword { Name: "entry" or "exit" or "entry-crossing" or "exit-crossing" or "contain" or "cover" } => 'R',
        CssLength or CssPercentage or CssNumber { Value: 0 }
            or CssCalc { Expression.Type: NumericType.Length or NumericType.Percentage or NumericType.LengthPercentage } => 'L',
        _ => '?',
    };

    // CSS Animations 2 §4.13 and CSS Transitions 1 §2.5. A keyword may
    // name the animation or property only after its other role is taken.
    private static bool AssignSlots(Span<byte> kinds, int mode)
    {
        if (mode == RangeLayers)
        {
            return AssignRangeSlots(kinds);
        }

        var animation = mode == AnimationLayers;
        Span<bool> taken = stackalloc bool[10];
        for (var i = 0; i < kinds.Length; i++)
        {
            taken.Clear();
            var start = i;
            var optionalTimeline = -1;
            var none = false;
            for (; i < kinds.Length && kinds[i] != ','; i++)
            {
                var token = (char)kinds[i];
                if (token == '-' && !taken[2])
                {
                    return false;
                }

                var slot = token switch
                {
                    'n' or 'h' or 'q' => 1,
                    'u' when !animation => 1,
                    't' or '-' => taken[2] ? 4 : 2,
                    'a' => taken[2] ? 9 : 2,
                    'E' or 'e' => 3,
                    'b' or 'i' or 'I' => 5,
                    'd' => 6,
                    'f' or 'u' => 7,
                    'p' => 8,
                    'v' => 9,
                    _ => 0,
                };
                if (slot == 0)
                {
                    return false;
                }
                none |= !animation && token == 'u';
                if (taken[slot] && token is 'a' or 'b' or 'd' or 'e' or 'f' or 'i' or 'p' or 'u')
                {
                    slot = 1;
                }
                if (slot == 1 && animation)
                {
                    if (!taken[1] && token is 'h' or 'u')
                    {
                        optionalTimeline = i;
                    }
                    else if (taken[1] && !taken[9])
                    {
                        if (token is 'h' or 'u')
                        {
                            slot = 9;
                        }
                        else if (optionalTimeline >= 0)
                        {
                            kinds[optionalTimeline] = 9;
                            taken[9] = true;
                            taken[1] = false;
                        }
                    }
                }

                if (taken[slot])
                {
                    return false;
                }
                kinds[i] = (byte)slot;
                taken[slot] = true;
            }

            if (start == i || i + 1 == kinds.Length || none && (start != 0 || i != kinds.Length))
            {
                return false;
            }
        }

        return kinds.Length > 0;
    }

    private static bool AssignRangeSlots(Span<byte> kinds)
    {
        for (var i = 0; i < kinds.Length; i++)
        {
            var slot = 1;
            var start = i;
            while (i < kinds.Length && kinds[i] != ',')
            {
                var token = (char)kinds[i];
                if (slot > 3 || token is not ('R' or 'N' or 'L'))
                {
                    return false;
                }
                kinds[i++] = (byte)slot;
                if (token == 'R' && i < kinds.Length && kinds[i] == 'L')
                {
                    kinds[i++] = (byte)(slot + 1);
                }
                slot += 2;
            }

            if (start == i || i + 1 == kinds.Length)
            {
                return false;
            }
        }

        return kinds.Length > 0;
    }

    private static IEnumerable<PropertyDeclaration> ExpandLayers(List<CssValue> values, bool important, bool animation)
    {
        if (LayerSlots(values, animation ? AnimationLayers : TransitionLayers) is not { } slots)
        {
            yield break;
        }

        var properties = ShorthandLonghands[animation ? "animation" : "transition"];
        var count = animation ? 9 : 5;
        var columns = new List<CssValue>[count];
        var layer = new CssValue?[count];
        var timelineSpecified = false;
        for (var i = 0; i <= slots.Length; i++)
        {
            if (i < slots.Length && slots[i] != ',')
            {
                layer[slots[i] - 1] = values[i];
                continue;
            }

            timelineSpecified |= animation && layer[8] is not null;
            for (var slot = 0; slot < count; slot++)
            {
                var column = columns[slot] ??= [];
                if (column.Count > 0 && !animation)
                {
                    column.Add(new CssKeyword(""));
                }

                var id = properties[slot];
                column.Add(layer[slot] ?? id switch
                {
                    PropertyId.AnimationDelay or PropertyId.TransitionDelay or PropertyId.TransitionDuration
                        => new CssTime(0, CssTimeUnit.Seconds),
                    _ => InitialValue(id),
                });
            }
            Array.Clear(layer);
        }

        for (var i = 0; i < properties.Length; i++)
        {
            var property = properties[i];
            // Animation ranges reset on every animation shorthand. The
            // omitted timeline is a single auto, including for a list.
            var value = i >= count || property == PropertyId.AnimationTimeline && !timelineSpecified
                ? InitialValue(property)
                : columns[i].Count == 1 ? columns[i][0] : new CssValueList(columns[i]);
            yield return new PropertyDeclaration(property, value, important);
        }
    }

    private static IEnumerable<PropertyDeclaration> ExpandAnimationRange(List<CssValue> values, bool important)
    {
        if (LayerSlots(values, RangeLayers) is not { } slots)
        {
            yield break;
        }

        var starts = new List<CssValue>();
        var ends = new List<CssValue>();
        for (var i = 0; i < slots.Length; i++)
        {
            if (i > 0)
            {
                starts.Add(new CssKeyword(""));
                ends.Add(new CssKeyword(""));
            }

            var first = values[i];
            starts.Add(first);
            if (i + 1 < slots.Length && slots[i + 1] == 2)
            {
                starts.Add(values[++i]);
            }

            if (i + 1 < slots.Length && slots[i + 1] == 3)
            {
                ends.Add(values[++i]);
                if (i + 1 < slots.Length && slots[i + 1] == 4)
                {
                    ends.Add(values[++i]);
                }
            }
            else
            {
                ends.Add(first is CssKeyword ? first : InitialValue(PropertyId.AnimationRangeEnd));
            }
            i++;
        }

        yield return Range(PropertyId.AnimationRangeStart, starts, important);
        yield return Range(PropertyId.AnimationRangeEnd, ends, important);

        static PropertyDeclaration Range(PropertyId id, List<CssValue> list, bool important)
            => new(id, list.Count == 1 ? list[0] : new CssValueList(list), important);
    }
}
