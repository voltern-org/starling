// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing.Processing;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom.Svg;
using Starling.Paint.DisplayList;

namespace Starling.Paint.Svg;

/// <summary>
/// The element names and attributes both front ends of the render tree read
/// the same way: which node case an element makes, and the geometry,
/// reference and resource attributes each case parses.
/// </summary>
internal static class SvgNodeAttributes
{
    /// <summary>
    /// A new node for an element named <paramref name="name"/> under
    /// <paramref name="parent"/>, or null for an element that never draws and
    /// holds nothing to draw, such as <c>title</c>.
    /// </summary>
    public static SvgNode? Create(string name, SvgNode? parent, Dom.Element? element) => name switch
    {
        "style" or "title" or "desc" or "metadata" => null,
        "svg" when parent is null => new SvgNode.OuterSvg { Element = element },
        "svg" => new SvgNode.Viewport { Element = element },
        "g" => new SvgNode.Group(SvgGroupKind.G) { Element = element },
        "a" => new SvgNode.Group(SvgGroupKind.Anchor) { Element = element },
        "switch" => new SvgNode.Group(SvgGroupKind.Switch) { Element = element },
        "defs" => new SvgNode.Group(SvgGroupKind.Defs) { Element = element },
        "symbol" => new SvgNode.Group(SvgGroupKind.Symbol) { Element = element },
        "rect" or "circle" or "ellipse" or "line" or "polyline" or "polygon" or "path"
            => new SvgNode.Shape(new SvgGeometry.PathData(null, default)) { Element = element },
        "text" => new SvgNode.Text { Element = element },
        "tspan" when parent is SvgNode.Text => new SvgNode.TextSpan { Element = element },
        "image" => new SvgNode.Image { Element = element },
        "use" => new SvgNode.Use { Element = element },
        "linearGradient" => new SvgNode.PaintServer.Gradient.Linear { Element = element },
        "radialGradient" => new SvgNode.PaintServer.Gradient.Radial { Element = element },
        "pattern" => new SvgNode.PaintServer.Pattern { Element = element },
        "stop" => new SvgNode.Stop { Element = element },
        "clipPath" => new SvgNode.ClipPath { Element = element },
        "mask" => new SvgNode.Mask { Element = element },
        "marker" => new SvgNode.Marker { Element = element },
        "filter" => new SvgNode.Filter { Element = element },
        _ when parent is SvgNode.Filter => new SvgNode.FilterPrimitive(SvgFilterEffect.Unsupported.Instance) { Element = element },
        _ => new SvgNode.Group(SvgGroupKind.Unknown) { Element = element },
    };

    /// <summary>True when <paramref name="node"/>, made for an element named
    /// <paramref name="name"/>, is still the case <see cref="Create"/> makes
    /// for it under <paramref name="parent"/>. Only the cases that depend on
    /// the parent can stop fitting.</summary>
    public static bool Fits(SvgNode node, string name, SvgNode? parent) => node switch
    {
        SvgNode.OuterSvg => parent is null,
        SvgNode.Viewport => parent is not null,
        SvgNode.TextSpan => parent is SvgNode.Text,
        SvgNode.FilterPrimitive => parent is SvgNode.Filter,
        SvgNode.Group { Kind: SvgGroupKind.Unknown } => parent is not SvgNode.Filter && !(name == "tspan" && parent is SvgNode.Text),
        _ => true,
    };

