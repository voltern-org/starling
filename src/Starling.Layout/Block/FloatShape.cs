// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Block;

/// <summary>Maps physical float geometry to the axes of its containing flow.</summary>
internal readonly record struct FloatShapeAxes(bool Vertical, bool BlockReversed, bool InlineReversed);

/// <summary>The shape used to wrap lines, in the float context's coordinates.</summary>
internal sealed partial class FloatShape
{
    private readonly Rect _clip;
    private readonly double _margin;
    private readonly Boundary[] _left;
    private readonly Boundary[] _right;

    private FloatShape(Rect clip, double margin, Rect bounds, Boundary[] left, Boundary[] right)
    {
        _clip = clip;
        _margin = margin;
        _left = left;
        _right = right;
        Top = Math.Max(clip.Y, bounds.Y - margin);
        Bottom = Math.Min(clip.Bottom, bounds.Bottom + margin);
    }

    public double Top { get; }
    public double Bottom { get; }

    public double? EdgeAt(double top, double bottom, bool left)
    {
        if (_clip.Width <= 0 || Top >= Bottom || top >= Bottom || bottom <= Top)
        {
            return null;
        }

        top = Math.Max(top, Top);
        bottom = Math.Min(bottom, Bottom);
        double min = -Extreme(_left, top, bottom, _margin, -1);
        double max = Extreme(_right, top, bottom, _margin, 1);
        if (min > _clip.Right || max < _clip.X || min > max)
        {
            return null;
        }

        return left ? Math.Min(max, _clip.Right) : Math.Max(min, _clip.X);
    }

    public static FloatShape? Create(Box.Box box, Rect marginBox, double containingInlineSize, FloatShapeAxes axes)
    {
        if (box.Style?.Get(PropertyId.ShapeOutside) is not CssShapeOutside value)
        {
            return null;
        }

        var margin = Math.Max(0, BlockLayout.ResolveLength(box.Style, PropertyId.ShapeMargin, containingInlineSize) ?? 0);
        var borderBox = box.Frame with { X = box.Margin.Left, Y = box.Margin.Top };
        var insets = value.GeometryBox switch
        {
            CssGeometryBox.BorderBox => Edges.Zero,
            CssGeometryBox.PaddingBox => box.Border,
            CssGeometryBox.ContentBox => new Edges(
                box.Border.Top + box.Padding.Top, box.Border.Right + box.Padding.Right,
                box.Border.Bottom + box.Padding.Bottom, box.Border.Left + box.Padding.Left),
            _ => new Edges(-box.Margin.Top, -box.Margin.Right, -box.Margin.Bottom, -box.Margin.Left),
        };
        var reference = Inset(borderBox, insets);

        var projection = new Projection(marginBox, axes);
        return value.Shape switch
        {
            null => Rounded(projection, margin, reference, BoxRadii(box, borderBox, insets)),
            CssCircleShape circle => Circle(projection, margin, reference, circle),
            CssEllipseShape ellipse => Ellipse(projection, margin, reference, ellipse),
            CssInsetShape inset => InsetShape(projection, margin, reference, inset),
            CssPathShape path => Path(projection, margin, reference, path),
            CssCommandShape commands => Path(projection, margin, reference, commands.ResolvePath(reference.Width, reference.Height, Resolve)),
            CssPolygonShape polygon => Polygon(projection, margin, reference, polygon),
            _ => null,
        };
    }

    private static FloatShape Circle(Projection projection, double margin, Rect reference, CssCircleShape shape)
    {
        var x = Resolve(shape.Position.X, reference.Width);
        var y = Resolve(shape.Position.Y, reference.Height);
        var radius = shape.Radius is { } length
            ? Resolve(length, double.Hypot(reference.Width, reference.Height) / Math.Sqrt(2))
            : SideDistance(Math.Abs(x), Math.Abs(reference.Width - x), Math.Abs(y), Math.Abs(reference.Height - y),
                shape.RadiusKeyword == "farthest-side");
        var (inline, block) = projection.Point(reference.X + x, reference.Y + y);
        return Oval(projection.Clip, 0, inline, block,
            Math.Max(0, radius) + margin, Math.Max(0, radius) + margin);
    }

