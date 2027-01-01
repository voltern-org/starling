// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Values;
using Starling.Layout;
using Starling.Paint;
using Starling.Paint.DisplayList;

namespace Starling.Rendering.Vello;

internal sealed partial class CpuScene(MemoryStream images, CancellationToken cancellationToken)
{
    // Shared with Scene::replay. Path lengths count doubles, image offsets count bytes.
    private const double Transform = 0, Solid = 1, Fill = 2, Clip = 3, Stroke = 4, EndClip = 5,
        Opacity = 6, EndLayer = 7, Image = 8, LinearGradient = 9, Blend = 10, Blur = 11;

    private readonly List<double> _commands = [];

    internal double[] Encode(RenderPlan plan)
    {
        Replay(plan, Matrix2D.Scale(plan.Scale, plan.Scale));
        return _commands.ToArray();
    }

    private void Replay(RenderPlan plan, Matrix2D placement)
    {
        var matrix = placement.Multiply(Matrix2D.Translate(-plan.Viewport.X, -plan.Viewport.Y));
        var transforms = new Stack<Matrix2D>();
        var clips = new Stack<int>();
        var filters = new Stack<int>();
        SetTransform(matrix);
        foreach (var item in plan.List.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (item)
            {
                case PushTransform transform:
                    transforms.Push(matrix);
                    matrix = matrix.Multiply(transform.Matrix);
                    SetTransform(matrix);
                    break;
                case PopTransform:
                    matrix = transforms.Pop();
                    SetTransform(matrix);
                    break;
                case PushClip clip:
                    clips.Push(PushShape(new ClipShape.RoundedBox(clip.Bounds, clip.Radii)));
                    break;
                case PushClipPath clip:
                    clips.Push(PushShape(clip.Shape));
                    break;
                case PopClip or PopClipPath:
                    for (var remaining = clips.Pop(); remaining > 0; remaining--)
                    {
                        _commands.Add(EndClip);
                    }

                    break;
                case PushBlendGroup { Mode: >= BlendMode.Normal and <= BlendMode.Luminosity } group:
                    _commands.AddRange([Blend, (int)group.Mode]);
                    break;
                case PopBlendGroup:
                    _commands.Add(EndLayer);
                    break;
                case PushFilter effect:
                    filters.Push(effect.Filters.Count);
                    for (var i = effect.Filters.Count - 1; i >= 0; i--)
                    {
                        var filter = effect.Filters[i];
                        var operation = filter.Kind switch
                        {
                            FilterFunctionKind.Opacity => Opacity,
                            FilterFunctionKind.Blur => Blur,
                            _ => throw new NotSupportedException($"Vello CPU filter: {filter.Kind}"),
                        };
                        _commands.AddRange([operation, filter.Amount]);
                    }

                    break;
                case PopFilter:
                    for (var remaining = filters.Pop(); remaining > 0; remaining--)
                    {
                        _commands.Add(EndLayer);
                    }

                    break;
                case FillRect fill:
                    var bounds = fill.PixelAlignment == FillRectPixelAlignment.SnapToDevicePixels
                        ? Snap(fill.Bounds, matrix, fill.SnapTableCells) : fill.Bounds;
                    Paint(new ClipShape.RoundedBox(bounds, default), fill.Color);
                    break;
                case FillRoundedRect fill:
                    Paint(new ClipShape.RoundedBox(fill.Bounds, fill.Radii), fill.Color);
                    break;
                case StrokeRect stroke:
                    StrokeBox(stroke.Bounds, default, stroke.Color, stroke.Width);
                    break;
                case StrokeRoundedRect stroke:
                    StrokeBox(stroke.Bounds, stroke.Radii, stroke.Color, stroke.Width);
                    break;
                case StrokeSegments segments:
                    SetColor(segments.Color);
                    _commands.AddRange([Stroke, segments.Width, 1, 9, 0, segments.X0, segments.Y0,
                        1, segments.X1, segments.Y1, 1, segments.X2, segments.Y2]);
                    break;
                case DrawBorderSides border:
                    Decorations(DecorationGeometrySource.GetFills(border));
                    break;
                case DrawTextDecoration decoration:
                    Decorations(DecorationGeometrySource.GetFills(decoration, plan.WebFonts));
                    break;
                case DrawText text:
                    Paint(TextGeometrySource.GetOutline(text, plan.WebFonts), text.Color);
                    break;
                case DrawTextShadow shadow:
                    var run = new DrawText
                    {
                        Text = shadow.Text, Font = shadow.Font, FontSize = shadow.FontSize, Color = shadow.Color,
                        Shaped = shadow.Shaped, X = shadow.X + shadow.OffsetX, BaselineY = shadow.BaselineY + shadow.OffsetY,
                    };
                    Shadow(TextGeometrySource.GetOutline(run, plan.WebFonts), shadow.Color, shadow.Blur);
                    break;
                case DrawBoxShadow shadow:
                    BoxShadow(shadow);
                    break;
                case DrawImage image:
                    var source = image.SourceRect ?? new Rect(0, 0, image.Source.Width, image.Source.Height);
                    Raster(image.Source, image.Bounds, source, image.Bounds, false, false);
                    break;
                case DrawVectorImage vector:
                    Vector(vector, matrix, plan.Scale);
                    break;
                case DrawBackgroundLayer background:
                    Background(background, matrix, plan.Scale);
                    break;
                default:
                    throw new NotSupportedException($"Vello CPU operation: {item.GetType().Name}");
            }
        }
    }

    private void SetTransform(Matrix2D matrix) => _commands.AddRange([Transform, matrix.A, matrix.B,
        matrix.C, matrix.D, matrix.E, matrix.F]);

    private void SetColor(CssColor color) => _commands.AddRange([Solid, color.R, color.G, color.B, color.A]);

    private void Decorations(IReadOnlyList<DecorationFill> fills)
    {
        foreach (var fill in fills)
        {
            Paint(fill.Shape, fill.Color);
        }
    }

    private static Rect Snap(Rect bounds, Matrix2D matrix, bool snapTableCells)
    {
        if (matrix.B != 0 || matrix.C != 0 || matrix.A == 0 || matrix.D == 0)
        {
            return bounds;
        }

        double Snap(double value)
            => snapTableCells
                ? Math.Round(Math.Floor((value * 4d) + 0.5d) / 4d, MidpointRounding.AwayFromZero)
                : Math.Round(value);
        var x = Snap(bounds.X * matrix.A + matrix.E);
        var y = Snap(bounds.Y * matrix.D + matrix.F);
        return new Rect((x - matrix.E) / matrix.A, (y - matrix.F) / matrix.D,
            (Snap(bounds.Right * matrix.A + matrix.E) - x) / matrix.A,
            (Snap(bounds.Bottom * matrix.D + matrix.F) - y) / matrix.D);
    }
}
