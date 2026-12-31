// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Layout;

/// <summary>HTML §4.10.5.1.17. Paint and drag the thumb along the same inline axis.</summary>
internal readonly record struct SwitchControlLayout(double Width, double Height, bool Vertical, bool Reversed)
{
    internal static SwitchControlLayout For(ComputedStyle style, double width, double height)
    {
        var writingMode = (style.Get(PropertyId.WritingMode) as CssKeyword)?.Name;
        bool vertical = writingMode is "vertical-rl" or "vertical-lr" or "sideways-rl" or "sideways-lr";
        bool rtl = style.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" };
        return new(width, height, vertical, rtl ^ (writingMode == "sideways-lr"));
    }

    internal Rect Thumb(Element control)
    {
        double position = control.FormStateIfAny?.SwitchPosition ?? (HtmlFormControls.Checked(control) ? 1 : 0);
#if STARLING_BLOOD_ENGINE
        Span<double> metrics = stackalloc double[] { Width, Height, Vertical ? 1 : 0, Reversed ? 1 : 0, position };
        if (Starling.Codecs.BloodNative.TryHtmlSwitch(metrics, 0))
        {
            return new(metrics[0], metrics[1], metrics[2], metrics[2]);
        }
#endif

        double size = Math.Min(Width, Height);
        double diameter = size * 0.75;
        double start = ((Vertical ? Height : Width) - size) * (Reversed ? 1 - position : position) + size * 0.125;
        double side = ((Vertical ? Width : Height) - diameter) / 2;
        return Vertical ? new(side, start, diameter, diameter) : new(start, side, diameter, diameter);
    }

    // Until the thumb reaches the opposite end, ordinary pointer targeting decides whether to click.
    internal (double Position, bool Crossed, SwitchClick Click) Move(double offset, bool on, bool crossed)
    {
        double extent = Vertical ? Height : Width;
#if STARLING_BLOOD_ENGINE
        Span<double> metrics = stackalloc double[] { offset, extent, Reversed ? 1 : 0, on ? 1 : 0, crossed ? 1 : 0 };
        if (Starling.Codecs.BloodNative.TryHtmlSwitch(metrics, 1))
        {
            return (metrics[0], metrics[1] == 1, (SwitchClick)(int)metrics[2]);
        }
#endif

        double fraction = offset / extent;
        double position = Math.Clamp((Reversed ? 1 - fraction : fraction) * 2 - 0.5, 0, 1);
        bool reached = on ? position == 0 : position == 1;
        bool opposite = on ? position < 0.5 : position > 0.5;
        return (position, crossed || reached, !crossed && !reached ? SwitchClick.Normal
            : opposite ? SwitchClick.Toggle : SwitchClick.Suppress);
    }
}

internal enum SwitchClick { Suppress = -1, Normal = 0, Toggle = 1 }
