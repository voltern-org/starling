// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using Starling.Paint.Svg;

namespace Starling.Paint;

public static class PathGeometrySource
{
    /// <summary>Bounds of the transformed path in CSS pixels, excluding the empty corners of its box.</summary>
    public static Rect TransformedBounds(ClipShape shape, Matrix2D transform)
    {
        var path = ImageSharpBackend.ToPath(shape).Transform(ImageSharpBackend.ToCanvasMatrix(transform, 1));
        var bounds = path.Bounds;
        return new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    /// <summary>Returns stroke and decoration outlines in CSS pixels, in paint order.</summary>
    public static IReadOnlyList<DecorationFill> GetFills(DisplayItem item, FontFaceRegistry? webFonts)
    {
        ArgumentNullException.ThrowIfNull(item);
        switch (item)
        {
            case DrawBorderSides border:
                return DecorationGeometrySource.GetFills(border);
            case DrawTextDecoration decoration:
                return DecorationGeometrySource.GetFills(decoration, webFonts);
            case StrokeRect or StrokeRoundedRect or StrokeSegments:
                var fills = new List<DecorationFill>(1);
                ImageSharpBackend.DrawStroke(new PathTarget(fills), item);
                return fills;
            default:
                throw new NotSupportedException($"No stroke or decoration geometry for {item.GetType().Name}.");
        }
    }

    /// <summary>Returns closed contours in CSS pixels, or null for an empty region.</summary>
    public static ClipShape.Polygon? Flatten(ClipShape shape) => shape switch
    {
        ClipShape.Polygon polygon => polygon,
        ClipShape.Empty => null,
        _ => SvgRenderer.Region(ImageSharpBackend.ToPath(shape), false, Matrix3x2.Identity) as ClipShape.Polygon,
    };
}