    private static FloatShape Ellipse(Projection projection, double margin, Rect reference, CssEllipseShape shape)
    {
        var x = Resolve(shape.Position.X, reference.Width);
        var y = Resolve(shape.Position.Y, reference.Height);
        var rx = Radius(shape.RadiusX, shape.RadiusXKeyword, x, reference.Width);
        var ry = Radius(shape.RadiusY, shape.RadiusYKeyword, y, reference.Height);
        var (inline, block) = projection.Point(reference.X + x, reference.Y + y);
        var radii = projection.Size(new Size(rx, ry));
        return Oval(projection.Clip, margin, inline, block, radii.Width, radii.Height);
    }

    private static FloatShape Oval(Rect clip, double margin, double x, double y, double rx, double ry)
        => new(clip, margin, new Rect(x - rx, y - ry, 2 * rx, 2 * ry),
            [new Arc(x, y, rx, ry, y - ry, y + ry)], [new Arc(x, y, rx, ry, y - ry, y + ry)]);

    private static double SideDistance(double left, double right, double top, double bottom, bool farthest)
        => farthest ? Math.Max(Math.Max(left, right), Math.Max(top, bottom))
            : Math.Min(Math.Min(left, right), Math.Min(top, bottom));

    private static double Radius(CssLengthPercentage? value, string? keyword, double position, double size)
        => value is not null ? Math.Max(0, Resolve(value, size))
            : keyword == "farthest-side" ? Math.Max(Math.Abs(position), Math.Abs(size - position))
            : Math.Min(Math.Abs(position), Math.Abs(size - position));

    private static FloatShape InsetShape(Projection projection, double margin, Rect reference, CssInsetShape shape)
    {
        var top = Resolve(shape.Top, reference.Height);
        var right = Resolve(shape.Right, reference.Width);
        var bottom = Resolve(shape.Bottom, reference.Height);
        var left = Resolve(shape.Left, reference.Width);
        Reduce(ref left, ref right, reference.Width);
        Reduce(ref top, ref bottom, reference.Height);
        var bounds = Inset(reference, new Edges(top, right, bottom, left));

        var radii = new Size[4];
        if (shape.Radii is { Count: 4 } pairs)
        {
            for (var i = 0; i < radii.Length; i++)
            {
                radii[i] = new Size(Resolve(pairs[i].H, bounds.Width), Resolve(pairs[i].V, bounds.Height));
            }
        }

        return Rounded(projection, margin, bounds, radii);

        static void Reduce(ref double first, ref double second, double size)
        {
            var sum = first + second;
            if (sum > size)
            {
                var scale = size / sum;
                first *= scale;
                second *= scale;
            }
        }
    }

    private static FloatShape Polygon(Projection projection, double margin, Rect reference, CssPolygonShape shape)
    {
        var vertices = shape.Vertices;
        var edges = new Boundary[vertices.Count];
        var last = vertices[^1];
        var (x1, y1) = Vertex(last);
        var top = y1;
        var bottom = y1;
        for (var i = 0; i < vertices.Count; i++)
        {
            var (x2, y2) = Vertex(vertices[i]);
            edges[i] = y1 <= y2 ? new Segment(x1, y1, x2, y2) : new Segment(x2, y2, x1, y1);
            top = Math.Min(top, y2);
            bottom = Math.Max(bottom, y2);
            (x1, y1) = (x2, y2);
        }

        return new FloatShape(projection.Clip, margin, new Rect(0, top, 0, bottom - top), edges, edges);

        (double X, double Y) Vertex(CssPolygonVertex vertex) => projection.Point(
            reference.X + Resolve(vertex.X, reference.Width), reference.Y + Resolve(vertex.Y, reference.Height));
    }

