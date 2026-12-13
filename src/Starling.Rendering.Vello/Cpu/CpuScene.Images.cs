// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint;
using Starling.Paint.DisplayList;
using Starling.Paint.Svg;

namespace Starling.Rendering.Vello;

internal sealed partial class CpuScene
{
    private void Raster(DecodedImage source, Rect area, Rect crop, Rect tile, bool repeatX, bool repeatY)
    {
        if (area.Width <= 0 || area.Height <= 0 || crop.Width <= 0 || crop.Height <= 0)
        {
            return;
        }

        if (source.Width > ushort.MaxValue || source.Height > ushort.MaxValue || crop.X < 0 || crop.Y < 0
            || crop.Right > source.Width || crop.Bottom > source.Height)
        {
            throw new NotSupportedException("Vello CPU image dimensions or source rectangle out of range.");
        }

        var sx = tile.Width / crop.Width;
        var sy = tile.Height / crop.Height;
        _commands.AddRange([Image, source.Width, source.Height, images.Position, repeatX ? 1 : 0, repeatY ? 1 : 0,
            sx, 0, 0, sy, tile.X - crop.X * sx, tile.Y - crop.Y * sy, area.X, area.Y, area.Right, area.Bottom]);
        images.Write(source.Pixels.Span);
    }

    private void Vector(DrawVectorImage vector, Matrix2D matrix, float scale)
    {
        var rect = vector.ImageRect;
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        Shape(Clip, new ClipShape.RoundedBox(Intersect(vector.Bounds, rect), default));
        var origin = matrix.Multiply(Matrix2D.Translate(rect.X, rect.Y));
        switch (vector.Image)
        {
            case SvgImage svg:
                var width = checked((int)Math.Ceiling(rect.Width * scale));
                var height = checked((int)Math.Ceiling(rect.Height * scale));
                var placement = origin.Multiply(Matrix2D.Scale(rect.Width / width, rect.Height / height));
                foreach (var fill in SvgGeometrySource.GetFills(svg, width, height, scale))
                {
                    SetTransform(placement.Multiply(fill.Transform));
                    Paint(fill.Shape, fill.Color);
                }

                break;
            case DocumentImage document:
                var viewport = document.Plan.Viewport;
                Paint(new ClipShape.RoundedBox(rect, default), new CssColor(255, 255, 255));
                Replay(document.Plan, origin.Multiply(Matrix2D.Scale(rect.Width / viewport.Width, rect.Height / viewport.Height)));
                break;
            default:
                throw new NotSupportedException($"Vello CPU vector image: {vector.Image.GetType().Name}");
        }

        SetTransform(matrix);
        _commands.Add(EndClip);
    }

    private static Rect Intersect(Rect a, Rect b)
    {
        var x = Math.Max(a.X, b.X);
        var y = Math.Max(a.Y, b.Y);
        return new Rect(x, y, Math.Max(0, Math.Min(a.Right, b.Right) - x), Math.Max(0, Math.Min(a.Bottom, b.Bottom) - y));
    }

    private void Background(DrawBackgroundLayer background, Matrix2D matrix, float scale)
    {
        var area = background.PaintingArea;
        var (x, y) = background.Tiling;
        var tile = new Rect(x.Origin, y.Origin, x.Size, y.Size);
        var repeatX = x.Repeats && (tile.X > area.X || tile.Right < area.Right);
        var repeatY = y.Repeats && (tile.Y > area.Y || tile.Bottom < area.Bottom);
        Shape(Clip, new ClipShape.RoundedBox(area, background.Radii));
        switch (background.Image)
        {
            case BackgroundTileImage.Raster raster when (!repeatX || x.Step == x.Size) && (!repeatY || y.Step == y.Size):
                var visible = Intersect(area, new Rect(repeatX ? area.X : tile.X, repeatY ? area.Y : tile.Y,
                    repeatX ? area.Width : tile.Width, repeatY ? area.Height : tile.Height));
                Raster(raster.Source, visible, new Rect(0, 0, raster.Source.Width, raster.Source.Height), tile, repeatX, repeatY);
                break;
            case BackgroundTileImage.Vector vector when !repeatX && !repeatY:
                Vector(new DrawVectorImage(tile, vector.Source, tile), matrix, scale);
                break;
            case BackgroundTileImage.Gradient gradient when !repeatX && !repeatY:
                Gradient(gradient.Value, tile);
                Shape(Fill, new ClipShape.RoundedBox(tile, default));
                break;
            default:
                throw new NotSupportedException("Vello CPU supports only continuous raster repeats.");
        }

        _commands.Add(EndClip);
    }

    private void Gradient(CssGradient gradient, Rect tile)
    {
        if (gradient.Kind != CssGradientKind.Linear || gradient.Repeating || gradient.Stops.Count < 2
            || gradient.Interpolation is { ColorSpace: not GradientColorSpace.Srgb })
        {
            throw new NotSupportedException("Vello CPU requires a non-repeating sRGB linear gradient.");
        }

        var angle = (gradient.Line?.ToDegrees(tile.Width, tile.Height) ?? 180) * Math.PI / 180;
        var (dx, cos) = Math.SinCos(angle);
        var dy = -cos;
        var length = Math.Abs(dx * tile.Width) + Math.Abs(dy * tile.Height);
        var x = tile.X + (tile.Width - length * dx) / 2;
        var y = tile.Y + (tile.Height - length * dy) / 2;
        var stops = gradient.Stops;
        _commands.AddRange([LinearGradient, x, y, x + length * dx, y + length * dy, stops.Count]);

        // Distribute omitted positions between adjacent explicit stops (CSS Images 3 §3.4.3).
        var previous = -1;
        double offset = 0;
        for (var i = 0; i < stops.Count; i++)
        {
            if (stops[i].IsHint)
            {
                throw new NotSupportedException("Vello CPU gradient transition hint.");
            }

            if (stops[i].Position is null && i != 0 && i != stops.Count - 1)
            {
                continue;
            }

            var end = stops[i].Position?.ResolveFraction(length) ?? (i == 0 ? 0 : 1);
            if (end is < 0 or > 1)
            {
                throw new NotSupportedException("Vello CPU gradient stop outside the gradient line.");
            }

            end = Math.Max(offset, end);
            for (var j = previous + 1; j <= i; j++)
            {
                var color = stops[j].Color;
                var position = offset + (end - offset) * (j - previous) / (i - previous);
                _commands.AddRange([position, color.R, color.G, color.B, color.A]);
            }

            previous = i;
            offset = end;
        }
    }
}
