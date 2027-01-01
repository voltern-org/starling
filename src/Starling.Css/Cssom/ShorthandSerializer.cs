// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Css.Cssom;

/// <summary>Serializes a shorthand from the resolved values of its longhands
/// (CSSOM §6.7.2 "serialize a CSS value", shorthand case). Components that
/// equal their initial value are left out where the shorthand allows it.</summary>
internal static class ShorthandSerializer
{
    internal static string PositionTry(string order, string fallbacks)
        => order == "normal" ? fallbacks : string.Concat(order, " ", fallbacks);

    /// <summary>The value of <paramref name="shorthand"/>; empty when a
    /// longhand has no value or the shorthand cannot express the longhands.</summary>
    /// <param name="shorthand">A shorthand name that <see cref="PropertyRegistry.TryGetLonghands"/> knows.</param>
    /// <param name="longhands">Its longhands, in the order <see cref="PropertyRegistry.TryGetLonghands"/> gives.</param>
    /// <param name="value">The resolved value of a longhand.</param>
    public static string Serialize(string shorthand, IReadOnlyList<PropertyId> longhands, Func<PropertyId, string> value)
    {
        var v = new string[longhands.Count];
        for (var i = 0; i < v.Length; i++)
        {
            v[i] = value(longhands[i]);
            if (v[i].Length == 0)
            {
                return string.Empty;
            }
        }

        return shorthand switch
        {
            "margin" or "padding" or "inset" or "border-width" or "border-style" or "border-color"
                or "scroll-margin" or "scroll-padding" => Sides(v[0], v[1], v[2], v[3]),
            "overflow" or "gap" or "place-items" or "place-content" or "place-self" or "overscroll-behavior"
                or "size" or "min-size" or "max-size"
                or "scroll-margin-inline" or "scroll-margin-block" or "scroll-padding-inline" or "scroll-padding-block"
                or "margin-inline" or "margin-block" or "padding-inline" or "padding-block" or "inset-inline" or "inset-block"
                or "border-inline-width" or "border-inline-style" or "border-inline-color"
                or "border-block-width" or "border-block-style" or "border-block-color" or "contain-intrinsic-size" =>
                v[0] == v[1] ? v[0] : $"{v[0]} {v[1]}",
            "text-wrap" => TextWrap(v[0], v[1]),
            "white-space" => WhiteSpace(v[0], v[1], v[2]),
            "text-align" => TextAlign(v[0], v[1]),
            "text-spacing" => TextSpacing(v[0], v[1]),
            "text-box" => TextBox(v[0], v[1]),
            "position-try" => PositionTry(v[0], v[1]),
            "color-adjust" => v[0],
            "page-break-before" or "page-break-after" or "page-break-inside" => PageBreak(shorthand, v[0]),
            "border-top" or "border-right" or "border-bottom" or "border-left" or "border-inline-start" or "border-inline-end"
                or "border-block-start" or "border-block-end" or "outline" or "flex" or "flex-flow" => string.Join(' ', v),
            "border" => v[0] == v[1] && v[0] == v[2] && v[0] == v[3] && v[4] == v[5] && v[4] == v[6] && v[4] == v[7]
                && v[8] == v[9] && v[8] == v[10] && v[8] == v[11] && IsInitialBorderImage(v.AsSpan(12)) ? $"{v[0]} {v[4]} {v[8]}" : string.Empty,
            "border-image" => BorderImage(v),
            "border-inline" or "border-block" => v[0] == v[3] && v[1] == v[4] && v[2] == v[5] ? $"{v[0]} {v[1]} {v[2]}" : string.Empty,
            "border-radius" => BorderRadius(v),
            "column-rule" => v[1] == "none" ? $"{v[2]} {v[0]}" : $"{v[2]} {v[1]} {v[0]}",
            "columns" => (v[0], v[1]) switch
            {
                ("auto", var count) => count,
                (var width, "auto") => width,
                var (width, count) => $"{width} {count}",
            },
            "list-style" => $"{v[1]} {v[2]} {v[0]}",
            "font" => Font(longhands, v),
            "font-variant" => FontVariant(v),
            "font-synthesis" => FontSynthesis(v),
            "background" => Background(v),
            "background-position" => BackgroundPosition(v[0], v[1]),
            "mask" or "-webkit-mask" => Mask(v),
            "transition" => Layers(v, Transition, "all"),
            "animation" or "animation-range" => AnimationLayers(v, range: shorthand == "animation-range"),
            "grid-row" or "grid-column" => GridLines(v[0], v[1]),
            "grid-area" => GridArea(v),
            "grid-template" => GridTemplate(v[0], v[1], v[2]),
            "grid-lanes" => GridLanes(v[0], v[1], v[2], v[3]),
            "grid" => Grid(v),
            "scroll-timeline" or "view-timeline" => v[1] == "block" ? v[0] : $"{v[0]} {v[1]}",
            "container" => v[1] == "normal" ? v[0] : $"{v[0]} / {v[1]}",
            "marker" => v[0] == v[1] && v[0] == v[2] ? v[0] : string.Empty,

            "text-decoration" => NonInitial(longhands, v),
            "text-decoration-skip" => DecorationSkip(v),
            "text-emphasis" => $"{v[0]} {v[1]}",
            _ => string.Empty,
        };
    }

