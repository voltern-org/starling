// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint.DisplayList;

namespace Starling.Rendering.Vello;

internal sealed partial class CpuScene
{
    private int PushShape(ClipShape shape)
    {
        if (shape is ClipShape.Intersection intersection)
        {
            return PushShape(intersection.First) + PushShape(intersection.Second);
        }

        Shape(Clip, shape);
        return 1;
    }

    private void Paint(ClipShape shape, CssColor color)
    {
        SetColor(color);
        Shape(Fill, shape);
    }

    private void Shape(double operation, ClipShape shape)
    {
        _commands.AddRange([operation, shape is ClipShape.Polygon { EvenOdd: true } ? 1 : 0]);
        var start = _commands.Count;
        _commands.Add(0);
        switch (shape)
        {
            case ClipShape.Empty:
                break;
            case ClipShape.RoundedBox box:
                Box(box.Bounds, box.Radii);
                break;
            case ClipShape.Ellipse ellipse:
                var x = ellipse.RadiusX;
                var y = ellipse.RadiusY;
                Box(ellipse.BoundingBox, new CornerRadii(x, y, x, y, x, y, x, y));
                break;
            case ClipShape.Polygon polygon:
                foreach (var contour in polygon.Contours)
                {
                    if (contour.Count < 3)
                    {
                        continue;
                    }

                    for (var i = 0; i < contour.Count; i++)
                    {
                        var point = contour[i];
                        _commands.Add(i == 0 ? 0 : 1);
                        _commands.Add(point.X);
                        _commands.Add(point.Y);
                    }

                    _commands.Add(4);
                }

                break;
            default:
                throw new NotSupportedException($"Vello CPU path: {shape.GetType().Name}");
        }

        _commands[start] = _commands.Count - start - 1;
    }

    private void StrokeBox(Rect bounds, CornerRadii radii, CssColor color, double width)
    {
        SetColor(color);
        _commands.AddRange([Stroke, width, 0]);
        var start = _commands.Count;
        _commands.Add(0);
        Box(bounds, radii);
        _commands[start] = _commands.Count - start - 1;
    }

    private void Box(Rect b, CornerRadii r)
    {
        if (b.Width <= 0 || b.Height <= 0)
        {
            return;
        }

        if (r.IsZero)
        {
            _commands.AddRange([0, b.X, b.Y, 1, b.Right, b.Y, 1, b.Right, b.Bottom, 1, b.X, b.Bottom, 4]);
            return;
        }

        // Complement of the cubic quarter-circle tangent coefficient 4/3 tan(pi/8).
        const double k = 0.4477152501692066;
        _commands.AddRange([
            0, b.X + r.TopLeftX, b.Y,
            1, b.Right - r.TopRightX, b.Y,
            3, b.Right - k * r.TopRightX, b.Y, b.Right, b.Y + k * r.TopRightY, b.Right, b.Y + r.TopRightY,
            1, b.Right, b.Bottom - r.BottomRightY,
            3, b.Right, b.Bottom - k * r.BottomRightY, b.Right - k * r.BottomRightX, b.Bottom, b.Right - r.BottomRightX, b.Bottom,
            1, b.X + r.BottomLeftX, b.Bottom,
            3, b.X + k * r.BottomLeftX, b.Bottom, b.X, b.Bottom - k * r.BottomLeftY, b.X, b.Bottom - r.BottomLeftY,
            1, b.X, b.Y + r.TopLeftY,
            3, b.X, b.Y + k * r.TopLeftY, b.X + k * r.TopLeftX, b.Y, b.X + r.TopLeftX, b.Y, 4]);
    }

    private void Shadow(ClipShape shape, CssColor color, double blur)
    {
        if (blur > 0)
        {
            _commands.AddRange([Blur, blur / 2]);
        }

        Paint(shape, color);
        if (blur > 0)
        {
            _commands.Add(EndLayer);
        }
    }

    private void BoxShadow(DrawBoxShadow shadow)
    {
        var b = shadow.Bounds;
        var r = shadow.Radii;
        var spread = shadow.Inset ? -shadow.Spread : shadow.Spread;
        var cast = new Rect(b.X + shadow.OffsetX - spread, b.Y + shadow.OffsetY - spread,
            b.Width + spread * 2, b.Height + spread * 2);
        var pad = Math.Abs(spread) + Math.Abs(shadow.OffsetX) + Math.Abs(shadow.OffsetY) + shadow.Blur * 2 + 1;
        var outer = new Rect(b.X - pad, b.Y - pad, b.Width + pad * 2, b.Height + pad * 2);
        double Radius(double radius) => radius == 0 ? 0 : Math.Max(0, radius + spread);
        var radii = new CornerRadii(Radius(r.TopLeftX), Radius(r.TopLeftY), Radius(r.TopRightX), Radius(r.TopRightY),
            Radius(r.BottomRightX), Radius(r.BottomRightY), Radius(r.BottomLeftX), Radius(r.BottomLeftY));

        if (shadow.Inset)
        {
            Shape(Clip, new ClipShape.RoundedBox(b, r));
            if (shadow.Blur > 0)
            {
                _commands.AddRange([Blur, shadow.Blur / 2]);
            }

            SetColor(shadow.Color);
            Ring(Fill, cast, radii);
            if (shadow.Blur > 0)
            {
                _commands.Add(EndLayer);
            }
        }
        else
        {
            Ring(Clip, b, r);
            Shadow(new ClipShape.RoundedBox(cast, radii), shadow.Color, shadow.Blur);
        }

        _commands.Add(EndClip);

        void Ring(double operation, Rect hole, CornerRadii corners)
        {
            _commands.AddRange([operation, 1, 0]);
            var start = _commands.Count;
            Box(outer, default);
            Box(hole, corners);
            _commands[start - 1] = _commands.Count - start;
        }
    }
}
