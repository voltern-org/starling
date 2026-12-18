// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Css.WebAnimations;
using Starling.Dom;
using Starling.Dom.Svg;

namespace Starling.Css.Animations;

// SVG Animations §§2.9–2.10: map linear path animations onto the document clock.
internal sealed class SvgPathAnimations
{
    private readonly Dictionary<SvgPathElement, State> _paths = [];

    private sealed record Entry(Element Element, (string Name, string Value)[] Attributes, WebAnimation Animation)
    {
        public bool Matches(Element element)
        {
            if (Element != element || Attributes.Length != element.Attributes.Count)
            {
                return false;
            }

            for (var i = 0; i < Attributes.Length; i++)
            {
                var attribute = element.Attributes[i];
                if (Attributes[i] != (attribute.Name, attribute.Value))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private sealed class State
    {
        public int Version { get; set; }
        public List<Entry> Entries { get; } = [];

        public void CancelFrom(int index)
        {
            while (Entries.Count > index)
            {
                Entries[^1].Animation.Cancel();
                Entries.RemoveAt(Entries.Count - 1);
            }
        }
    }

    public void Refresh(DocumentAnimations document)
    {
        foreach (var path in _paths.Keys)
        {
            Observe(path, document);
        }
    }

    public void Observe(SvgPathElement path, DocumentAnimations document)
    {
        _paths.TryGetValue(path, out var state);
        var version = path.OwnerDocument?.MutationVersion ?? -1;
        if (state?.Version == version || (state is null && path.FirstChild is null))
        {
            return;
        }

        var index = 0;
        for (var node = path.IsConnected ? path.FirstChild : null; node is not null; node = node.NextSibling)
        {
            if (node is not SvgElement { LocalName: "animate" } element || element.GetAttribute("attributeName") != "d")
            {
                continue;
            }

            if (state is not null && index < state.Entries.Count && state.Entries[index].Matches(element))
            {
                index++;
                continue;
            }

            if (Create(path, element) is not { } effect)
            {
                continue;
            }

            state ??= _paths[path] = new State();
            // Later effects must keep their document order in the effect stack.
            state.CancelFrom(index);
            var animation = new WebAnimation(document, effect, document.Timeline);
            animation.SetStartTime(0);
            state.Entries.Add(new Entry(element, element.Attributes.Select(static a => (a.Name, a.Value)).ToArray(), animation));
            index++;
        }

        if (state is null)
        {
            return;
        }

        state.CancelFrom(index);
        state.Version = version;
        if (index == 0)
        {
            _paths.Remove(path);
        }
    }

    private static KeyframeEffect? Create(SvgPathElement path, Element element)
    {
        if (element.HasAttribute("href") || element.HasAttributeNS("http://www.w3.org/1999/xlink", "href")
            || element.GetAttribute("calcMode") is not (null or "linear") || element.HasAttribute("keyTimes")
            || element.HasAttribute("end") || element.HasAttribute("repeatDur")
            || element.GetAttribute("additive") == "sum" || element.GetAttribute("accumulate") == "sum"
            || Clock(element.GetAttribute("dur")) is not (> 0 and var duration)
            || Clock(element.GetAttribute("begin") ?? "0") is not { } delay)
        {
            return null;
        }

        var count = element.GetAttribute("repeatCount");
        var iterations = 1d;
        if (count == "indefinite")
        {
            iterations = double.PositiveInfinity;
        }
        else if (count is not null && (!double.TryParse(count, NumberStyles.Float, CultureInfo.InvariantCulture, out iterations)
            || !double.IsFinite(iterations) || iterations <= 0))
        {
            return null;
        }

        var list = element.GetAttribute("values");
        var values = list?.Split(';', StringSplitOptions.TrimEntries)
            ?? [element.GetAttribute("from") ?? "", element.GetAttribute("to") ?? ""];
        var length = values.Length - (list is not null && values[^1].Length == 0 ? 1 : 0);
        if (length == 0)
        {
            return null;
        }

        var frames = new EffectKeyframe[Math.Max(2, length)];
        for (var i = 0; i < length; i++)
        {
            if (CssPathData.TryParse(values[i]) is not { Count: > 0 } segments)
            {
                return null;
            }

            var value = CssPathData.Absolute(new CssPathShape(CssFillRule.Nonzero, segments));
            var offset = (double)i / (frames.Length - 1);
            frames[i] = new EffectKeyframe(offset, offset, Easing.Linear, null, [KeyframeProperty.FromValue(PropertyId.D, value)]);
        }

        if (length == 1)
        {
            frames[1] = frames[0] with { Offset = 1, ComputedOffset = 1 };
        }

        var timing = EffectTiming.Default.With(new OptionalEffectTiming
        {
            Delay = delay,
            Duration = new IterationDuration.Milliseconds(duration),
            Iterations = iterations,
            Fill = element.GetAttribute("fill") == "freeze" ? FillMode.Forwards : FillMode.None,
        }, out _);
        return new KeyframeEffect(path, frames, timing);
    }

    private static double? Clock(string? text)
    {
        var value = text.AsSpan().Trim();
        var (suffix, scale) = value switch
        {
            [.., 'm', 's'] => (2, 1),
            [.., 's'] => (1, 1000),
            [.., 'm', 'i', 'n'] => (3, 60000),
            [.., 'h'] => (1, 3600000),
            _ => (0, 1000),
        };
        return double.TryParse(value[..^suffix], NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var time) && double.IsFinite(time * scale) ? time * scale : null;
    }
}