    /// <summary>The specified value of <paramref name="shorthand"/> from the
    /// specified values of its longhands, with components at their initial
    /// value left out; empty when a longhand has no value or this serializer
    /// cannot express the longhands as the shorthand.</summary>
    /// <param name="shorthand">A shorthand name that <see cref="PropertyRegistry.TryGetLonghands"/> knows.</param>
    /// <param name="longhands">Its longhands, in the order <see cref="PropertyRegistry.TryGetLonghands"/> gives.</param>
    /// <param name="value">The specified value of a longhand; not a CSS-wide keyword.</param>
    public static string SerializeSpecified(string shorthand, IReadOnlyList<PropertyId> longhands, Func<PropertyId, string> value)
    {
        var v = new string[longhands.Count];
        for (var i = 0; i < v.Length; i++)
        {
            v[i] = value(longhands[i]);
            if (v[i].Length == 0)
            {
                return string.Empty;
            }
        }

        switch (shorthand)
        {
            case "position-try":
                return PositionTry(v[0], v[1]);
            case "animation" or "animation-range":
                return AnimationLayers(v, range: shorthand == "animation-range");
            case "font":
                return Font(longhands, v);
            case "font-variant":
                return FontVariant(v);
            case "font-synthesis":
                return FontSynthesis(v);
            case "text-decoration":
            case "text-emphasis":
                return NonInitial(longhands, v);
            case "text-decoration-skip":
                return DecorationSkip(v);
            case "white-space":
                return WhiteSpace(v[0], v[1], v[2]);
            case "text-wrap":
                return TextWrap(v[0], v[1]);
            case "text-align":
                return TextAlign(v[0], v[1]);
            case "text-spacing":
                return TextSpacing(v[0], v[1]);
            case "text-box":
                return TextBox(v[0], v[1]);
            case "list-style":
                return ListStyle(v[0], v[1], v[2]);
            case "margin" or "padding" or "inset" or "border-width" or "border-style" or "border-color"
                or "scroll-margin" or "scroll-padding":
                return Sides(v[0], v[1], v[2], v[3]);
            case "overflow" or "gap" or "place-items" or "place-content" or "place-self" or "overscroll-behavior"
                or "size" or "min-size" or "max-size"
                or "scroll-margin-inline" or "scroll-margin-block" or "scroll-padding-inline" or "scroll-padding-block"
                or "margin-inline" or "margin-block" or "padding-inline" or "padding-block" or "inset-inline" or "inset-block"
                or "border-inline-width" or "border-inline-style" or "border-inline-color"
                or "border-block-width" or "border-block-style" or "border-block-color" or "contain-intrinsic-size":
                return v[0] == v[1] ? v[0] : $"{v[0]} {v[1]}";
            case "color-adjust":
                return v[0];
            case "page-break-before" or "page-break-after" or "page-break-inside":
                return PageBreak(shorthand, v[0]);
            case "border-top" or "border-right" or "border-bottom" or "border-left" or "border-inline-start" or "border-inline-end"
                or "border-block-start" or "border-block-end" or "outline" or "column-rule" or "flex-flow":
                return NonInitial(shorthand, longhands, v, 0, longhands.Count);
            case "border":
                for (var group = 0; group < 12; group += 4)
                {
                    if (v[group] != v[group + 1] || v[group] != v[group + 2] || v[group] != v[group + 3])
                    {
                        return string.Empty;
                    }
                }

                // The sides come first, so one side stands for all four.
                return AllInitial(longhands, v, 12, 5)
                    ? NonInitial(shorthand, [longhands[0], longhands[4], longhands[8]], [v[0], v[4], v[8]], 0, 3)
                    : string.Empty;
            case "border-image":
                return AllInitial(longhands, v, 0, v.Length) ? "none" : string.Empty;
            case "border-inline" or "border-block":
                return v[0] == v[3] && v[1] == v[4] && v[2] == v[5] ? NonInitial(shorthand, longhands, v, 0, 3) : string.Empty;
            case "flex":
                return string.Join(' ', v);
            case "grid-row" or "grid-column":
                return GridLines(v[0], v[1]);
            case "grid-area":
                return GridArea(v);
            case "grid-template":
                return GridTemplate(v[0], v[1], v[2]);
            case "grid":
                return Grid(v);
            case "grid-lanes":
                return GridLanes(v[0], v[1], v[2], v[3]);
            default:
                return string.Empty;
        }
    }

