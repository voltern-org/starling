// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Animations;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Css.WebAnimations;

/// <summary>Web Animations 1 <c>CompositeOperation</c>.</summary>
public enum CompositeOperation { Replace, Add, Accumulate }

/// <summary>One longhand value of a keyframe.</summary>
public readonly record struct KeyframeLonghand(AnimatedProperty Property, CssValue Value);

/// <summary>One property of a keyframe: the name and text script gave, and
/// the longhands it sets. A shorthand sets each of its longhands. A value
/// that does not parse for the property sets none, so it never animates.</summary>
public sealed class KeyframeProperty
{
    private KeyframeProperty(string name, string text, IReadOnlyList<KeyframeLonghand> longhands)
    {
        Name = name;
        Text = text;
        Longhands = longhands;
    }

    /// <summary>The CSS property name, such as <c>background-color</c>.</summary>
    public string Name { get; }

    public string Text { get; }

    public IReadOnlyList<KeyframeLonghand> Longhands { get; }

    /// <summary>Parses <paramref name="text"/> as a value of the CSS property
    /// <paramref name="name"/>.</summary>
    public static KeyframeProperty Parse(string name, string text)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(text);
        return new KeyframeProperty(name, text, ParseLonghands(name, text));
    }

    /// <summary>A property that holds an already parsed longhand value.</summary>
    public static KeyframeProperty FromValue(AnimatedProperty property, CssValue value)
    {
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(value);
        return new KeyframeProperty(property.Name, ComputedStyle.ToCssText(value), [new KeyframeLonghand(property, value)]);
    }

    private static List<KeyframeLonghand> ParseLonghands(string name, string text)
    {
        if (text.Length == 0)
        {
            return [];
        }

        if (AnimatedProperty.IsCustomName(name))
        {
            var tokens = new CssParser(text).ParseComponentValueList();
            return tokens.Count == 0 ? [] : [new KeyframeLonghand(new AnimatedProperty.Custom(name), new CssCustomPropertyValue(tokens))];
        }

        try
        {
            var declarations = new CssParser(name + ":" + text).ParseDeclarationList();
            if (declarations.Count != 1 || declarations[0].Important
                || !declarations[0].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return [];
            }

            var longhands = new List<KeyframeLonghand>();
            foreach (var parsed in PropertyRegistry.Parse(declarations[0]))
            {
                if (parsed.Value is CssKeyword { Name: "inherit" or "revert" or "revert-layer" }
                    || parsed.Value is CssKeyword { Name: "initial" or "unset" } && !Interpolator.IsSize(parsed.Id))
                {
                    continue;
                }

                longhands.Add(new KeyframeLonghand(parsed.Id, parsed.Value));
            }

            return longhands;
        }
        catch (FormatException)
        {
            return [];
        }
    }
}

/// <summary>A keyframe as script or a style sheet supplies it, before its
/// computed offset is known.</summary>
public sealed record KeyframeInput(
    double? Offset,
    Easing Easing,
    CompositeOperation? Composite,
    IReadOnlyList<KeyframeProperty> Properties)
{
    // The property-indexed form spaces each property's values on its own.
    internal double? SpacedOffset { get; init; }
}

/// <summary>A keyframe of a keyframe effect (Web Animations 1 §5.3.1). A
/// null <see cref="Composite"/> is <c>auto</c>: the effect's operation applies.</summary>
public sealed record EffectKeyframe(
    double? Offset,
    double ComputedOffset,
    Easing Easing,
    CompositeOperation? Composite,
    IReadOnlyList<KeyframeProperty> Properties);

