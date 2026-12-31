// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Dom;

namespace Starling.Layout;

/// <summary>HTML §15.5.14–15. The gauge grows from the inline start of its content box.</summary>
internal readonly record struct GaugeControlLayout(Rect Track, Rect Indicator, int Region)
{
    internal static GaugeControlLayout For(Element element, ComputedStyle style, Rect content, bool native)
    {
        var gauge = element.LocalName == "meter" ? HtmlGauge.Meter(element) : HtmlGauge.Progress(element);
        var axis = ControlAxis.For(style);
        var extent = axis.Vertical ? content.Height : content.Width;
        var cross = axis.Vertical ? content.Width : content.Height;
        var thickness = native ? Math.Min(cross, Math.Max(4, cross * 0.5)) : cross;
        var inset = (cross - thickness) / 2;
        Rect Along(double start, double length) => axis.Vertical
            ? new Rect(content.X + inset, content.Y + start, thickness, length)
            : new Rect(content.X + start, content.Y + inset, length, thickness);

        // An indeterminate progress bar shows an isolated segment, so it
        // cannot be mistaken for an empty or partially complete bar.
        var length = gauge.Position < 0 ? extent / 3 : extent * gauge.Position;
        var start = gauge.Position < 0 ? (extent - length) / 2 : axis.Reversed ? extent - length : 0;
        return new(Along(0, extent), Along(start, length), gauge.Region);
    }
}