    /// <summary>The shortest form of the value that a declaration of
    /// <paramref name="shorthand"/> has (CSSOM §6.7.2): a box or pair
    /// shorthand leaves out a component that repeats. Any other value comes
    /// back unchanged.</summary>
    /// <param name="shorthand">The name of the shorthand.</param>
    /// <param name="value">The serialized value of the declaration, without a substitution function.</param>
    internal static string Shortest(string shorthand, string value)
    {
        switch (shorthand)
        {
            case "margin" or "padding" or "inset" or "border-width" or "border-style" or "border-color"
                or "scroll-margin" or "scroll-padding" or "scroll-margin-inline" or "scroll-margin-block"
                or "scroll-padding-inline" or "scroll-padding-block" or "size" or "min-size" or "max-size":
                var parts = SplitComponents(value);
                if (shorthand is "size" or "min-size" or "max-size" || shorthand.StartsWith("scroll-", StringComparison.Ordinal))
                {
                    for (var i = 0; i < parts.Count; i++)
                    {
                        if (parts[i] == "0")
                        {
                            parts[i] = "0px";
                        }
                    }
                }
                return parts switch
                {
                    [var all] => all,
                    [var vertical, var horizontal] => Sides(vertical, horizontal, vertical, horizontal),
                    [var top, var horizontal, var bottom] => Sides(top, horizontal, bottom, horizontal),
                    [var top, var right, var bottom, var left] => Sides(top, right, bottom, left),
                    _ => value,
                };
            case "gap"
                or "margin-inline" or "margin-block" or "padding-inline" or "padding-block" or "inset-inline" or "inset-block"
                or "border-inline-width" or "border-inline-style" or "border-inline-color"
                or "border-block-width" or "border-block-style" or "border-block-color":
                return SplitComponents(value) is [var first, var second] && first == second ? first : value;
            default:
                return value;
        }
    }