    /// <summary>
    /// Sets the fields of <paramref name="node"/> that come from its own
    /// attributes, read by local name through <paramref name="attr"/>.
    /// </summary>
    public static void Read(SvgNode node, string name, Func<string, string?> attr, ComputedStyle? style)
    {
        SvgLength? GeometryLength(PropertyId id, string attribute) => style is null
            ? Length(attr, attribute) : SvgLength.FromComputed(style.Get(id));

        node.Id = attr("id") is { Length: > 0 } id ? id : null;
        node.PassesConditions = PassesConditions(attr);
        switch (node)
        {
            case SvgNode.Shape shape:
                shape.Geometry = name switch
                {
                    "rect" => new SvgGeometry.Rect(GeometryLength(PropertyId.X, "x"), GeometryLength(PropertyId.Y, "y"),
                        GeometryLength(PropertyId.Width, "width"), GeometryLength(PropertyId.Height, "height"),
                        GeometryLength(PropertyId.Rx, "rx"), GeometryLength(PropertyId.Ry, "ry")),
                    "circle" => new SvgGeometry.Circle(GeometryLength(PropertyId.Cx, "cx"), GeometryLength(PropertyId.Cy, "cy"), GeometryLength(PropertyId.R, "r")),
                    "ellipse" => new SvgGeometry.Ellipse(GeometryLength(PropertyId.Cx, "cx"), GeometryLength(PropertyId.Cy, "cy"),
                        GeometryLength(PropertyId.Rx, "rx"), GeometryLength(PropertyId.Ry, "ry")),
                    "line" => new SvgGeometry.Line(Length(attr, "x1"), Length(attr, "y1"), Length(attr, "x2"), Length(attr, "y2")),
                    "polyline" => new SvgGeometry.Poly(SvgGeometry.Poly.ParsePoints(attr("points")), Closed: false),
                    "polygon" => new SvgGeometry.Poly(SvgGeometry.Poly.ParsePoints(attr("points")), Closed: true),
                    _ => SvgGeometry.PathData.Parse(style is null ? attr("d") : (style.Get(PropertyId.D) as CssPathShape)?.Data),
                };
                break;
            case SvgNode.Text text:
                text.X = Length(attr, "x");
                text.Y = Length(attr, "y");
                break;
            case SvgNode.TextSpan span:
                span.X = Length(attr, "x");
                span.Y = Length(attr, "y");
                span.Dx = SvgLength.ParseNumber(attr("dx"));
                span.Dy = SvgLength.ParseNumber(attr("dy"));
                break;
            case SvgNode.Image image:
                image.PreserveAspectRatio = attr("preserveAspectRatio");
                image.ClipOverflow = style?.Get(PropertyId.OverflowX) is not CssKeyword { Name: "visible" };
                image.ObjectFit = (style?.Get(PropertyId.ObjectFit) as CssKeyword)?.Name ?? "fill";
                image.ObjectPosition = style?.Get(PropertyId.ObjectPosition);
                image.X = GeometryLength(PropertyId.X, "x");
                image.Y = GeometryLength(PropertyId.Y, "y");
                image.Width = GeometryLength(PropertyId.Width, "width");
                image.Height = GeometryLength(PropertyId.Height, "height");
                break;
            case SvgNode.Use use:
                use.Href = Href(attr);
                use.X = GeometryLength(PropertyId.X, "x");
                use.Y = GeometryLength(PropertyId.Y, "y");
                break;
            case SvgNode.OuterSvg outer:
                outer.ViewBox = SvgViewport.ViewBox(attr("viewBox"));
                outer.PreserveAspectRatio = attr("preserveAspectRatio");
                outer.Width = SvgViewport.AbsoluteLength(attr("width"));
                outer.Height = SvgViewport.AbsoluteLength(attr("height"));
                break;
            case SvgNode.Viewport viewport:
                viewport.X = Length(attr, "x");
                viewport.Y = Length(attr, "y");
                viewport.Width = Length(attr, "width");
                viewport.Height = Length(attr, "height");
                viewport.ViewBox = SvgViewport.ViewBox(attr("viewBox"));
                viewport.PreserveAspectRatio = attr("preserveAspectRatio");
                break;
            case SvgNode.PaintServer.Gradient gradient:
                gradient.Href = Href(attr);
                gradient.BoundingBoxUnits = attr("gradientUnits") is { } units
                    ? units.Equals("objectBoundingBox", StringComparison.OrdinalIgnoreCase)
                    : null;
                gradient.GradientTransform = attr("gradientTransform") is { } transform ? SvgElementTransform.ParseAttribute(transform) : null;
                gradient.Spread = attr("spreadMethod")?.Trim().ToLowerInvariant() switch
                {
                    null => null,
                    "repeat" => GradientRepetitionMode.Repeat,
                    "reflect" => GradientRepetitionMode.Reflect,
                    _ => GradientRepetitionMode.None,
                };
                if (gradient is SvgNode.PaintServer.Gradient.Linear linear)
                {
                    linear.X1 = Length(attr, "x1");
                    linear.Y1 = Length(attr, "y1");
                    linear.X2 = Length(attr, "x2");
                    linear.Y2 = Length(attr, "y2");
                }
                else if (gradient is SvgNode.PaintServer.Gradient.Radial radial)
                {
                    radial.Cx = Length(attr, "cx");
                    radial.Cy = Length(attr, "cy");
                    radial.R = Length(attr, "r");
                }

                break;
            case SvgNode.PaintServer.Pattern pattern:
                pattern.BoundingBoxUnits = (attr("patternUnits") ?? "objectBoundingBox").Equals("objectBoundingBox", StringComparison.OrdinalIgnoreCase);
                pattern.X = SvgLength.ParseNumber(attr("x"));
                pattern.Y = SvgLength.ParseNumber(attr("y"));
                pattern.Width = SvgLength.ParseNumber(attr("width"));
                pattern.Height = SvgLength.ParseNumber(attr("height"));
                pattern.PatternTransform = attr("patternTransform") is { } patternTransform
                    ? SvgElementTransform.ParseAttribute(patternTransform) : null;
                break;
            case SvgNode.Stop stop:
                stop.Offset = StopOffset(attr("offset"));
                break;
            case SvgNode.ClipPath clip:
                clip.BoundingBoxUnits = string.Equals(attr("clipPathUnits")?.Trim(), "objectBoundingBox", StringComparison.Ordinal);
                break;
            case SvgNode.Mask mask:
                mask.UserSpaceUnits = attr("maskUnits")?.Trim() == "userSpaceOnUse";
                mask.X = Length(attr, "x");
                mask.Y = Length(attr, "y");
                mask.Width = Length(attr, "width");
                mask.Height = Length(attr, "height");
                break;
            case SvgNode.Marker marker:
                marker.RefX = SvgLength.ParseNumber(attr("refX"));
                marker.RefY = SvgLength.ParseNumber(attr("refY"));
                marker.UserSpaceUnits = (attr("markerUnits") ?? "strokeWidth").Equals("userSpaceOnUse", StringComparison.OrdinalIgnoreCase);
                break;
            case SvgNode.FilterPrimitive primitive:
                primitive.In = attr("in")?.Trim();
                primitive.In2 = attr("in2")?.Trim();
                primitive.Result = attr("result")?.Trim() is { Length: > 0 } result ? result : null;
                primitive.Effect = FilterEffect(name, attr);
                break;
        }
    }

