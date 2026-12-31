// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Dom;

namespace Starling.Layout;

/// <summary>HTML §15.5.8. Range paint, tick marks and pointer input share one track.</summary>
internal readonly record struct RangeControlLayout(
    ControlAxis Axis, double Extent, double Depth, double Diameter, double Minimum, double Maximum)
{
    internal const double InlineSize = 129;
    internal const double BlockSize = 16;

    internal static RangeControlLayout For(Element input, ComputedStyle style, double width, double height)
    {
        var axis = ControlAxis.For(style);
        var minimum = HtmlInputTypes.Minimum(input, "range") ?? 0;
        var maximum = Math.Max(minimum, HtmlInputTypes.Maximum(input, "range") ?? 100);
        return new(axis, axis.Vertical ? height : width, axis.Vertical ? width : height,
            Math.Min(BlockSize, Math.Min(width, height)), minimum, maximum);
    }

    internal double ThumbCenter(Element input)
        => Position(HtmlInputTypes.StringToNumber("range", HtmlFormControls.Value(input)) ?? Minimum);

    internal double Position(double value)
    {
#if STARLING_BLOOD_ENGINE
        Span<double> values = stackalloc double[] { Minimum, Maximum, Extent, Diameter, Axis.Reversed ? 1 : 0, value };
        if (Starling.Codecs.BloodNative.TryHtmlRangePosition(values, 0))
        {
            return values[0];
        }
#endif
        var fraction = HtmlGauge.Fraction(value, Minimum, Maximum);
        return Diameter / 2 + (Axis.Reversed ? 1 - fraction : fraction) * (Extent - Diameter);
    }

    internal double ValueAt(Element input, double offset)
    {
        // A nearby enabled tick can be selected without hitting its exact pixel.
        double? snap = null;
        if (HtmlFormControls.List(input) is { } datalist)
        {
            var nearest = 5d;
            foreach (var value in Ticks(input, datalist))
            {
                var distance = Math.Abs(Position(value) - offset);
                if (distance < nearest)
                {
                    snap = value;
                    nearest = distance;
                }
            }
        }

        return snap ?? RawValue(offset);
    }

    private double RawValue(double offset)
    {
#if STARLING_BLOOD_ENGINE
        Span<double> values = stackalloc double[] { Minimum, Maximum, Extent, Diameter, Axis.Reversed ? 1 : 0, offset };
        if (Starling.Codecs.BloodNative.TryHtmlRangePosition(values, 1))
        {
            return values[0];
        }
#endif
        if (Extent == Diameter)
        {
            return Minimum;
        }

        var fraction = (offset - Diameter / 2) / (Extent - Diameter);
        if (Axis.Reversed)
        {
            fraction = 1 - fraction;
        }
        if (fraction <= 0 || fraction >= 1)
        {
            return fraction <= 0 ? Minimum : Maximum;
        }

        var span = Maximum - Minimum;
        return double.IsFinite(span) ? Minimum + fraction * span : Minimum * (1 - fraction) + Maximum * fraction;
    }

    internal IEnumerable<double> Ticks(Element input, Element datalist)
    {
        var step = HtmlInputTypes.AllowedStep(input, "range");
        var origin = HtmlInputTypes.StepBase(input, "range");
        foreach (var option in datalist.DescendantElements())
        {
            if (option is { Namespace: Element.HtmlNamespace, LocalName: "option" } && !HtmlFormControls.IsOptionDisabled(option)
                && HtmlInputTypes.StringToNumber("range", HtmlFormControls.Value(option)) is { } value
                && value >= Minimum && value <= Maximum
                && (step is null || new HtmlInputTypes.StepPosition(value, origin, step.Value).Aligned))
            {
                yield return value;
            }
        }
    }
}
