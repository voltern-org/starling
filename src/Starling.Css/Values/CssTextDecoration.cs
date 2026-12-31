// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;

namespace Starling.Css.Values;

/// <summary>The lines CSS Text Decoration 3 §2.1 <c>text-decoration-line</c> draws.</summary>
[Flags]
public enum TextDecorationLine
{
    None = 0,
    Underline = 1 << 0,
    Overline = 1 << 1,
    LineThrough = 1 << 2,
}

/// <summary>Reads <c>text-decoration-line</c> values.</summary>
public static class CssTextDecoration
{
    internal static int Component(string name)
    {
#if STARLING_BLOOD_ENGINE
        var native = Starling.Codecs.BloodNative.CssTextDecoration(name);
        if (native != 0)
        {
            return native;
        }
#endif
        return name switch
        {
            "underline" => 1,
            "overline" => 2,
            "line-through" => 3,
            "blink" => 4,
            "none" => 5,
            "spelling-error" => 6,
            "grammar-error" => 7,
            "solid" or "double" or "dotted" or "dashed" or "wavy" => 8,
            "auto" or "from-font" or "thin" or "medium" or "thick" => 9,
            "over" or "under" => 10,
            "left" => 11,
            "right" => 12,
            "start" => 13,
            "end" => 14,
            "skip-underline" => 15,
            "skip-overline" => 16,
            "skip-line-through" => 17,
            "spaces" => 18,
            "punctuation" => 19,
            "symbols" => 20,
            "narrow" => 21,
            "filled" => 22,
            "open" => 23,
            "dot" => 24,
            "circle" => 25,
            "double-circle" => 26,
            "triangle" => 27,
            "sesame" => 28,
            _ => -1,
        };
    }

    internal static CssValue OrderedLines(List<CssValue> lines)
    {
        if (lines.Count == 1)
        {
            return lines[0];
        }

        lines.Sort(static (a, b) => Component(((CssKeyword)a).Name).CompareTo(Component(((CssKeyword)b).Name)));
        return new CssValueList(lines);
    }

    internal static CssValue Keywords(PropertyId property, List<CssValue> values)
    {
        if (values.Count == 1)
        {
            return values[0];
        }

        if (property == PropertyId.TextDecorationSkipSelf && values.Count == 3)
        {
            return new CssKeyword("skip-all");
        }

        var omitted = property switch
        {
            PropertyId.TextEmphasisPosition => "right",
            PropertyId.TextEmphasisStyle => "filled",
            _ => null,
        };
        if (omitted is not null)
        {
            if (values[0] is CssKeyword first && first.Name == omitted)
            {
                return values[1];
            }
            if (values[1] is CssKeyword second && second.Name == omitted)
            {
                return values[0];
            }
        }

        return OrderedLines(values);
    }

    internal static CssValue Inset(List<CssValue> values)
    {
        var start = Length(values[0]);
        var end = values.Count > 1 ? Length(values[1]) : start;
        return start == end ? start : new CssValueList([start, end]);

        static CssValue Length(CssValue value) => value is CssNumber { Value: 0 } ? CssLength.Zero : value;
    }

    internal static (CssValue Style, CssValue Color) Emphasis(List<CssValue> values)
    {
        CssValue? color = null;
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is CssString || values[i] is CssKeyword keyword && Component(keyword.Name) is 5 or >= 22 and <= 28)
            {
                continue;
            }
            color = values[i];
            values.RemoveAt(i);
            break;
        }

        var style = values.Count > 0 ? Keywords(PropertyId.TextEmphasisStyle, values) : PropertyRegistry.InitialValue(PropertyId.TextEmphasisStyle);
        return (style, color ?? PropertyRegistry.InitialValue(PropertyId.TextEmphasisColor));
    }

    internal static CssValue ComputeEmphasis(CssValue value, CssValue writingMode)
    {
        if (value is not CssKeyword { Name: "filled" or "open" } fill)
        {
            return value;
        }

        var shape = writingMode is CssKeyword { Name: "vertical-lr" or "vertical-rl" }
            ? new CssKeyword("sesame") : new CssKeyword("circle");
        return fill.Name == "open" ? new CssValueList([fill, shape]) : shape;
    }

    /// <summary>The lines a keyword or keyword list names; other values name none.</summary>
    public static TextDecorationLine Lines(CssValue? value)
    {
        switch (value)
        {
            case CssKeyword keyword:
                return Line(keyword.Name);
            case CssValueList list:
                var lines = TextDecorationLine.None;
                foreach (var item in list.Values)
                {
                    if (item is CssKeyword name)
                    {
                        lines |= Line(name.Name);
                    }
                }

                return lines;
            default:
                return TextDecorationLine.None;
        }
    }

    private static TextDecorationLine Line(string name)
        => name.Equals("underline", StringComparison.OrdinalIgnoreCase) ? TextDecorationLine.Underline
            : name.Equals("overline", StringComparison.OrdinalIgnoreCase) ? TextDecorationLine.Overline
            : name.Equals("line-through", StringComparison.OrdinalIgnoreCase) ? TextDecorationLine.LineThrough
            : TextDecorationLine.None;
}