    /// <summary>Sets a stop's color from its <c>stop-color</c> and <c>stop-opacity</c>
    /// declarations; null leaves the initial black or opacity 1.</summary>
    public static void SetStopColor(SvgNode.Stop stop, string? color, string? opacity)
    {
        var stopColor = Color.Black;
        if (color is not null && SvgColor.TryParse(color, Color.Black, out var parsed, out var none))
        {
            stopColor = none ? Color.Transparent : parsed;
        }

        var stopOpacity = 1f;
        if (opacity is not null && float.TryParse(opacity.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var o))
        {
            stopOpacity = Math.Clamp(o, 0f, 1f);
        }

        var px = stopColor.ToPixel<SixLabors.ImageSharp.PixelFormats.Rgba32>();
        px.A = (byte)Math.Clamp((int)Math.Round(px.A / 255f * stopOpacity * 255f), 0, 255);
        stop.Color = Color.FromPixel(px);
    }

    /// <summary>The id a same-document <c>href</c> or <c>xlink:href</c> names, or null.</summary>
    private static string? Href(Func<string, string?> attr)
        => attr("href")?.Trim() is ['#', .. var id] && id.Trim() is { Length: > 0 } trimmed ? trimmed : null;

    private static SvgLength? Length(Func<string, string?> attr, string name) => SvgLength.Parse(attr(name));

    // A number or percentage, clamped to 0 to 1.
    private static float StopOffset(string? text)
    {
        if (text is null)
        {
            return 0f;
        }

        var trimmed = text.Trim();
        if (trimmed.EndsWith('%')
            && float.TryParse(trimmed[..^1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
        {
            return Math.Clamp(pct / 100f, 0f, 1f);
        }

        return float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var raw) ? Math.Clamp(raw, 0f, 1f) : 0f;
    }

    private static SvgFilterEffect FilterEffect(string name, Func<string, string?> attr)
    {
        switch (name)
        {
            case "feGaussianBlur":
                var sd = (attr("stdDeviation") ?? "0").Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
                return new SvgFilterEffect.Blur(sd.Length > 0 && float.TryParse(sd[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0f);
            case "feOffset":
                return new SvgFilterEffect.Offset(SvgLength.ParseNumber(attr("dx")) ?? 0, SvgLength.ParseNumber(attr("dy")) ?? 0);
            case "feFlood":
                var color = SvgColor.TryParse(attr("flood-color") ?? "black", Color.Black, out var fc, out var none) && !none ? fc : Color.Black;
                if (float.TryParse(attr("flood-opacity"), NumberStyles.Float, CultureInfo.InvariantCulture, out var fo))
                {
                    var px = color.ToPixel<SixLabors.ImageSharp.PixelFormats.Rgba32>();
                    px.A = (byte)MathF.Round(px.A * Math.Clamp(fo, 0f, 1f));
                    color = Color.FromPixel(px);
                }

                return new SvgFilterEffect.Flood(color);
            case "feBlend":
                return new SvgFilterEffect.Blend(BlendModes.FromKeyword((attr("mode") ?? "normal").Trim().ToLowerInvariant()));
            default:
                return SvgFilterEffect.Unsupported.Instance;
        }
    }

    /// <summary>
    /// SVG 1.1 §5.8 conditional processing: no extension is supported, the
    /// user agent's language is English, and every feature string passes.
    /// </summary>
    private static bool PassesConditions(Func<string, string?> attr)
    {
        if (!string.IsNullOrWhiteSpace(attr("requiredExtensions")))
        {
            return false;
        }

        if (attr("systemLanguage") is not { } lang)
        {
            return true;
        }

        foreach (var tag in lang.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = tag.IndexOf('-');
            if ((dash < 0 ? tag : tag[..dash]).Equals("en", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