    /// <summary>The components of a <c>flex</c> value that are functions, by
    /// the longhand that each sets; null for a longhand that takes none. The
    /// parsed value of a math function holds only its result, so the
    /// longhand takes its text from here.</summary>
    /// <param name="value">The serialized value of a valid <c>flex</c> declaration.</param>
    internal static (string? Grow, string? Shrink, string? Basis) FlexFunctions(string value)
    {
        string? grow = null;
        string? shrink = null;
        string? basis = null;
        var numbers = 0;
        foreach (var component in SplitComponents(value))
        {
            var function = component.EndsWith(')');
            var number = function
                ? CssValueParser.Parse(new CssParser(component).ParseComponentValueList())
                    is CssNumber or CssCalc { Expression.Type: NumericType.Number }
                : double.TryParse(component, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
            if (number)
            {
                numbers++;
            }

            if (!function)
            {
                continue;
            }

            // The first number is the grow factor and the second the shrink factor.
            if (!number)
            {
                basis = component;
            }
            else if (numbers == 1)
            {
                grow = component;
            }
            else if (numbers == 2)
            {
                shrink = component;
            }
        }

        return (grow, shrink, basis);
    }

    // The components of a value: the parts that white space outside a
    // function, block or string separates.
    private static List<string> SplitComponents(string value)
    {
        var parts = new List<string>(4);
        var depth = 0;
        var start = 0;
        for (var i = 0; i < value.Length; i++)
        {
            switch (value[i])
            {
                case '\\':
                    i++;
                    break;
                case '"' or '\'':
                    var quote = value[i];
                    for (i++; i < value.Length && value[i] != quote; i++)
                    {
                        if (value[i] == '\\')
                        {
                            i++;
                        }
                    }

                    break;
                case '(' or '[' or '{':
                    depth++;
                    break;
                case ')' or ']' or '}':
                    depth--;
                    break;
                case ' ' when depth == 0:
                    if (i > start)
                    {
                        parts.Add(value[start..i]);
                    }

                    start = i + 1;
                    break;
            }
        }

        if (start < value.Length)
        {
            parts.Add(value[start..]);
        }

        return parts;
    }

    // The values that differ from their initial value, in longhand order;
    // the first value when every one is initial.
    private static string NonInitial(IReadOnlyList<PropertyId> longhands, string[] v)
    {
        var parts = new List<string>(v.Length);
        for (var i = 0; i < v.Length; i++)
        {
            if (!IsInitial(longhands[i], v[i]))
            {
                parts.Add(v[i]);
            }
        }

        return parts.Count == 0 ? v[0] : string.Join(' ', parts);
    }

    // The components that differ from their initial value, in the order the
    // shorthand serializes them. A shorthand cannot be empty, so its first
    // component stands in when every one is initial.
    private static string NonInitial(string shorthand, IReadOnlyList<PropertyId> longhands, string[] v, int start, int count)
    {
        ReadOnlySpan<int> order = count == 2 ? [0, 1] : [0, 1, 2];
        var parts = new List<string>(count);
        foreach (var index in order)
        {
            if (!IsInitial(longhands[start + index], v[start + index]))
            {
                parts.Add(v[start + index]);
            }
        }

        return parts.Count == 0 ? v[start + order[0]] : string.Join(' ', parts);
    }

    internal static string ListStyle(string type, string position, string image)
    {
        // A style named inside or outside requires an explicit position to
        // remain a type when the shorthand is parsed again.
        var parts = new List<string>(3);
        if (position != "outside" || type is "inside" or "outside")
        {
            parts.Add(position);
        }
        if (image != "none")
        {
            parts.Add(image);
        }
        if (type != "disc")
        {
            parts.Add(type);
        }
        return parts.Count == 0 ? "outside" : string.Join(' ', parts);
    }

    private static bool AllInitial(IReadOnlyList<PropertyId> longhands, string[] v, int start, int count)
    {
        for (var i = start; i < start + count; i++)
        {
            if (!IsInitial(longhands[i], v[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsInitial(PropertyId longhand, string value) =>
        value.Equals(InitialText(longhand), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when two specified values of <paramref name="longhand"/>
    /// are the same text or the keyword and number that CSS Fonts 4 §2.2 and
    /// §2.3 define as equal.</summary>
    internal static bool SameValue(PropertyId longhand, string a, string b) =>
        a.Equals(b, StringComparison.OrdinalIgnoreCase)
        || (longhand, a, b) is (PropertyId.FontWeight, "normal", "400") or (PropertyId.FontWeight, "400", "normal")
            or (PropertyId.FontWeight, "bold", "700") or (PropertyId.FontWeight, "700", "bold")
            or (PropertyId.FontStretch, "normal", "100%") or (PropertyId.FontStretch, "100%", "normal");

    /// <summary>The initial value of <paramref name="longhand"/> as a
    /// declaration writes it.</summary>
    internal static string InitialText(PropertyId longhand)
    {
        var name = PropertyRegistry.Name(longhand);

        // The registry holds the computed width of the medium keyword.
        return name.StartsWith("border-", StringComparison.Ordinal) && name.EndsWith("-width", StringComparison.Ordinal)
            && !name.StartsWith("border-image", StringComparison.Ordinal)
            ? "medium"
            : Cascade.ComputedStyle.ToCssText(PropertyRegistry.InitialValue(longhand)).ToLowerInvariant();
    }

    internal static string TextWrap(string mode, string style)
        => style == "auto" ? mode : mode == "wrap" ? style : $"{mode} {style}";

    internal static string TextBox(string trim, string edge) => (trim, edge) switch
    {
        ("none", "auto") => "normal",
        (_, "auto") => trim,
        ("trim-both", _) => edge,
        ("none", _) => $"none {edge}",
        _ => $"{trim} {edge}",
    };

    internal static string TextSpacing(string trim, string autospace) => (trim, autospace) switch
    {
        ("auto", "auto") => "auto",
        ("auto", _) or (_, "auto") => string.Empty,
        ("space-all", "no-autospace") => "none",
        ("normal", _) => autospace,
        (_, "normal") => trim,
        _ => $"{trim} {autospace}",
    };

    private static string TextAlign(string all, string last) => (all, last) switch
    {
        ("justify", "justify") => "justify-all",
        ("match-parent", "match-parent") => "match-parent",
        (not "match-parent", "auto") => all,
        _ => string.Empty,
    };

    internal static string WhiteSpace(string collapse, string wrap, string trim)
    {
        if (trim == "none" && PropertyRegistry.WhiteSpaceKeyword(collapse, wrap) is { } legacy)
        {
            return legacy.Name;
        }

        var text = collapse == "collapse" ? string.Empty : collapse;
        if (wrap != "wrap")
        {
            text = text.Length == 0 ? wrap : $"{text} {wrap}";
        }
        return trim == "none" ? text : text.Length == 0 ? trim : $"{text} {trim}";
    }

    // CSS Fragmentation 3 §3.1 maps the page keyword to always in legacy shorthands.
    private static string PageBreak(string shorthand, string value) => value switch
    {
        "auto" or "avoid" => value,
        "page" when shorthand != "page-break-inside" => "always",
        "left" or "right" when shorthand != "page-break-inside" => value,
        _ => string.Empty,
    };

    // Longhand order: source, slice, width, outset, repeat.
    private static bool IsInitialBorderImage(ReadOnlySpan<string> v)
        => v is ["none", "100%", "1", "0", "stretch"];

    private static string BorderImage(string[] v)
    {
        var parts = new List<string>(4) { v[0], v[1] };
        if (v[3] != "0")
        {
            parts.Add($"/ {v[2]} / {v[3]}");
        }
        else if (v[2] != "1")
        {
            parts.Add($"/ {v[2]}");
        }

        parts.Add(v[4]);
        return string.Join(' ', parts);
    }

    // CSS Box 4 §2 four-value syntax: omit a side that equals its opposite.
    private static string Sides(string top, string right, string bottom, string left) =>
        left != right ? $"{top} {right} {bottom} {left}"
        : bottom != top ? $"{top} {right} {bottom}"
        : right != top ? $"{top} {right}"
        : top;

    // Each corner holds "horizontal [vertical]".
    private static string BorderRadius(string[] corners)
    {
        var horizontal = new string[4];
        var vertical = new string[4];
        for (var i = 0; i < 4; i++)
        {
            var parts = corners[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            horizontal[i] = parts[0];
            vertical[i] = parts.Length > 1 ? parts[1] : parts[0];
        }

        var h = Sides(horizontal[0], horizontal[1], horizontal[2], horizontal[3]);
        var v = Sides(vertical[0], vertical[1], vertical[2], vertical[3]);
        return h == v ? h : $"{h} / {v}";
    }

    private static string FontSynthesis(string[] v)
    {
        var parts = new List<string>(4);
        if (v[0] == "auto")
        {
            parts.Add("weight");
        }
        if (v[1] != "none")
        {
            parts.Add(v[1] == "auto" ? "style" : v[1]);
        }
        if (v[2] == "auto")
        {
            parts.Add("small-caps");
        }
        if (v[3] == "auto")
        {
            parts.Add("position");
        }

        return parts.Count == 0 ? "none" : string.Join(' ', parts);
    }

    private static string DecorationSkip(string[] values) => values switch
    {
        ["no-skip", "none", "none", "none"] => "none",
        ["auto", "none", "start end", "auto"] => "auto",
        _ => string.Empty,
    };

    private static string FontVariant(string[] v)
    {
        var parts = new List<string>(v.Length);
        foreach (var part in v)
        {
            if (part != "normal")
            {
                parts.Add(part);
            }
        }

        // Only the standalone value none can disable all ligatures.
        if (v[0] == "none" && parts.Count > 1)
        {
            return string.Empty;
        }

        return parts.Count == 0 ? "normal" : string.Join(' ', parts);
    }

    // Longhand order: style, weight, stretch, size, line-height, family,
    // caps, then properties which the shorthand can only reset.
    private static string Font(IReadOnlyList<PropertyId> longhands, string[] v)
    {
        if (v[6] is not ("normal" or "small-caps") || !AllInitial(longhands, v, 7, v.Length - 7))
        {
            return string.Empty;
        }

        var stretch = v[2].AsSpan();
        if (stretch.StartsWith("calc(", StringComparison.Ordinal) && stretch[^1] == ')')
        {
            stretch = stretch[5..^1];
        }
        var width = stretch switch
        {
            "50%" or "ultra-condensed" => "ultra-condensed",
            "62.5%" or "extra-condensed" => "extra-condensed",
            "75%" or "condensed" => "condensed",
            "87.5%" or "semi-condensed" => "semi-condensed",
            "100%" or "normal" => "normal",
            "112.5%" or "semi-expanded" => "semi-expanded",
            "125%" or "expanded" => "expanded",
            "150%" or "extra-expanded" => "extra-expanded",
            "200%" or "ultra-expanded" => "ultra-expanded",
            _ => null,
        };
        if (width is null)
        {
            return string.Empty;
        }

        var parts = new List<string>(6);
        if (v[0] != "normal")
        {
            parts.Add(v[0]);
        }

        if (v[6] != "normal")
        {
            parts.Add(v[6]);
        }

        if (v[1] is not ("normal" or "400"))
        {
            parts.Add(v[1]);
        }

        if (width != "normal")
        {
            parts.Add(width);
        }

        parts.Add(v[4] == "normal" ? v[3] : $"{v[3]} / {v[4]}");
        parts.Add(v[5]);
        return string.Join(' ', parts);
    }

    // Longhand order: color, image, position-x, position-y, size, repeat,
    // attachment, origin, clip. The color belongs to the final layer.
    private static string Background(string[] v)
    {
        var lists = v.Skip(1).Select(SplitLayers).ToArray();
        var count = lists[0].Count;
        var layers = new string[count];
        for (var i = 0; i < count; i++)
        {
            string Layer(int list) => lists[list][i % lists[list].Count];

            var layer = $"{Layer(0)} {Layer(4)} {Layer(5)} {Layer(1)} {Layer(2)} / {Layer(3)} {Layer(6)} {Layer(7)}";
            layers[i] = i == count - 1 ? $"{v[0]} {layer}" : layer;
        }

        return string.Join(", ", layers);
    }

    // One "x y" pair per layer; the longer list sets the number of layers.
    private static string BackgroundPosition(string x, string y)
    {
        var xs = SplitLayers(x);
        var ys = SplitLayers(y);
        var count = Math.Max(xs.Count, ys.Count);
        var layers = new string[count];
        for (var i = 0; i < count; i++)
        {
            layers[i] = $"{xs[i % xs.Count]} {ys[i % ys.Count]}";
        }

        return string.Join(", ", layers);
    }

    internal static string GridLanes(string rows, string columns, string areas, string direction)
    {
        var byRow = direction == "row" || direction.StartsWith("row ", StringComparison.Ordinal);
        var tracks = byRow ? rows : columns;
        var result = tracks == "none" ? direction : $"{tracks} {direction}";
        if (areas == "none")
        {
            return result;
        }

        if (byRow)
        {
            areas = areas.Replace("\" \"", " ", StringComparison.Ordinal);
        }

        return $"{areas} {result}";
    }

    // Pair a source calculation with the expanded track it contributed.
    // The cascade can fold a constant calc() that specified style must retain.
    internal static string GridTracks(string value, IReadOnlyList<CssComponentValue> source, PropertyId? property = null)
    {
        value = GridTracks(value);
        if (value is "none" or "auto")
        {
            return value;
        }

        var columns = property is PropertyId.GridTemplateColumns or PropertyId.GridAutoColumns;
        var afterSlash = false;
        var row = false;
        var index = 0;
        var position = 0;
        var token = 0;
        List<string>? terms = null;
        for (var i = 0; i < source.Count; i++)
        {
            var item = source[i];
            if (item is CssTokenValue { Token: { Type: Tokenizer.CssTokenType.Delim, Delimiter: '/' } })
            {
                afterSlash = true;
                continue;
            }
            if (property is not null && columns != afterSlash || item is CssTokenValue { Token.Type: Tokenizer.CssTokenType.Whitespace })
            {
                continue;
            }
            if (item is CssTokenValue { Token.Type: Tokenizer.CssTokenType.String } or CssSimpleBlock)
            {
                // A new string or group following an unsized row implicitly
                // contributed an auto track.
                if (row)
                {
                    index++;
                }
                row = item is CssTokenValue;
                continue;
            }
            if (item is CssTokenValue { Token: { Type: Tokenizer.CssTokenType.Ident, Value: var keyword } }
                && (keyword.Equals("auto-flow", StringComparison.OrdinalIgnoreCase) || keyword.Equals("dense", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (item is CssFunction function && CalculationText.Specified([function]) is { } specified)
            {
                terms ??= SplitComponents(value);
                while (token < terms.Count)
                {
                    var t = token++;
                    if (!terms[t].StartsWith('[') && position++ == index)
                    {
                        terms[t] = specified;
                        break;
                    }
                }
            }
            row = false;
            index++;
        }
        return terms is null ? value : string.Join(' ', terms);
    }

    // In a subgrid an empty group advances the line number. In a regular
    // grid the track size separates lines, so [] conveys no information.
    private static string GridTracks(string value)
    {
        if (value.StartsWith("subgrid", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }
        if (value == "0")
        {
            return "0px";
        }
        if (!value.Contains("[]", StringComparison.Ordinal) && !value.Contains('0'))
        {
            return value;
        }

        var terms = SplitComponents(value);
        for (var i = terms.Count - 1; i >= 0; i--)
        {
            var term = terms[i];
            if (term == "[]")
            {
                terms.RemoveAt(i);
            }
            else if (term == "0")
            {
                terms[i] = "0px";
            }
            else if (term.StartsWith("repeat(", StringComparison.OrdinalIgnoreCase) && term.EndsWith(')')
                && SplitLayers(term[7..^1]) is [var count, var tracks])
            {
                terms[i] = $"repeat({count}, {GridTracks(tracks)})";
            }
        }
        return string.Join(' ', terms);
    }

    internal static string GridTemplate(string rows, string columns, string areas)
    {
        if (areas == "none")
        {
            return rows == "none" && columns == "none" ? "none" : $"{rows} / {columns}";
        }
        if (rows == "none" || rows.StartsWith("subgrid", StringComparison.OrdinalIgnoreCase)
            || columns.StartsWith("subgrid", StringComparison.OrdinalIgnoreCase)
            || rows.Contains("repeat(", StringComparison.OrdinalIgnoreCase)
            || columns.Contains("repeat(", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        // CSS Grid §7.4. One area string pairs with each explicit row.
        // A different column count is valid and creates implicit tracks.
        var strings = SplitComponents(areas);
        var terms = SplitComponents(rows);
        var row = 0;
        for (var i = 0; i < terms.Count; i++)
        {
            var size = terms[i];
            if (size.StartsWith('['))
            {
                continue;
            }
            if (row == strings.Count)
            {
                return string.Empty;
            }
            var cells = strings[row++];
            terms[i] = size == "auto" ? cells : $"{cells} {size}";
        }
        if (row != strings.Count)
        {
            return string.Empty;
        }
        var result = string.Join(' ', terms);
        return columns == "none" ? result : $"{result} / {columns}";
    }

    // Longhand order: template rows, template columns, template areas, auto
    // flow, auto rows, auto columns. CSS Grid 2 §7.8: a grid value sets the
    // explicit grid, or one axis of it with auto-flow for the other axis.
    internal static string Grid(string[] v)
    {
        var (rows, columns, flow, autoRows, autoColumns) = (v[0], v[1], v[3], v[4], v[5]);
        if (flow == "row" && autoRows == "auto" && autoColumns == "auto")
        {
            return GridTemplate(rows, columns, v[2]);
        }

        if (v[2] != "none")
        {
            return string.Empty;
        }

        var dense = flow is "dense" or "row dense" or "column dense" ? " dense" : string.Empty;
        if (flow is "column" or "column dense")
        {
            return columns == "none" && autoRows == "auto"
                ? $"{rows} / auto-flow{dense}{(autoColumns == "auto" ? string.Empty : $" {autoColumns}")}"
                : string.Empty;
        }

        return rows == "none" && autoColumns == "auto"
            ? $"auto-flow{dense}{(autoRows == "auto" ? string.Empty : $" {autoRows}")} / {columns}"
            : string.Empty;
    }

    // Longhand order: image, mode, position, size, repeat, origin, clip,
    // composite. A size follows a position, so a size without an authored
    // position takes the initial one.
    private static string Mask(string[] v)
    {
        var parts = new List<string>();
        if (v[0] != "none")
        {
            parts.Add(v[0]);
        }

        if (v[3] != "auto")
        {
            parts.Add($"{v[2]} / {v[3]}");
        }
        else if (v[2] is not ("0% 0%" or "left top"))
        {
            parts.Add(v[2]);
        }

        foreach (var (component, initial) in new[] { (v[4], "repeat"), (v[5], "border-box"), (v[6], "border-box"), (v[7], "add"), (v[1], "match-source") })
        {
            if (component != initial)
            {
                parts.Add(component);
            }
        }

        return parts.Count == 0 ? "none" : string.Join(' ', parts);
    }

    internal static string Transition(string property, string duration, string timing, string delay, string behavior)
        => Layers([property, duration, timing, delay, behavior], Transition, "all");

    // Longhand order: property, duration, timing function, delay, behavior.
    private static IEnumerable<string> Transition(Func<int, string> layer)
    {
        var (property, duration, timing, delay, behavior) = (layer(0), layer(1), layer(2), layer(3), layer(4));
        if (property != "all")
        {
            yield return property;
        }

        if (duration != "0s" || delay != "0s")
        {
            yield return duration;
        }

        if (timing != "ease")
        {
            yield return timing;
        }

        if (delay != "0s")
        {
            yield return delay;
        }

        if (behavior != "normal")
        {
            yield return behavior;
        }
    }

    internal static string AnimationLayers(string[] values, bool range)
    {
        if (range)
        {
            return Layers(values, AnimationRange, "normal");
        }

        // The range boundaries are reset-only subproperties.
        return values[9] == "normal" && values[10] == "normal" ? Layers(values, Animation, "none") : string.Empty;
    }

    private static IEnumerable<string> AnimationRange(Func<int, string> layer)
    {
        var start = layer(0);
        var end = layer(1);
        yield return start;
        var separator = start.IndexOf(' ');
        var first = separator < 0 ? start : start[..separator];
        if (first is "cover" or "contain" or "entry" or "exit" or "entry-crossing" or "exit-crossing"
            ? end != first
            : end is not ("normal" or "100%"))
        {
            yield return end;
        }
    }

    // Longhand order: name, duration, timing function, delay, iteration count,
    // direction, fill mode, play state, timeline, range start and range end.
    private static IEnumerable<string> Animation(Func<int, string> layer)
    {
        var name = layer(0);
        if (layer(1) is not ("0s" or "auto") || layer(3) != "0s")
        {
            yield return layer(1);
        }

        var key = name.ToLowerInvariant();
        if (layer(2) != "ease" || key is "ease" or "ease-in" or "ease-out" or "ease-in-out" or "linear" or "step-end" or "step-start")
        {
            yield return layer(2);
        }
        if (layer(3) != "0s")
        {
            yield return layer(3);
        }
        if (layer(4) != "1" || key == "infinite")
        {
            yield return layer(4);
        }
        if (layer(5) != "normal" || key is "normal" or "reverse" or "alternate" or "alternate-reverse")
        {
            yield return layer(5);
        }
        if (layer(6) != "none" || key is "forwards" or "backwards" or "both")
        {
            yield return layer(6);
        }
        if (layer(7) != "running" || key is "running" or "paused")
        {
            yield return layer(7);
        }
        if (name != "none")
        {
            yield return name;
        }
        if (layer(8) != "auto")
        {
            yield return layer(8);
        }
    }

    // The first longhand sets the number of layers; shorter lists repeat.
    private static string Layers(string[] v, Func<Func<int, string>, IEnumerable<string>> serialize, string empty)
    {
        var lists = v.Select(SplitLayers).ToArray();
        var layers = new string[lists[0].Count];
        for (var i = 0; i < layers.Length; i++)
        {
            var index = i;
            var parts = string.Join(' ', serialize(list => lists[list][index % lists[list].Count]));
            layers[i] = parts.Length == 0 ? empty : parts;
        }

        return string.Join(", ", layers);
    }

    // CSS Grid 2 §8.4: a line that the shorthand would fill in by itself is omitted.
    internal static string GridLines(string start, string end) =>
        Implied(end, start) ? start : $"{start} / {end}";

    // Longhand order: row-start, column-start, row-end, column-end.
    internal static string GridArea(string[] v)
    {
        var count = 4;
        if (Implied(v[3], v[1]))
        {
            count = 3;
            if (Implied(v[2], v[0]))
            {
                count = 2;
                if (Implied(v[1], v[0]))
                {
                    count = 1;
                }
            }
        }

        return string.Join(" / ", v.Take(count));
    }

    // An omitted line copies a <custom-ident> from its counterpart and is auto otherwise.
    private static bool Implied(string line, string counterpart) =>
        IsCustomIdent(counterpart) ? line == counterpart : line == "auto";

    private static bool IsCustomIdent(string line)
    {
        if (line == "auto")
        {
            return false;
        }
        // Escaped digits can include a terminating space. Conversely,
        // a leading hyphen can belong to a negative line number.
        var tokens = new Tokenizer.CssTokenizer(line);
        return tokens.NextToken().Type == Tokenizer.CssTokenType.Ident && tokens.NextToken().Type == Tokenizer.CssTokenType.Eof;
    }

    private static List<string> SplitLayers(string value)
    {
        var layers = new List<string>();
        var depth = 0;
        var start = 0;
        var quote = '\0';
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\')
            {
                i++;
                continue;
            }
            if (quote != '\0')
            {
                if (value[i] == quote)
                {
                    quote = '\0';
                }
                continue;
            }
            switch (value[i])
            {
                case '\'' or '"':
                    quote = value[i];
                    break;
                case '(':
                    depth++;
                    break;
                case ')':
                    depth--;
                    break;
                case ',' when depth == 0:
                    layers.Add(value[start..i].Trim());
                    start = i + 1;
                    break;
            }
        }

        layers.Add(value[start..].Trim());
        return layers;
    }
}
