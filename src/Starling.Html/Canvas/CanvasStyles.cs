// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Canvas;
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Html.Canvas;

/// <summary>HTML §4.12.5.1.8: an opaque gradient object. Its geometry is
/// fixed at creation; script can only add color stops.</summary>
public sealed class CanvasGradient
{
    private readonly Func<IReadOnlyList<CanvasColorStop>, CanvasPaint> _paint;
    private readonly List<(double Offset, CssColor Color)> _stops = [];

    private CanvasGradient(Func<IReadOnlyList<CanvasColorStop>, CanvasPaint> paint)
    {
        _paint = paint;
    }

    public static CanvasGradient Linear(double x0, double y0, double x1, double y1) =>
        new(stops => new CanvasLinearGradientPaint(x0, y0, x1, y1, stops));

    /// <summary>Throws <c>IndexSizeError</c> when either radius is negative.</summary>
    public static CanvasGradient Radial(double x0, double y0, double r0, double x1, double y1, double r1)
    {
        if (r0 < 0 || r1 < 0)
        {
            throw DomException.Create("IndexSizeError", "A gradient radius is negative.");
        }

        return new(stops => new CanvasRadialGradientPaint(x0, y0, r0, x1, y1, r1, stops));
    }

    public static CanvasGradient Conic(double startAngle, double x, double y) =>
        new(stops => new CanvasConicGradientPaint(startAngle, x, y, stops));

    /// <summary>Throws <c>IndexSizeError</c> for an offset outside 0 to 1 and
    /// <c>SyntaxError</c> for a color that does not parse.</summary>
    public void AddColorStop(double offset, string color)
    {
        ArgumentNullException.ThrowIfNull(color);
        if (offset is < 0 or > 1)
        {
            throw DomException.Create("IndexSizeError", "The offset is outside the range 0 to 1.");
        }

        if (!CanvasCssSyntax.TryParsePaintColor(color, static () => CanvasColor.Black, out var parsed))
        {
            throw DomException.Create("SyntaxError", $"'{color}' is not a CSS color.");
        }

        // A stop goes after every stop at the same offset.
        var index = _stops.Count;
        while (index > 0 && _stops[index - 1].Offset > offset)
        {
            index--;
        }

        _stops.Insert(index, (offset, parsed));
    }

    // A gradient can be used in contexts with different backing color spaces.
    internal CanvasPaint ToPaint(RgbPixelFormat format)
    {
        var stops = new CanvasColorStop[_stops.Count];
        for (int i = 0; i < stops.Length; i++)
        {
            var (offset, color) = _stops[i];
            stops[i] = new CanvasColorStop(offset, CanvasColors.Paint(color, format));
        }

        return _paint(stops);
    }
}

/// <summary>HTML §4.12.5.1.8: an image repeated as a fill or stroke style.</summary>
public sealed class CanvasPattern
{
    private readonly PixelLease<DecodedImage> _image;

    internal CanvasPattern(PixelLease<DecodedImage> image, bool repeatX, bool repeatY, bool originClean)
    {
        _image = image;
        RepeatX = repeatX;
        RepeatY = repeatY;
        OriginClean = originClean;
    }

    internal bool RepeatX { get; }

    internal bool RepeatY { get; }

    internal bool OriginClean { get; }

    internal CanvasMatrix Transform { get; private set; } = CanvasMatrix.Identity;

    /// <summary>Sets the pattern matrix. A matrix with a non-finite element is ignored.</summary>
    public void SetTransform(CanvasMatrix transform)
    {
        if (transform.IsFinite)
        {
            Transform = transform;
        }
    }

    // The pattern space is the image's natural size. A decoder may keep fewer
    // pixels than that, so the paint scales buffer pixels up to natural ones.
    // A pattern whose realm is gone has no pixels and paints nothing.
    internal CanvasPaint ToPaint() => _image.Pixels is { } image
        ? new CanvasPatternPaint(image, RepeatX, RepeatY,
            Transform.Multiply(new CanvasMatrix((double)image.IntrinsicWidth / image.Width, 0, 0, (double)image.IntrinsicHeight / image.Height, 0, 0)))
        : new CanvasSolidPaint(CanvasColor.TransparentBlack);
}

/// <summary>A fill or stroke style: a color, a gradient or a pattern.</summary>
public abstract record CanvasStyle
{
    private protected CanvasStyle()
    {
    }

    internal abstract CanvasPaint ToPaint(RgbPixelFormat format);
}

public sealed record CanvasColorStyle(CanvasColor Color) : CanvasStyle
{
    private readonly CssColor? _source;

    internal CanvasColorStyle(CssColor source, RgbPixelFormat format)
        : this(CanvasColors.Paint(source, format))
    {
        _source = source;
    }

    /// <summary>The style getter preserves the authored color space.</summary>
    public string Serialized => _source is null ? CanvasCssSyntax.SerializeColor(Color)
        : _source.IsColorFunction || _source.Space is not (ColorSpace.Srgb or ColorSpace.Hsl or ColorSpace.Hwb)
            ? ColorSerializer.Serialize(_source)
            : CanvasCssSyntax.SerializeColor(CanvasColors.Paint(_source, default));

    internal override CanvasPaint ToPaint(RgbPixelFormat format) => new CanvasSolidPaint(Color);
}

public sealed record CanvasGradientStyle(CanvasGradient Gradient) : CanvasStyle
{
    internal override CanvasPaint ToPaint(RgbPixelFormat format) => Gradient.ToPaint(format);
}

public sealed record CanvasPatternStyle(CanvasPattern Pattern) : CanvasStyle
{
    internal override CanvasPaint ToPaint(RgbPixelFormat format) => Pattern.ToPaint();
}

/// <summary>HTML §4.12.5.1.10: the measurements of a text run, relative to
/// the alignment point and the <c>textBaseline</c> in force.</summary>
public sealed class TextMetrics
{
    internal TextMetrics()
    {
    }

    public double Width { get; internal init; }

    public double ActualBoundingBoxLeft { get; internal init; }

    public double ActualBoundingBoxRight { get; internal init; }

    public double FontBoundingBoxAscent { get; internal init; }

    public double FontBoundingBoxDescent { get; internal init; }

    public double ActualBoundingBoxAscent { get; internal init; }

    public double ActualBoundingBoxDescent { get; internal init; }

    public double EmHeightAscent { get; internal init; }

    public double EmHeightDescent { get; internal init; }

    public double HangingBaseline { get; internal init; }

    public double AlphabeticBaseline { get; internal init; }

    public double IdeographicBaseline { get; internal init; }
}
