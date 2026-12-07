// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;

namespace Starling.Css.Cssom;

/// <summary>Serializes a shorthand from the resolved values of its longhands
/// (CSSOM §6.7.2 "serialize a CSS value", shorthand case). Components that
/// equal their initial value are left out where the shorthand allows it.</summary>
internal static class ShorthandSerializer
{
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
            "overflow" or "gap" or "grid-gap" or "place-items" or "place-content" or "place-self" or "overscroll-behavior"
                or "margin-inline" or "margin-block" or "padding-inline" or "padding-block" or "inset-inline" or "inset-block"
                or "border-inline-width" or "border-inline-style" or "border-inline-color"
                or "border-block-width" or "border-block-style" or "border-block-color" or "contain-intrinsic-size" =>
                v[0] == v[1] ? v[0] : $"{v[0]} {v[1]}",
            "text-wrap" => v[1] == "auto" ? v[0] : v[0] == "wrap" ? v[1] : $"{v[0]} {v[1]}",
            "grid-row-gap" or "grid-column-gap" => v[0],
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
            "font" => Font(v),
            "background" => Background(v),
            "background-position" => BackgroundPosition(v[0], v[1]),
            "mask" or "-webkit-mask" => Mask(v),
            "transition" => Layers(v, Transition, "all"),
            "animation" => Layers(v, Animation, "none"),
            "grid-row" or "grid-column" => GridLines(v[0], v[1]),
            "grid-area" => GridArea(v),
            "grid-template" or "grid" => v[2] == "none"
                ? v[0] == "none" && v[1] == "none" ? "none" : $"{v[0]} / {v[1]}"
                : string.Empty,
            "scroll-timeline" or "view-timeline" => v[1] == "block" ? v[0] : $"{v[0]} {v[1]}",
            _ => string.Empty,
        };
    }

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

    // Longhand order: style, weight, stretch, size, line-height, family.
    private static string Font(string[] v)
    {
        var parts = new List<string>(6);
        if (v[0] != "normal")
        {
            parts.Add(v[0]);
        }

        if (v[1] is not ("normal" or "400"))
        {
            parts.Add(v[1]);
        }

        if (v[2] is not ("normal" or "100%"))
        {
            parts.Add(v[2]);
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

    // Longhand order: image, mode, position, size, repeat, origin, clip, composite.
    private static string Mask(string[] v)
    {
        if (v[0] == "none")
        {
            return "none";
        }

        var parts = new List<string> { v[0] };
        if (v[2] is not ("0% 0%" or "left top"))
        {
            parts.Add(v[3] == "auto" ? v[2] : $"{v[2]} / {v[3]}");
        }

        foreach (var (component, initial) in new[] { (v[4], "repeat"), (v[5], "border-box"), (v[6], "border-box"), (v[7], "add"), (v[1], "match-source") })
        {
            if (component != initial)
            {
                parts.Add(component);
            }
        }

        return string.Join(' ', parts);
    }

    // Longhand order: property, duration, timing function, delay.
    private static IEnumerable<string> Transition(Func<int, string> layer)
    {
        var (property, duration, timing, delay) = (layer(0), layer(1), layer(2), layer(3));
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
    }

    // Longhand order: name, duration, timing function, delay, iteration count,
    // direction, fill mode, play state. The name comes last.
    private static IEnumerable<string> Animation(Func<int, string> layer)
    {
        if (layer(1) != "0s" || layer(3) != "0s")
        {
            yield return layer(1);
        }

        foreach (var (index, initial) in new[] { (2, "ease"), (3, "0s"), (4, "1"), (5, "normal"), (6, "none"), (7, "running") })
        {
            if (layer(index) != initial)
            {
                yield return layer(index);
            }
        }

        yield return layer(0);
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
    private static string GridLines(string start, string end) =>
        Implied(end, start) ? start : $"{start} / {end}";

    // Longhand order: row-start, column-start, row-end, column-end.
    private static string GridArea(string[] v)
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

    private static bool IsCustomIdent(string line) =>
        line != "auto" && line.Length > 0 && (char.IsAsciiLetter(line[0]) || line[0] is '_' or '-') && !line.Contains(' ', StringComparison.Ordinal);

    private static List<string> SplitLayers(string value)
    {
        var layers = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < value.Length; i++)
        {
            switch (value[i])
            {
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
