// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Css.Values;

namespace Starling.Layout.Inline;

/// <summary>CSS Ruby 1 §5. Inline distribution and annotation bands
/// shared with CSS Text Decoration 4 emphasis marks.</summary>
internal readonly record struct RubyMetrics(double Above, double Below)
{
    internal enum SpaceKind { InterLevel, InterBase, InterAnnotation, InterSegment, Inline }

    internal static SpaceKind ClassifySpace(string? previous, string? next)
    {
        var left = Role(previous);
        var right = Role(next);
#if STARLING_BLOOD_ENGINE
        Span<double> values = [left, right];
        if (Starling.Codecs.BloodNative.TryCssRubyMetrics(values, 5))
        {
            return (SpaceKind)(int)values[0];
        }
#endif
        return (left, right) switch
        {
            (2, 2) => SpaceKind.InterAnnotation,
            (_, 2 or 4) => SpaceKind.InterLevel,
            (>= 2, _) or (_, 3) => SpaceKind.InterSegment,
            (0, 0) => SpaceKind.Inline,
            _ => SpaceKind.InterBase,
        };

        static int Role(string? display) => display switch
        {
            "ruby-base" => 1,
            "ruby-text" => 2,
            "ruby-base-container" => 3,
            "ruby-text-container" => 4,
            _ => 0,
        };
    }

    internal RubyMetrics Include(RubyMetrics other) => new(Math.Max(Above, other.Above), Math.Max(Below, other.Below));

    internal RubyMetrics WithFallback(double ascent, double descent)
    {
        var height = Above + Below;
#if STARLING_BLOOD_ENGINE
        Span<double> values = [height, ascent, descent];
        if (Starling.Codecs.BloodNative.TryCssRubyMetrics(values, 4))
        {
            return new RubyMetrics(values[0], values[1]);
        }
#endif
        var above = Math.Clamp(ascent + Math.Floor((height - ascent - descent) / 2), 0, height);
        return new RubyMetrics(above, height - above);
    }

    internal RubyMetrics WithAnnotation(RubyMetrics mark, bool under, out double baseline)
    {
#if STARLING_BLOOD_ENGINE
        Span<double> band = [Above, Below, mark.Above, mark.Below, under ? 1 : 0];
        if (Starling.Codecs.BloodNative.TryCssRubyMetrics(band, 1))
        {
            baseline = band[2];
            return new RubyMetrics(band[0], band[1]);
        }
#endif
        baseline = under ? Below + mark.Above : -Above - mark.Below;
        return under ? new RubyMetrics(Above, baseline + mark.Below) : new RubyMetrics(-baseline + mark.Above, Below);
    }

    internal static (double Start, double Gap) Align(double available, double content, int count, CssValue? alignment)
    {
        var mode = alignment switch
        {
            CssKeyword { Name: "start" } => 0,
            CssKeyword { Name: "center" } => 1,
            CssKeyword { Name: "space-between" or "justify" } => 2,
            _ => 3,
        };
#if STARLING_BLOOD_ENGINE
        Span<double> values = [available, content, count, mode];
        if (Starling.Codecs.BloodNative.TryCssRubyMetrics(values, 0))
        {
            return (values[0], values[1]);
        }
#endif
        var slack = available - content;
        return mode switch
        {
            0 => (0, 0),
            _ when mode == 1 || count <= 1 => (slack / 2, 0),
            2 => (0, slack / (count - 1)),
            _ => (slack / (2 * count), slack / count),
        };
    }

    internal static (double Before, double After) Overhang(double annotation, double basis, double leading,
        double trailing, bool start)
    {
#if STARLING_BLOOD_ENGINE
        Span<double> values = [annotation, basis, leading, trailing, start ? 1 : 0];
        if (Starling.Codecs.BloodNative.TryCssRubyMetrics(values, 3))
        {
            return (values[0], values[1]);
        }
#endif
        var extra = Math.Max(0, annotation - basis);
        var before = start ? 0 : extra / 2;
        return (Math.Min(leading, before), Math.Min(trailing, extra - before));
    }

    internal static string? Mark(CssValue style)
    {
        if (style is CssString literal)
        {
            return literal.Value.Length == 0 ? null : StringInfo.GetNextTextElement(literal.Value);
        }

        var open = style is CssValueList { Values: [CssKeyword { Name: "open" }, _] };
        var shape = (style is CssValueList { Values: [_, var last] } ? last : style) switch
        {
            CssKeyword { Name: "dot" } => 0,
            CssKeyword { Name: "circle" } => 1,
            CssKeyword { Name: "double-circle" } => 2,
            CssKeyword { Name: "triangle" } => 3,
            CssKeyword { Name: "sesame" } => 4,
            _ => -1,
        };
        if (shape < 0)
        {
            return null;
        }
#if STARLING_BLOOD_ENGINE
        Span<double> values = [shape, open ? 1 : 0];
        if (Starling.Codecs.BloodNative.TryCssRubyMetrics(values, 2))
        {
            return char.ToString((char)values[0]);
        }
#endif
        return shape switch
        {
            0 => open ? "\u25E6" : "\u2022",
            1 => open ? "\u25CB" : "\u25CF",
            2 => open ? "\u25CE" : "\u25C9",
            3 => open ? "\u25B3" : "\u25B2",
            _ => open ? "\uFE46" : "\uFE45",
        };
    }
}