/// <summary>Builds keyframe lists from the two forms that script passes
/// (Web Animations 1 §5.3.3 "process a keyframes argument").</summary>
public static class KeyframeList
{
    /// <summary>Validates <paramref name="frames"/> and computes their offsets.
    /// Returns an error message for script to report as a <c>TypeError</c>
    /// when an offset is outside [0, 1] or the offsets are not sorted.</summary>
    public static IReadOnlyList<EffectKeyframe> Create(IReadOnlyList<KeyframeInput> frames, out string? error)
    {
        ArgumentNullException.ThrowIfNull(frames);
        error = null;
        double? previous = null;
        foreach (var frame in frames)
        {
            if (frame.Offset is not { } offset)
            {
                continue;
            }

            if (double.IsNaN(offset) || offset < 0 || offset > 1)
            {
                error = "Keyframe offsets must be between 0 and 1.";
                return [];
            }

            if (previous > offset)
            {
                error = "Keyframe offsets must be in ascending order.";
                return [];
            }

            previous = offset;
        }

        var computed = new double?[frames.Count];
        for (var i = 0; i < frames.Count; i++)
        {
            computed[i] = frames[i].Offset ?? frames[i].SpacedOffset;
        }

        // Web Animations 1 §5.3.2 "compute missing keyframe offsets".
        if (frames.Count > 0)
        {
            if (computed[^1] is null)
            {
                computed[^1] = 1;
            }

            if (frames.Count > 1 && computed[0] is null)
            {
                computed[0] = 0;
            }

            var anchor = 0;
            for (var i = 1; i < frames.Count; i++)
            {
                if (computed[i] is null)
                {
                    continue;
                }

                var gap = i - anchor;
                for (var k = anchor + 1; k < i; k++)
                {
                    computed[k] = computed[anchor] + (computed[i] - computed[anchor]) * (k - anchor) / gap;
                }

                anchor = i;
            }
        }

        var result = new EffectKeyframe[frames.Count];
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            result[i] = new EffectKeyframe(frame.Offset, computed[i] ?? 0, frame.Easing, frame.Composite, frame.Properties);
        }

        return result;
    }

    /// <summary>Converts the property-indexed form, in which each property
    /// lists its values and <paramref name="offsets"/>, <paramref name="easings"/>
    /// and <paramref name="composites"/> apply to the merged keyframes in
    /// order. Easings and composites repeat when shorter than the keyframes.</summary>
    public static IReadOnlyList<KeyframeInput> FromPropertyIndexed(
        IReadOnlyList<(string Name, IReadOnlyList<string> Values)> properties,
        IReadOnlyList<double?> offsets,
        IReadOnlyList<Easing> easings,
        IReadOnlyList<CompositeOperation?> composites)
    {
        ArgumentNullException.ThrowIfNull(properties);
        ArgumentNullException.ThrowIfNull(offsets);
        ArgumentNullException.ThrowIfNull(easings);
        ArgumentNullException.ThrowIfNull(composites);

        var spaced = new List<(double Offset, KeyframeProperty Property)>();
        foreach (var (name, values) in properties)
        {
            for (var i = 0; i < values.Count; i++)
            {
                var offset = values.Count == 1 ? 1 : (double)i / (values.Count - 1);
                spaced.Add((offset, KeyframeProperty.Parse(name, values[i])));
            }
        }

        // A stable sort keeps the property order within one offset.
        var ordered = spaced.Select((entry, index) => (entry, index))
            .OrderBy(pair => pair.entry.Offset)
            .ThenBy(pair => pair.index)
            .Select(pair => pair.entry)
            .ToList();

        var merged = new List<(double Offset, List<KeyframeProperty> Properties)>();
        foreach (var (offset, property) in ordered)
        {
            if (merged.Count > 0 && merged[^1].Offset == offset)
            {
                merged[^1].Properties.Add(property);
            }
            else
            {
                merged.Add((offset, [property]));
            }
        }

        var frames = new List<KeyframeInput>(merged.Count);
        for (var i = 0; i < merged.Count; i++)
        {
            var easing = easings.Count == 0 ? Easing.Linear : easings[i % easings.Count];
            var composite = composites.Count == 0 ? null : composites[i % composites.Count];
            var offset = i < offsets.Count ? offsets[i] : null;
            frames.Add(new KeyframeInput(offset, easing, composite, merged[i].Properties) { SpacedOffset = merged[i].Offset });
        }

        return frames;
    }
}