    private static FloatShape Rounded(Projection projection, double margin, Rect bounds, Size[] radii)
    {
        FitRadii(radii, bounds);
        var (startX, startY) = projection.Point(bounds.X, bounds.Y);
        var (endX, endY) = projection.Point(bounds.Right, bounds.Bottom);
        bounds = new Rect(Math.Min(startX, endX), Math.Min(startY, endY),
            Math.Abs(endX - startX), Math.Abs(endY - startY));

        var corners = projection.Corners(radii);
        return new FloatShape(projection.Clip, margin, bounds,
            Side(-1, bounds.X, corners.TopLeft, corners.BottomLeft),
            Side(1, bounds.Right, corners.TopRight, corners.BottomRight));

        Boundary[] Side(int sign, double x, Size top, Size bottom)
        {
            var topCenter = bounds.Y + top.Height;
            var bottomCenter = bounds.Bottom - bottom.Height;
            return
            [
                new Arc(x - sign * top.Width, topCenter, top.Width, top.Height, bounds.Y, topCenter),
                new Segment(x, topCenter, x, bottomCenter),
                new Arc(x - sign * bottom.Width, bottomCenter, bottom.Width, bottom.Height, bottomCenter, bounds.Bottom),
            ];
        }
    }

    private static Size[] BoxRadii(Box.Box box, Rect border, Edges inset)
    {
        Size[] radii =
        [
            Corner(PropertyId.BorderTopLeftRadius), Corner(PropertyId.BorderTopRightRadius),
            Corner(PropertyId.BorderBottomRightRadius), Corner(PropertyId.BorderBottomLeftRadius),
        ];
        FitRadii(radii, border);
        radii[0] = Adjust(radii[0], inset.Left, inset.Top);
        radii[1] = Adjust(radii[1], inset.Right, inset.Top);
        radii[2] = Adjust(radii[2], inset.Right, inset.Bottom);
        radii[3] = Adjust(radii[3], inset.Left, inset.Bottom);
        return radii;

        Size Corner(PropertyId property)
        {
            var value = box.Style!.Get(property);
            return value is CssValueList { Values.Count: >= 2 } list
                ? new Size(ResolveValue(list.Values[0], border.Width), ResolveValue(list.Values[1], border.Height))
                : new Size(ResolveValue(value, border.Width), ResolveValue(value, border.Height));
        }

        static Size Adjust(Size radius, double h, double v)
            => new(AdjustAxis(radius.Width, h), AdjustAxis(radius.Height, v));

        static double AdjustAxis(double radius, double inset)
        {
            var outset = -inset;
            if (outset > radius)
            {
                var ratio = radius / outset - 1;
                return radius + outset * (1 + ratio * ratio * ratio);
            }

            return Math.Max(0, radius - inset);
        }
    }

    private static void FitRadii(Size[] radii, Rect bounds)
    {
        for (var i = 0; i < radii.Length; i++)
        {
            if (radii[i].Width <= 0 || radii[i].Height <= 0)
            {
                radii[i] = Size.Empty;
            }
        }

        var scale = 1d;
        Fit(bounds.Width, radii[0].Width + radii[1].Width);
        Fit(bounds.Width, radii[3].Width + radii[2].Width);
        Fit(bounds.Height, radii[0].Height + radii[3].Height);
        Fit(bounds.Height, radii[1].Height + radii[2].Height);
        if (scale < 1)
        {
            for (var i = 0; i < radii.Length; i++)
            {
                radii[i] = new Size(radii[i].Width * scale, radii[i].Height * scale);
            }
        }

        void Fit(double available, double total)
        {
            if (total > available)
            {
                scale = Math.Min(scale, available / total);
            }
        }
    }

    private static Rect Inset(Rect box, Edges edges)
        => new(box.X + edges.Left, box.Y + edges.Top,
            Math.Max(0, box.Width - edges.Horizontal), Math.Max(0, box.Height - edges.Vertical));

    private static double Resolve(CssLengthPercentage value, double basis)
        => value.IsPercentage ? basis * value.Percentage / 100
            : ResolveValue((CssValue?)value.Length ?? value.Calc, basis);

    private static double ResolveValue(CssValue? value, double basis) => value switch
    {
        CssLength length => BlockLayout.ToPx(length),
        CssPercentage percent => basis * percent.Value / 100,
        CssCalc calc => BlockLayout.ResolveCalcPx(calc, basis, viewport: null) ?? 0,
        _ => 0,
    };

