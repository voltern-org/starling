// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Layout;

namespace Starling.Paint.DisplayList;

public sealed partial class DisplayListBuilder
{
    private static readonly CssColor MeterOptimum = new(16, 124, 16);
    private static readonly CssColor MeterSuboptimal = new(240, 178, 0);
    private static readonly CssColor MeterPoor = new(208, 48, 40);
    private static readonly CssColor PlainGaugeFill = new(0, 128, 0);
    private static readonly CssColor PlainGaugeTrack = new(128, 128, 128);

    private static void EmitGauge(Element element, Rect content, DisplayList list,
        Matrix2D current, Rect? cull, ComputedStyle style, bool native)
    {
        if (content.Width <= 0 || content.Height <= 0)
        {
            return;
        }
        var gauge = GaugeControlLayout.For(element, style, content, native);
        var color = element.LocalName == "meter"
            ? gauge.Region switch { 0 => MeterOptimum, 1 => MeterSuboptimal, _ => MeterPoor }
            : !native ? PlainGaugeFill
            : style.Get(PropertyId.AccentColor) is CssKeyword ? RangeAccentColor : style.GetColor(PropertyId.AccentColor);
        var track = gauge.Track;
        var indicator = gauge.Indicator;
        if (!native)
        {
            // Primitive appearance keeps the indicated value visible without the native frame.
            Emit(list, new FillRect(track, PlainGaugeTrack, FillRectPixelAlignment.Preserve), track, current, cull);
            if (indicator.Width > 0 && indicator.Height > 0)
            {
                Emit(list, new FillRect(indicator, color, FillRectPixelAlignment.Preserve), indicator, current, cull);
            }
            return;
        }

        var radius = Math.Min(track.Width, track.Height) / 2;
        var radii = CornerRadii.Uniform(radius, radius, radius, radius);
        Emit(list, new FillRoundedRect(track, radii, RangeTrackColor), track, current, cull);
        if (indicator.Width > 0 && indicator.Height > 0)
        {
            var end = Math.Min(indicator.Width, indicator.Height) / 2;
            var fillRadii = CornerRadii.Uniform(end, end, end, end);
            Emit(list, new FillRoundedRect(indicator, fillRadii, color), indicator, current, cull);
        }
        Emit(list, new StrokeRoundedRect(track, radii, RangeTrackBorderColor, 1), track, current, cull);
    }
}
