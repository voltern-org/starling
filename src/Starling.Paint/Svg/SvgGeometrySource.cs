// SPDX-License-Identifier: Apache-2.0
using System.Numerics;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.PixelFormats;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.DisplayList;

namespace Starling.Paint.Svg;

/// <summary>The transform maps local shape coordinates to image device pixels.</summary>
public sealed record SvgFill(ClipShape Shape, CssColor Color, Matrix2D Transform);

public static class SvgGeometrySource
{
    /// <summary>
    /// Returns solid fills in paint order. Width and height are device pixels;
    /// scale is device pixels per CSS pixel. The caller clips to the image viewport.
    /// </summary>
    /// <exception cref="NotSupportedException">The image needs more than independent solid fills.</exception>
    public static IReadOnlyList<SvgFill> GetFills(SvgImage image, int width, int height, float scale)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!(scale > 0) || !float.IsFinite(scale))
        {
            throw new ArgumentOutOfRangeException(nameof(scale));
        }

        var (transform, viewport) = image.ViewportOf(width, height, scale);
        var fills = new List<SvgFill>();
        Visit(image.Root, image.RootStyle, transform, 1f);
        return fills.AsReadOnly();

        void Visit(SvgNode node, SvgStyle parent, Matrix3x2 placement, float opacity)
        {
            if (node is SvgNode.Group { Kind: SvgGroupKind.Defs or SvgGroupKind.Symbol } or SvgNode.PaintServer
                or SvgNode.ClipPath or SvgNode.Mask or SvgNode.Marker or SvgNode.Filter or SvgNode.Stop or SvgNode.FilterPrimitive)
            {
                return;
            }

            var style = node.Declared.ApplyTo(parent, node.NonScalingStroke);
            if (style.DisplayNone || style.Opacity == 0)
            {
                return;
            }

            if (node.ClipPathRef is not null || node.MaskRef is not null || node.FilterRef is not null || style.BlendMode != BlendMode.Normal)
            {
                throw new NotSupportedException("SVG clipping, masking, filters and blending require compositing.");
            }

            if (node.Transform is SvgTransform.Css { List.Is2D: false })
            {
                throw new NotSupportedException("SVG 3D transform");
            }

            // Object bounding boxes call PathFor, which writes a viewport-specific cache.
            var hasTransform = node.Transform is not SvgTransform.None || node.Translate is not null || node.Rotate is not null || node.Scale is not null;
            var local = node.TransformBox != SvgTransformBox.ViewBox && hasTransform ? CopyForBounds(node) : node;
            var matrix = SvgRenderer.LocalTransform(local, viewport, style) * placement;
            if (node is SvgNode.Shape shape)
            {
                style.Opacity *= opacity;
                if (Fill(shape, style, viewport, matrix) is { } fill)
                {
                    fills.Add(fill);
                }

                return;
            }

            if (node is not (SvgNode.OuterSvg or SvgNode.Group { Kind: SvgGroupKind.G or SvgGroupKind.Anchor or SvgGroupKind.Switch }))
            {
                throw new NotSupportedException($"Unsupported SVG element: {node.GetType().Name}");
            }

            var start = fills.Count;
            var groupOpacity = style.Opacity;
            style.Opacity = 1f;
            var firstMatchOnly = node is SvgNode.Group { Kind: SvgGroupKind.Switch };
            foreach (var child in node.Children)
            {
                if (firstMatchOnly && !child.PassesConditions)
                {
                    continue;
                }

                Visit(child, style, matrix, opacity * groupOpacity);
                if (firstMatchOnly)
                {
                    break;
                }
            }

            // Overlapping children must composite together before applying opacity.
            if (groupOpacity < 1f && fills.Count - start > 1)
            {
                throw new NotSupportedException("SVG group opacity with multiple fills requires an isolated layer.");
            }
        }
    }

    private static SvgNode CopyForBounds(SvgNode node)
    {
        var copy = node.CopyForDraw();
        if (copy is SvgNode.Shape shape && node is SvgNode.Shape source)
        {
            // Discard the path cache copied while another device may be writing it.
            shape.Geometry = source.Geometry;
        }

        foreach (var child in node.Children)
        {
            copy.AddChild(CopyForBounds(child));
        }

        return copy;
    }

    private static SvgFill? Fill(SvgNode.Shape shape, SvgStyle style, Vector2 viewport, Matrix3x2 matrix)
    {
        if (!style.Visible)
        {
            return null;
        }

        if (shape.TakesMarkers && (style.MarkerStart is not null || style.MarkerMid is not null || style.MarkerEnd is not null))
        {
            throw new NotSupportedException("SVG markers");
        }

        if (style.StrokeWidth > 0 && (style.StrokeRef is not null || style.EffectiveStroke() is not null))
        {
            throw new NotSupportedException("SVG stroke");
        }

        if (style.FillRef is not null)
        {
            throw new NotSupportedException("SVG paint server");
        }

        if (shape.Geometry is SvgGeometry.Line || style.EffectiveFill() is not { } color || shape.Geometry.Build(viewport) is not { } path)
        {
            return null;
        }

        var region = Region(shape.Geometry, path, style.FillEvenOdd, viewport);
        if (region is ClipShape.Empty)
        {
            return null;
        }

        var pixel = color.ToPixel<Rgba32>();
        return new SvgFill(region, new CssColor(pixel.R, pixel.G, pixel.B, pixel.A),
            new Matrix2D(matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.M31, matrix.M32));
    }

    internal static ClipShape Region(SvgGeometry geometry, IPath path, bool evenOdd, Vector2 viewport)
    {
        switch (geometry)
        {
            case SvgGeometry.Rect rect:
                var box = path.Bounds;
                var (rx, ry) = rect.Radii(viewport, box.Width, box.Height);
                return new ClipShape.RoundedBox(new Rect(box.X, box.Y, box.Width, box.Height),
                    new CornerRadii(rx, ry, rx, ry, rx, ry, rx, ry));
            case SvgGeometry.Circle or SvgGeometry.Ellipse:
                var bounds = path.Bounds;
                return new ClipShape.Ellipse(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2, bounds.Width / 2, bounds.Height / 2);
            default:
                return SvgRenderer.Region(path, evenOdd, Matrix3x2.Identity);
        }
    }
}
