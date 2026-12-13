// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Paint;
using Starling.Paint.DisplayList;
using Starling.Paint.Svg;

namespace TextureHost;

internal static class PixelChecks
{
    internal static async Task RunAsync(Func<RenderPlan, string, ulong, CancellationToken, Task<byte[]>> capture, CancellationToken token)
    {
        var viewport = new Rect(0, 0, 31, 19);
        var reference = new Painter().CreateBitmapDevice();
        var box = new Rect(4, 3, 20, 12);
        var baseColor = new CssColor(36, 128, 201);
        var accent = new CssColor(227, 90, 12, 190);
        var ground = new FillRect(viewport, baseColor, FillRectPixelAlignment.Preserve);
        var foreground = new FillRect(box, accent, FillRectPixelAlignment.Preserve);
        var tiling = new BackgroundTiling(BackgroundTileAxis.Single(4, 20), BackgroundTileAxis.Single(3, 12));
        var ramp = new BackgroundTileImage.Gradient(new CssGradient(CssGradientKind.Linear, false,
            [new(new CssColor(0, 0, 0, 0)), new(CssColor.Black)], CssGradientLine.FromAngle(90)));
        await Compare("gradient alpha mask + filters", 2, 0, [ground,
    new PushMask(box, default, new MaskSource.Tiled(ramp, tiling), MaskModeKind.Alpha),
    new PushFilter(box, [new(FilterFunctionKind.Invert, 1), new(FilterFunctionKind.Brightness, 0.75), new(FilterFunctionKind.Opacity, 0.6)]),
    foreground, PopFilter.Instance, PopMask.Instance], token);
        await Compare("nested backdrop", 2, 0, [ground, new PushBlendGroup(box, BlendMode.Normal),
    new DrawBackdropFilter(box, default, [new(FilterFunctionKind.Invert, 1)], 0),
    new FillRect(new Rect(5, 6, 4, 6), accent, FillRectPixelAlignment.Preserve), PopBlendGroup.Instance], token);
        await Compare("blur", 4, 0, [ground, new PushFilter(box, [new(FilterFunctionKind.Blur, 1)]), foreground, PopFilter.Instance], token);
        await Compare("drop shadow", 2, 0, [ground, new PushFilter(box, [new(FilterFunctionKind.DropShadow, 2, 2, 1)]), foreground, PopFilter.Instance], token);
        await Compare("color filters", 3, 0, [ground, new PushFilter(box, [new(FilterFunctionKind.Saturate, 0.8),
    new(FilterFunctionKind.Contrast, 1.1), new(FilterFunctionKind.Sepia, 0.25), new(FilterFunctionKind.HueRotate, 45),
    new(FilterFunctionKind.Grayscale, 0.25)]), foreground, PopFilter.Instance], token);
        foreach (var mode in Enum.GetValues<BlendMode>())
        {
            await Compare(mode.ToString(), 1, 0, [ground, new PushBlendGroup(box, mode), foreground, PopBlendGroup.Instance], token);
        }

        await Compare("rounded fill", 24, 0, [new FillRoundedRect(box, CornerRadii.Uniform(4, 4, 4, 4), baseColor)], token);
        DisplayItem[] RotatedGroup(ClipShape shape) => [new PushTransform(new Matrix2D(0, 1, -1, 0, 19, -4)),
    new PushBlendGroup(box, BlendMode.Normal), new PushClipPath(shape), foreground,
    PopClipPath.Instance, PopBlendGroup.Instance, PopTransform.Instance];

        var ellipse = new ClipShape.Ellipse(14, 9, 8, 5);
        var rounded = new ClipShape.RoundedBox(ellipse.BoundingBox, new CornerRadii(8, 5, 8, 5, 8, 5, 8, 5));
        var roundedPixels = await Compare("rotated group + rounded clip", 24, 0, RotatedGroup(rounded), token);
        var ellipsePixels = await Compare("rotated group + ellipse clip", 24, 0, RotatedGroup(ellipse), token);
        Require(ellipsePixels.AsSpan().SequenceEqual(roundedPixels), "Ellipse differs from equivalent rounded clip");

        await Compare("stroke + polygon clip", 1, 0, [new PushClipPath(new ClipShape.Polygon([[(1, 1), (15, 1), (15, 17), (1, 17)]], false)),
    new StrokeRect(box, baseColor, 2), PopClipPath.Instance], token);
        var compound = new ClipShape.Intersection(new ClipShape.RoundedBox(box, default), new ClipShape.Union([
            new ClipShape.RoundedBox(new Rect(1, 2, 10, 7), default), new ClipShape.RoundedBox(new Rect(8, 6, 20, 12), default)]));
        await Compare("union within intersection", 1, 0, [new PushClipPath(compound), ground, PopClipPath.Instance], token);
        var radii = CornerRadii.Uniform(3, 4, 2, 3);
        await Compare("outer box shadow", 5, 0, [ground, new DrawBoxShadow(box, radii, 2, -1, 2, 1, accent, false)], token);
        await Compare("inset box shadow", 20, 0, [ground, new DrawBoxShadow(box, radii, -2, 1, 2, 1, accent, true)], token);
        await Compare("collapsed inset hole", 1, 0, [ground, new DrawBoxShadow(box, default, 1, 1, 0, 7, accent, true)], token);

        var perspective = TransformMatrix.Perspective(38).Multiply(TransformMatrix.Rotate(0, 1, 0, 0.55)).About(14, 9);
        var stripe = foreground with { Bounds = new Rect(9, 5, 11, 6), Color = baseColor };
        await Compare("projective plane", 2, 0, [new PushTransform(Matrix2D.Translate(2, 0)), new PushPlane(perspective, box),
    foreground, stripe, PopPlane.Instance, PopTransform.Instance], token);
        await Compare("minified plane", 2, 0, [new PushPlane(TransformMatrix.Scale(0.3, 0.3, 1).About(14, 9), box),
    foreground, stripe, PopPlane.Instance], token);
        // Negating both axes makes the divided coordinates visible if w is ignored.
        var behind = TransformMatrix.Perspective(20).Multiply(TransformMatrix.Translate(0, 0, 40)).Multiply(TransformMatrix.Scale(-1, -1, 1));
        await Compare("behind viewer", 0, 0, [ground, new PushPlane(behind, box), foreground, PopPlane.Instance], token);

        var shared = new PlaneLayer();
        var leftPiece = new PushPlane(perspective, box)
        {
            Layer = shared,
            Clip = new PlaneClip([new(4, 3, PlaneEdge.Boundary), new(12, 3, PlaneEdge.SplitPaintedFirst),
        new(16, 15, PlaneEdge.Boundary), new(4, 15, PlaneEdge.Boundary)]),
        };
        var rightPiece = leftPiece with
        {
            Clip = new PlaneClip([new(12, 3, PlaneEdge.Boundary), new(24, 3, PlaneEdge.Boundary),
        new(24, 15, PlaneEdge.Boundary), new(16, 15, PlaneEdge.SplitPaintedLater)]),
        };
        await Compare("shared split plane", 2, 0, [leftPiece, foreground, stripe, PopPlane.Instance,
    new FillRect(new Rect(6, 1, 15, 17), CssColor.Black, FillRectPixelAlignment.Preserve),
    rightPiece, foreground, stripe, PopPlane.Instance], token);
        var reunited = await Compare("translucent split seam", 1, 0, [leftPiece with { Matrix = TransformMatrix.Identity },
    foreground, PopPlane.Instance, rightPiece with { Matrix = TransformMatrix.Identity }, foreground, PopPlane.Instance], token);
        var unsplit = await Compare("unsplit control", 1, 0, [foreground], token);
        Require(reunited.AsSpan().SequenceEqual(unsplit), "Translucent split changed coverage");

        foreach (var kind in Enum.GetValues<CssGradientKind>())
        {
            var gradient = new CssGradient(kind, false, [new(baseColor), new(accent), new(baseColor)]);
            await Compare(kind.ToString(), 5, 0, [new DrawBackgroundLayer(box, default, new BackgroundTileImage.Gradient(gradient), tiling)], token);
        }

        using var raster = DecodedImage.FromBuffer(2, 2, [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 128, 255, 255, 255, 255]);
        var repeat = new BackgroundTiling(new BackgroundTileAxis(4, 2, 2, true), new BackgroundTileAxis(3, 2, 2, true));
        var tiled = new MaskSource.Tiled(new BackgroundTileImage.Raster(raster), repeat);
        await Compare("sprite + border slice", 1, 16, [new DrawImage(new Rect(0, 0, 3, 3), raster, new Rect(1, 0, 1, 1)),
    new DrawBorderImage(box, tiled.Image, 2, 2, [new BorderImageRegion(box, new Rect(0, 1, 1, 1), repeat)])], token);
        await Compare("luminance mask + shared raster", 2, 16, [new PushMask(box, default, tiled, MaskModeKind.Luminance),
    foreground, PopMask.Instance, new DrawImage(new Rect(1, 1, 2, 2), raster)], token);
        var child = new DisplayList();
        child.Add(new FillRect(new Rect(1, 1, 7, 8), baseColor, FillRectPixelAlignment.Preserve));
        using var document = new DocumentImage(RenderPlan.Create(child, new Rect(0, 0, 20, 12), 1, null, null, null), reference);
        await Compare("nested document", 0, 0, [new DrawVectorImage(box, document, box)], token);
        var vector = SvgImage.ParseText("""
    <svg viewBox="0 0 20 12"><g transform="translate(2 1)">
    <rect width="15" height="9" fill="red"/><path d="M2 2H9V7H2Z" fill="blue"/></g></svg>
    """, null, null);
        await Compare("filtered SVG", 1, 0, [ground, new PushFilter(box, [new(FilterFunctionKind.Invert, 1)]),
    new DrawVectorImage(box, vector, box), PopFilter.Instance], token);
        var text = new DrawText
        {
            Text = "OH",
            X = 2,
            BaselineY = 16,
            FontSize = 18,
            Color = baseColor,
            Font = FontSpec.Default with { Families = ["Geist Mono"] },
        };
        var ink = await Compare("solid glyphs", 48, 0, [text], token);
        var moved = text with { X = 6, BaselineY = 15 };
        await Compare("repositioned glyphs", 48, 0, [moved], token);
        await Compare("recolored clipped glyphs", 48, 0,
            [new PushClip(box, default), moved with { Color = CssColor.Black }, PopClip.Instance], token);
        // An unblurred shadow supplies the same ink without using the run cache.
        using var edited = Plan([text with { Text = "HO" }]);
        using var control = Plan([new DrawTextShadow
        {
            Text = "HO", X = text.X, BaselineY = text.BaselineY, FontSize = text.FontSize, Font = text.Font,
            OffsetX = 0, OffsetY = 0, Blur = 0, Color = baseColor,
        }]);
        var changed = await capture(edited, "changed glyphs", 0, token);
        var expectedInk = await capture(control, "shadow control", 0, token);
        Require(!ink.AsSpan().SequenceEqual(changed) && changed.AsSpan().SequenceEqual(expectedInk),
            "Edited glyphs must match the new run");
        var replay = await Compare("original glyphs after edits", 48, 0, [text], token);
        Require(ink.AsSpan().SequenceEqual(replay), "Text changed after rendering other runs");
        var glyphMask = new MaskSource.Glyphs([new(text.Text, text.X, text.BaselineY, text.FontSize, text.Font, text.Shaped)]);
        var masked = await Compare("glyph mask", 48, 0, [new PushMask(viewport, default, glyphMask, MaskModeKind.Alpha), ground, PopMask.Instance], token);
        // The mask stores coverage in RGBA8 before composition, unlike a direct fill.
        Require(ink.Contains(baseColor.R) && ink.Zip(masked).All(pair => Math.Abs(pair.First - pair.Second) <= 1),
            "Glyph mask changed or lost the ink");
        var shadowInk = await Compare("text shadow", 48, 0, [new DrawTextShadow
{
    Text = text.Text, X = text.X, BaselineY = text.BaselineY, FontSize = text.FontSize, Font = text.Font,
    OffsetX = 2, OffsetY = -1, Blur = 1.5, Color = baseColor,
}], token);
        Require(shadowInk.Min() > ink.Min() && shadowInk.Count(c => c < 255) > ink.Count(c => c < 255),
            "Blur must spread and attenuate glyph coverage");
        foreach (var style in Enum.GetValues<TextDecorationStyleKind>())
        {
            await Compare($"decoration {style}", 32, 0, [new DrawTextDecoration
    {
        X = 2, Width = 24, BaselineY = 12, FontSize = 10, Font = text.Font, Color = baseColor,
        Lines = TextDecorationLines.Underline, Style = style, Thickness = 2, UnderlineOffset = 0,
    }], token);
        }

        await Compare("styled sides", 32, 0, [new DrawBorderSides(box, default, 2, 1, 3, 2, baseColor, accent, accent, baseColor,
    BorderSideStyle.Dashed, BorderSideStyle.Solid, BorderSideStyle.Double, BorderSideStyle.Dotted)], token);

        RenderPlan Plan(DisplayItem[] items)
        {
            var list = new DisplayList();
            foreach (var item in items)
            {
                list.Add(item);
            }

            return RenderPlan.Create(list, viewport, 1, null, null, null);
        }

        async Task<byte[]> Compare(string name, int tolerance, ulong uploads, DisplayItem[] items, CancellationToken cancellationToken)
        {
            using var plan = Plan(items);
            var actual = await capture(plan, name, uploads, cancellationToken);
            using var cpu = await reference.SubmitAsync(plan, null, cancellationToken);
            var expected = cpu.View.Rgba.Span;
            var worst = 0;
            var index = 0;
            for (var i = 0; i < expected.Length; i++)
            {
                var difference = Math.Abs(expected[i] - actual[i]);
                if (difference > worst)
                {
                    worst = difference;
                    index = i;
                }
            }

            Require(worst <= tolerance, $"{name}: maximum channel difference {worst} exceeds {tolerance} at byte {index}: CPU {expected[index]}, GPU {actual[index]}");
            Console.WriteLine($"PASS: {name}, max channel difference {worst}, expected source bytes/replay {uploads}");
            return actual;
        }

        static void Require(bool condition, string failure)
        {
            if (!condition)
            {
                throw new InvalidOperationException(failure);
            }
        }
    }
}
