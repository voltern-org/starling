// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom.Svg;

/// <summary>
/// The SVG viewport size that percentage lengths of an element resolve
/// against (SVG 2 §8.9), where the document alone decides it.
/// </summary>
public static class SvgViewport
{
    /// <summary>The user-space size of the viewport of the nearest ancestor
    /// <c>svg</c> element: its <c>viewBox</c> size, or its <c>width</c> and
    /// <c>height</c> in absolute units. Null when that needs layout, such as
    /// for an outermost <c>svg</c> sized by CSS or a percentage.</summary>
    public static (double Width, double Height)? Size(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        for (var node = element.ParentNode; node is not null; node = node.ParentNode)
        {
            if (node is not SvgSvgElement svg)
            {
                continue;
            }

            if (ViewBox(svg.GetAttributeNS(null, "viewBox")) is { } box)
            {
                return (box.Width, box.Height);
            }

            return Absolute(svg.GetAttributeNS(null, "width")) is { } width && Absolute(svg.GetAttributeNS(null, "height")) is { } height
                ? (width, height)
                : null;
        }

        return null;
    }

    /// <summary>The <c>viewBox</c> rectangle, or null when the text is absent
    /// or invalid, or the width or height is not positive.</summary>
    public static (double X, double Y, double Width, double Height)? ViewBox(string? text)
    {
        if (text is null || SvgValueParser.ParseNumberList(text) is not [var x, var y, var width, var height] || width <= 0 || height <= 0)
        {
            return null;
        }

        return (x, y, width, height);
    }

    /// <summary>
    /// The scale and translation that map <paramref name="viewBox"/> into a
    /// viewport of <paramref name="width"/> x <paramref name="height"/> under
    /// the <c>preserveAspectRatio</c> text (SVG 2 §8.2), where absent or invalid
    /// text means <c>xMidYMid meet</c>. A point (x, y) of the view box lands at
    /// (x · ScaleX + TranslateX, y · ScaleY + TranslateY).
    /// </summary>
    public static (double ScaleX, double ScaleY, double TranslateX, double TranslateY) ViewBoxTransform(
        (double X, double Y, double Width, double Height) viewBox, string? preserveAspectRatio, double width, double height)
    {
        var (align, meetOrSlice) = SvgPreserveAspectRatio.Parse(preserveAspectRatio);
        var sx = width / viewBox.Width;
        var sy = height / viewBox.Height;
        if (align == AlignNone)
        {
            return (sx, sy, -viewBox.X * sx, -viewBox.Y * sy);
        }

        var s = meetOrSlice == Slice ? Math.Max(sx, sy) : Math.Min(sx, sy);

        // Alignments run xMinYMin, xMidYMin, xMaxYMin, xMinYMid, ... from 2.
        var column = (align - 2) % 3;
        var row = (align - 2) / 3;
        var tx = (-viewBox.X * s) + ((width - (viewBox.Width * s)) * column / 2);
        var ty = (-viewBox.Y * s) + ((height - (viewBox.Height * s)) * row / 2);
        return (s, s, tx, ty);
    }

    // The SVGPreserveAspectRatio constants.
    private const int AlignNone = 1;
    private const int Slice = 2;

    /// <summary>A length in absolute units converted to CSS pixels, or null
    /// for a missing, invalid, relative or percentage length.</summary>
    public static double? AbsoluteLength(string? text) => Absolute(text);

    private static double? Absolute(string? text)
    {
        // CSS Values 4 §6.2 defines Q, which has no SVGLength IDL unit.
        var span = text.AsSpan().Trim();
        var index = 0;
        if (span is [.., 'Q' or 'q'] && SvgValueParser.TryReadNumber(span, ref index, out var number) && index == span.Length - 1)
        {
            return number * (96 / 101.6);
        }

        return SvgValueParser.TryParseLength(text, out var length) && SvgLengthValue.AbsoluteScale(length.Unit) is { } scale
            ? length.Number * scale
            : null;
    }
}
