// SPDX-License-Identifier: Apache-2.0
namespace Starling.Common.Image;

/// <summary>
/// The natural dimensions of an image (CSS Images 3 §5.1): a natural width,
/// height and aspect ratio, each of which may be missing. Two positive
/// dimensions determine the ratio.
/// </summary>
public readonly record struct NaturalSize
{
    private NaturalSize(double? width, double? height, double? ratio)
    {
        Width = width;
        Height = height;
        Ratio = ratio;
    }

    /// <summary>The natural width in CSS pixels, or null when the image has none.</summary>
    public double? Width { get; }

    /// <summary>The natural height in CSS pixels, or null when the image has none.</summary>
    public double? Height { get; }

    /// <summary>The natural aspect ratio, width over height, or null when the image has none.</summary>
    public double? Ratio { get; }

    /// <summary>A natural width and height, which also set the ratio.</summary>
    public static NaturalSize Of(double width, double height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        return new NaturalSize(width, height, width / height);
    }

    /// <summary>
    /// Negative or non-finite sizes count as missing. A zero dimension keeps
    /// its size but cannot set the ratio. In that case an SVG viewBox can
    /// still supply <paramref name="ratio"/>.
    /// </summary>
    public static NaturalSize Partial(double? width, double? height, double? ratio)
    {
        var w = ValidSize(width);
        var h = ValidSize(height);
        if (w is > 0 && h is > 0)
        {
            return new NaturalSize(w, h, w / h);
        }

        return new NaturalSize(w, h, ValidRatio(ratio));
    }

    /// <summary>
    /// The concrete object size with no specified size, by the CSS Images 3
    /// §5.2 default sizing algorithm: a missing dimension follows the ratio,
    /// and an image with neither fits the default object size by its ratio,
    /// or fills it.
    /// </summary>
    public (double Width, double Height) Concrete(double defaultWidth, double defaultHeight)
    {
        if (Width is { } nw && Height is { } nh)
        {
            return (nw, nh);
        }

        if (Width is { } onlyWidth)
        {
            return (onlyWidth, Ratio is { } r ? onlyWidth / r : defaultHeight);
        }

        if (Height is { } onlyHeight)
        {
            return (Ratio is { } r ? onlyHeight * r : defaultWidth, onlyHeight);
        }

        if (Ratio is { } ratio)
        {
            // Contain constraint against the default object size.
            return defaultWidth / defaultHeight > ratio
                ? (defaultHeight * ratio, defaultHeight)
                : (defaultWidth, defaultWidth / ratio);
        }

        return (defaultWidth, defaultHeight);
    }

    private static double? ValidSize(double? value)
        => value is { } v && double.IsFinite(v) && v >= 0 ? v : null;

    private static double? ValidRatio(double? value)
        => value is { } v && double.IsFinite(v) && v > 0 ? v : null;
}