    // Shape syntax and box edges are physical. The line query uses logical
    // coordinates with its origin at the start of the float's margin box.
    private readonly record struct Projection(Rect Clip, FloatShapeAxes Axes)
    {
        public (double X, double Y) Point(double x, double y)
        {
            var inline = Axes.Vertical ? y : x;
            var block = Axes.Vertical ? x : y;
            return (Clip.X + (Axes.InlineReversed ? Clip.Width - inline : inline),
                Clip.Y + (Axes.BlockReversed ? Clip.Height - block : block));
        }

        public Size Size(Size physical) => Axes.Vertical ? new Size(physical.Height, physical.Width) : physical;

        public (Size TopLeft, Size TopRight, Size BottomRight, Size BottomLeft) Corners(Size[] physical)
        {
            var topLeft = physical[0];
            var topRight = physical[1];
            var bottomRight = physical[2];
            var bottomLeft = physical[3];
            if (Axes.Vertical)
            {
                (topRight, bottomLeft) = (bottomLeft, topRight);
            }
            if (Axes.InlineReversed)
            {
                (topLeft, topRight, bottomLeft, bottomRight) = (topRight, topLeft, bottomRight, bottomLeft);
            }
            if (Axes.BlockReversed)
            {
                (topLeft, topRight, bottomLeft, bottomRight) = (bottomLeft, bottomRight, topLeft, topRight);
            }

            return (Size(topLeft), Size(topRight), Size(bottomRight), Size(bottomLeft));
        }
    }

    private static double Extreme(Boundary[] curves, double top, double bottom, double margin, int sign)
    {
        var extent = double.NegativeInfinity;
        foreach (var curve in curves)
        {
            var lo = Math.Max(curve.Top, top - margin);
            var hi = Math.Min(curve.Bottom, bottom + margin);
            if (lo < hi || (margin > 0 && lo == hi && lo > top - margin && hi < bottom + margin))
            {
                extent = Math.Max(extent, curve.Extent(lo, hi, top, bottom, margin, sign));
            }
        }

        return extent;
    }

    private abstract record Boundary(double Top, double Bottom)
    {
        public abstract double Extent(double lo, double hi, double top, double bottom, double margin, int sign);

        protected static double Reach(double radius, double distance)
            => radius * Math.Sqrt(Math.Max(0, 1 - distance * distance));

        protected static double Offset(double y, double top, double bottom, double margin)
            => margin == 0 ? 0 : Reach(margin, (y - Math.Clamp(y, top, bottom)) / margin);
    }

    private sealed record Segment(double X1, double Y1, double X2, double Y2) : Boundary(Y1, Y2)
    {
        public override double Extent(double lo, double hi, double top, double bottom, double margin, int sign)
        {
            if (Y1 == Y2)
            {
                return Math.Max(sign * X1, sign * X2) + Offset(Y1, top, bottom, margin);
            }

            var slope = sign * (X2 - X1) / (Y2 - Y1);
            var target = slope < 0 ? top : bottom;
            var y = Math.Clamp(target + margin * (slope / double.Hypot(1, slope)), lo, hi);
            return sign * X1 + slope * (y - Y1) + Offset(y, top, bottom, margin);
        }
    }

    private sealed record Arc(double X, double Y, double Rx, double Ry, double Y1, double Y2) : Boundary(Y1, Y2)
    {
        public override double Extent(double lo, double hi, double top, double bottom, double margin, int sign)
        {
            if (margin == 0)
            {
                return At(Math.Clamp(Y, lo, hi));
            }

            // The arc's outward extent and the margin disk's reach are concave in y.
            // Maximize their sum over the part of the arc that can reach the line band.
            for (var i = 0; i < 48 && hi - lo > 0.00001; i++)
            {
                var span = (hi - lo) / 3;
                var near = lo + span;
                var far = hi - span;
                if (near <= lo || far >= hi)
                {
                    break;
                }

                if (At(near) < At(far))
                {
                    lo = near;
                }
                else
                {
                    hi = far;
                }
            }

            return Math.Max(At(lo), At(hi));

            double At(double y)
                => sign * X + (Ry == 0 ? Rx : Reach(Rx, (y - Y) / Ry)) + Offset(y, top, bottom, margin);
        }
    }
}
