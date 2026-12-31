// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Starling.Css.Cascade;
using Starling.Css.Values;

namespace Starling.Css.CounterStyle;

/// <summary>An image symbol inserted before the UTF-16 offset in the counter text.</summary>
public readonly record struct CounterImage(int Offset, CssValue Image);

/// <summary>A counter representation in logical order. Multiple images can share one text offset.</summary>
public readonly record struct CounterOutput(string Text, IReadOnlyList<CounterImage> Images);

public sealed partial class CounterStyleResolver
{
    /// <summary>Returns the text and image runs for a named counter style.
    /// Only a list marker receives the requested style's prefix and suffix.</summary>
    public CounterOutput RenderOutput(string styleName, int value, ComputedStyle style, bool marker)
    {
        var output = RenderNamed(styleName, value, style, marker);
        return new CounterOutput(output.Text, output.Images ?? []);
    }

    private Representation RenderNamed(string styleName, int value, ComputedStyle? style, bool marker)
    {
        var core = RenderCore(styleName, value, 0, signed: true, style);
        if (!marker)
        {
            return core;
        }
        var (prefix, suffix, _, _) = Affixes(styleName);
        return Representation.Wrap(prefix, core, suffix);
    }

    private readonly record struct Representation(string Text, IReadOnlyList<CounterImage>? Images = null)
    {
        public static implicit operator Representation(string text) => new(text);

        internal static Representation Symbol(string text, CssValue? image)
            => image is null ? new(text) : new("", [new CounterImage(0, image)]);

        internal static Representation Wrap(Representation prefix, Representation core, Representation suffix)
        {
            var text = prefix.Text + core.Text + suffix.Text;
            if (prefix.Images is null && core.Images is null && suffix.Images is null)
            {
                return new(text);
            }
            var images = new List<CounterImage>();
            AppendImages(images, prefix, 0);
            AppendImages(images, core, prefix.Text.Length);
            AppendImages(images, suffix, prefix.Text.Length + core.Text.Length);
            return new(text, images);
        }

        private static void AppendImages(List<CounterImage> result, Representation source, int offset)
        {
            if (source.Images is { } images)
            {
                foreach (var image in images)
                {
                    result.Add(image with { Offset = offset + image.Offset });
                }
            }
        }

        internal int GraphemeCount()
        {
            var count = 0;
            var start = 0;
            if (Images is { } images)
            {
                foreach (var image in images)
                {
                    count += Graphemes(Text.AsSpan(start, image.Offset - start)) + 1;
                    start = image.Offset;
                }
            }
            return count + Graphemes(Text.AsSpan(start));
        }

        // The string API represents images as object replacements. Keep
        // literal replacement characters distinct in the structured API.
        internal string Label()
        {
            if (Images is null)
            {
                return Text;
            }
            var result = new StringBuilder(Text.Length + Images.Count);
            var start = 0;
            foreach (var image in Images)
            {
                result.Append(Text, start, image.Offset - start).Append('\ufffc');
                start = image.Offset;
            }
            return result.Append(Text, start, Text.Length - start).ToString();
        }
    }

    private static IReadOnlyDictionary<(string Descriptor, int Index), CssValue>? InheritedImages(CounterStyleRule rule, CounterStyleRule parent)
    {
        if (parent.Images is null)
        {
            return rule.Images;
        }
        var result = rule.Images is null ? [] : new Dictionary<(string Descriptor, int Index), CssValue>(rule.Images);
        foreach (var (slot, image) in parent.Images)
        {
            if (slot.Descriptor == "symbols" && rule.Symbols.Count == 0
                || slot.Descriptor == "additive-symbols" && rule.AdditiveSymbols.Count == 0
                || slot.Descriptor == "pad" && !rule.HasPad)
            {
                result[slot] = image;
            }
        }
        return result;
    }

    /// <summary>CSS Counter Styles 3 §4. Anonymous styles default to symbolic,
    /// start fixed numbering at one and add one space only to a list marker.</summary>
    public static CounterOutput Anonymous(CssFunctionValue function, int value, bool marker)
    {
        var args = function.Arguments;
        var start = 0;
        var system = CounterSystem.Symbolic;
        if (args.Count > 0 && args[0] is CssKeyword keyword)
        {
            start = 1;
            system = CounterStyleParser.SystemOf(keyword.Name);
        }

        Span<int> slots = stackalloc int[CounterSymbolRuns.DigitSlots];
        var used = value < 1 && system is CounterSystem.Alphabetic or CounterSystem.Symbolic
            ? -1 : CounterSymbolRuns.Write(slots, system, value, args.Count - start, 1);
        if (used < 0)
        {
            return DecimalOutput(value, marker);
        }

        var result = new StringBuilder();
        List<CounterImage>? images = null;
        if (system == CounterSystem.Numeric && value < 0)
        {
            result.Append('-');
        }
        for (var i = 0; i < used; i += 2)
        {
            var item = args[start + slots[i]];
            var copies = slots[i + 1];
            if (item is CssString text)
            {
                if (result.Length + (long)copies * text.Value.Length > MaxRepresentationLength)
                {
                    return DecimalOutput(value, marker);
                }
                Append(result, text.Value, copies);
            }
            else
            {
                images ??= [];
                for (var copy = 0; copy < copies; copy++)
                {
                    images.Add(new CounterImage(result.Length, item));
                }
            }
        }
        if (marker)
        {
            result.Append(' ');
        }
        return new CounterOutput(result.ToString(), (IReadOnlyList<CounterImage>?)images ?? []);
    }

    private static CounterOutput DecimalOutput(int value, bool marker)
        => new(value.ToString(CultureInfo.InvariantCulture) + (marker ? " " : ""), []);
}
