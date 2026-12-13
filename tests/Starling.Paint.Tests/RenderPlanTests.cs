// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;
using Starling.Paint.Svg;

namespace Starling.Paint.Tests;

[TestClass]
public sealed class RenderPlanTests
{
    private static readonly Rect Box = new(0, 0, 10, 10);
    private static readonly CssColor Red = new(255, 0, 0);
    private static readonly FillRect Fill = new(Box, Red, FillRectPixelAlignment.Preserve);

    [TestMethod]
    public async Task Text_can_finish_after_the_document_releases_its_fonts()
    {
        using var fonts = new FontFaceRegistry();
        var text = new DrawText { Text = "X", X = 0, BaselineY = 9, FontSize = 10, Color = Red, Font = FontSpec.Default };
        using var plan = RenderPlan.Create(Items(text), Box, 1, fonts, null, null);
        fonts.Dispose();

        using var frame = await new Painter().CreateBitmapDevice().SubmitAsync(plan, null, CancellationToken.None);
        Assert.IsTrue(frame.View.Rgba.Span.ContainsAnyExcept((byte)255));
    }

    [TestMethod]
    public void Snapshot_preserves_clip_coordinates_and_expands_filtered_content_before_composition()
    {
        var filters = new[] { new FilterFunction(FilterFunctionKind.Blur, 2) };
        var list = Items(new PushTransform(Matrix2D.Translate(10, 20)), new PushClip(Box),
            new PushTransform(Matrix2D.Scale(2, 2)), new PushFilter(Box, filters),
            new PushTransform(Matrix2D.Translate(5, 0)), Fill, PopTransform.Instance, PopFilter.Instance,
            PopTransform.Instance, PopClip.Instance, PopTransform.Instance, Fill);
        var originalCount = list.Items.Count;
        var version = ImageVersion.Create();
        using var plan = RenderPlan.Create(list, new Rect(1, 2, 20.5, 30.2), 2, null, Box, version);
        filters[0] = default;
        list.Add(Fill);

        Assert.AreEqual(originalCount, plan.List.Items.Count);
        Assert.Throws<InvalidOperationException>(() => plan.List.Add(Fill));
        Assert.AreEqual(new ImageExtent(41, 61), plan.Extent);
        Assert.AreEqual(version, plan.DamageBase);
        Assert.AreEqual(Box, plan.Damage);
        var effect = plan.Passes.Single(p => p.Item is PushFilter);
        Assert.AreEqual(2d, ((PushFilter)effect.Item!).Filters.Single().Amount);
        Assert.AreEqual(Matrix2D.Translate(10, 20), effect.Clip!.Transform);
        Assert.AreEqual(new Rect(-6, 4, 62, 52), effect.Bounds);
        Assert.IsNull(plan.Passes[^1].Clip);
        Assert.AreEqual(Box, plan.Passes[^1].Bounds);
        Assert.AreEqual(effect.Writes, plan.Passes[^1].Reads.Single());
    }

    [TestMethod]
    public void Backdrop_reads_only_prior_versions_through_own_groups_and_normal_isolation()
    {
        var list = Items(Fill, new PushBlendGroup(Box, BlendMode.Normal), Fill,
            new PushFilter(Box, [new FilterFunction(FilterFunctionKind.Opacity, .5)]),
            new DrawBackdropFilter(Box, default, [new FilterFunction(FilterFunctionKind.Invert, 1)], 1),
            PopFilter.Instance, PopBlendGroup.Instance, Fill);
        using var plan = RenderPlan.Create(list, Box, 1, null, Box, ImageVersion.Create());
        Assert.IsNull(plan.Damage);
        Assert.IsNull(plan.DamageBase);
        var backdrop = plan.Passes.Single(p => p.Item is DrawBackdropFilter);
        var fills = plan.Passes.Where(p => p.Item is FillRect).ToArray();
        Assert.AreEqual(3, backdrop.Reads.Length);
        Assert.AreEqual(fills[1].Writes, backdrop.Reads[1]);
        Assert.AreEqual(fills[0].Writes, backdrop.Reads[2]);
        Assert.Throws<NotSupportedException>(() => plan.Preflight(static p => p.Item is not DrawBackdropFilter));
        AssertOrdered(plan);
    }

    [TestMethod]
    public void Plane_pieces_sample_one_layer_in_paint_order()
    {
        var plane = new PushPlane(TransformMatrix.Translate(5, 10, 1), Box) { Layer = new PlaneLayer() };
        var left = new PlaneClip([new(0, 0, PlaneEdge.Boundary), new(5, 0, PlaneEdge.SplitPaintedFirst),
            new(5, 10, PlaneEdge.Boundary), new(0, 10, PlaneEdge.Boundary)]);
        var right = new PlaneClip([new(5, 0, PlaneEdge.Boundary), new(10, 0, PlaneEdge.Boundary),
            new(10, 10, PlaneEdge.Boundary), new(5, 10, PlaneEdge.SplitPaintedLater)]);
        var list = Items(plane with { Clip = left }, Fill, PopPlane.Instance, Fill,
            plane with { Clip = right }, Fill, PopPlane.Instance);
        using var plan = RenderPlan.Create(list, Box, 1, null, Box, ImageVersion.Create());
        Assert.IsNull(plan.DamageBase);
        var pieces = plan.Passes.Where(p => p.Item is PushPlane).ToArray();
        Assert.AreEqual(2, pieces.Length);
        Assert.AreEqual(pieces[0].Reads[1], pieces[1].Reads[1]);
        Assert.AreEqual(new Rect(5, 10, 5, 10), pieces[0].Bounds);
        Assert.AreEqual(new Rect(10, 10, 5, 10), pieces[1].Bounds);
        Assert.AreEqual(2, plan.Passes.Count(p => p.Item is FillRect));
        AssertOrdered(plan);
    }

    [TestMethod]
    public void Raster_draw_tile_border_and_mask_share_a_pinned_input()
    {
        using var source = DecodedImage.CreatePooled(1, 1, static pixels => pixels.Fill(42));
        var tile = new BackgroundTileImage.Raster(source);
        var axis = BackgroundTileAxis.Single(0, 1);
        var tiling = new BackgroundTiling(axis, axis);
        var list = Items(new PushMask(Box, default, new MaskSource.Tiled(tile, tiling), MaskModeKind.Alpha),
            new DrawImage(Box, source), new DrawBackgroundLayer(Box, default, tile, tiling),
            new DrawBorderImage(Box, tile, 1, 1, []), PopMask.Instance);
        using var plan = RenderPlan.Create(list, Box, 1, null, Box, null);
        source.Dispose();
        Assert.IsNull(plan.Damage);
        Assert.AreEqual(source.Version, plan.Inputs.Keys.Single());
        Assert.AreEqual(4, plan.Passes.Count(p => p.Reads.Contains(source.Version)));
        Assert.AreEqual((byte)42, ((DecodedImage)plan.Inputs[source.Version]).Pixels.Span[0]);
        using var reader = plan.List.Items.OfType<DrawImage>().Single().Source.BorrowPixels();
        AssertOrdered(plan);
        plan.Dispose();
        Assert.AreEqual((byte)42, reader.Pixels.Span[0]);
        Assert.Throws<ObjectDisposedException>(() => plan.Preflight(static _ => true));
    }

    [TestMethod]
    public async Task Inline_svg_plans_draw_their_own_geometry_and_cross_root_paint()
    {
        var document = HtmlParser.Parse("""
            <svg width="0" height="0"><defs><linearGradient id="paint"><stop id="stop" stop-color="red"/></linearGradient></defs></svg>
            <svg id="image" width="10" height="10"><rect id="shape" width="10" height="10" fill="url(#paint)"/></svg>
            """);
        var scene = InlineSvgScene.For(document);
        var styles = new StyleEngine(new());
        var root = document.GetElementById("image")!;
        var budget = new PixelBudget(800);
        var image = scene.Sync(root, styles.Compute, budget);
        var tile = new BackgroundTileImage.Vector(image);
        var axis = BackgroundTileAxis.Single(0, 10);
        var tiling = new BackgroundTiling(axis, axis);
        var list = Items(new PushMask(Box, default, new MaskSource.Tiled(tile, tiling), MaskModeKind.Alpha),
            new DrawVectorImage(Box, image, Box), new DrawBackgroundLayer(Box, default, tile, tiling),
            new DrawBorderImage(Box, tile, 10, 10, []), PopMask.Instance);
        using var before = RenderPlan.Create(list, Box, 1, null, null, null);
        document.GetElementById("stop")!.SetAttribute("stop-color", "blue");
        document.GetElementById("shape")!.SetAttribute("width", "5");
        scene.Sync(root, styles.Compute, budget);
        using var after = RenderPlan.Create(list, Box, 1, null, null, null);
        Assert.AreEqual(0L, budget.UsedBytes);

        var device = new Painter().CreateBitmapDevice();
        using var oldFrame = await device.SubmitAsync(before, null, CancellationToken.None);
        using var newFrame = await device.SubmitAsync(after, null, CancellationToken.None);
        Assert.IsTrue(oldFrame.View.Rgba.Span.Slice(4, 4).SequenceEqual<byte>([255, 0, 0, 255]));
        Assert.IsTrue(oldFrame.View.Rgba.Span.Slice(32, 4).SequenceEqual<byte>([255, 0, 0, 255]));
        Assert.IsTrue(newFrame.View.Rgba.Span.Slice(4, 4).SequenceEqual<byte>([0, 0, 255, 255]));
        Assert.IsTrue(newFrame.View.Rgba.Span.Slice(32, 4).SequenceEqual<byte>([255, 255, 255, 255]));
        Assert.AreNotEqual(before.Inputs.Keys.Single(), after.Inputs.Keys.Single());
        Assert.AreEqual(800L, budget.UsedBytes);
        before.Dispose();
        Assert.AreEqual(400L, budget.UsedBytes);
        using var repeated = RenderPlan.Create(list, Box, 1, null, null, null);
        using var repeatedFrame = await device.SubmitAsync(repeated, null, CancellationToken.None);
        Assert.AreEqual(after.Inputs.Keys.Single(), repeated.Inputs.Keys.Single());
        Assert.AreEqual(400L, budget.UsedBytes);
    }

    [TestMethod]
    public void Parent_pins_child_output_and_checks_child_capabilities_before_submission()
    {
        var child = RenderPlan.Create(Items(Fill), Box, 1, null, null, null);
        using var document = new DocumentImage(child, new Painter().CreateBitmapDevice());
        var draw = new DrawVectorImage(Box, document, Box);
        using var parent = RenderPlan.Create(Items(draw, draw), Box, 1, null, null, null);
        document.Dispose();
        Assert.AreEqual(child.Passes[^1].Writes, parent.Inputs.Keys.Single());
        Assert.AreEqual(child.Passes[^1].Writes, parent.Passes[^1].Reads[1]);
        Assert.Throws<NotSupportedException>(() => parent.Preflight(static pass => pass.Item is not FillRect));
        parent.Preflight(static _ => true);
        parent.Dispose();
        Assert.Throws<ObjectDisposedException>(() => child.Preflight(static _ => true));
    }

    [TestMethod]
    public void Every_display_item_and_effect_can_be_planned()
    {
        var svg = SvgImage.ParseText("<svg xmlns='http://www.w3.org/2000/svg' width='10' height='10'/>", null, null);
        using var image = DecodedImage.FromBuffer(1, 1, [0, 0, 0, 0]);
        var functions = Enum.GetValues<FilterFunctionKind>().Select(kind => new FilterFunction(kind, 1)).ToArray();
        var tile = new BackgroundTileImage.Vector(svg);
        var axis = BackgroundTileAxis.Single(0, 1);
        var list = Items(new PushClip(Box), new PushClipPath(new ClipShape.Ellipse(5, 5, 5, 5)),
            new PushTransform(Matrix2D.Identity), new PushPlane(TransformMatrix.Identity, Box),
            new PushFilter(Box, functions), new DrawBackdropFilter(Box, default, functions, 1),
            Fill, new StrokeRect(Box, Red, 1), new StrokeSegments(0, 0, 1, 1, 2, 2, Red, 1),
            new FillRoundedRect(Box, default, Red), new StrokeRoundedRect(Box, default, Red, 1),
            new DrawBoxShadow(Box, default, 1, 1, 1, 1, Red, false),
            new DrawBorderSides(Box, default, 1, 1, 1, 1, Red, Red, Red, Red, default, default, default, default),
            new DrawImage(Box, image), new DrawVectorImage(Box, svg, Box),
            new DrawBackgroundLayer(Box, default, tile, new BackgroundTiling(axis, axis)),
            new DrawBorderImage(Box, tile, 1, 1, []),
            new DrawText { Text = "x", X = 0, BaselineY = 5, FontSize = 5, Color = Red, Font = FontSpec.Default },
            new DrawTextShadow
            {
                Text = "x",
                X = 0,
                BaselineY = 5,
                FontSize = 5,
                Color = Red,
                Font = FontSpec.Default,
                OffsetX = 1,
                OffsetY = 1,
                Blur = 1
            },
            new DrawTextDecoration
            {
                X = 0,
                Width = 5,
                BaselineY = 5,
                FontSize = 5,
                Color = Red,
                Font = FontSpec.Default,
                Lines = TextDecorationLines.Underline,
                Style = TextDecorationStyleKind.Solid,
                Thickness = 1,
                UnderlineOffset = 1
            },
            PopFilter.Instance, PopPlane.Instance, PopTransform.Instance, PopClipPath.Instance, PopClip.Instance);
        foreach (var mode in Enum.GetValues<BlendMode>())
        {
            list.Add(new PushBlendGroup(Box, mode));
            list.Add(PopBlendGroup.Instance);
        }

        foreach (var mode in Enum.GetValues<MaskModeKind>())
        {
            list.Add(new PushMask(Box, default, new MaskSource.Glyphs([]), mode));
            list.Add(PopMask.Instance);
        }

        using var plan = RenderPlan.Create(list, Box, 1, null, null, null);
        var all = typeof(DisplayItem).Assembly.GetTypes().Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(DisplayItem)));
        CollectionAssert.AreEquivalent(all.ToArray(), plan.List.Items.Select(i => i.GetType()).Distinct().ToArray());
        Assert.AreEqual(2, plan.Inputs.Count);
        AssertOrdered(plan);
    }

    [TestMethod]
    public void Planning_rejects_unknown_items_effects_and_invalid_scopes()
    {
        Assert.Throws<NotSupportedException>(() => RenderPlan.Create(Items(new Unsupported()), Box, 1, null, null, null));
        Assert.Throws<NotSupportedException>(() => RenderPlan.Create(Items(new PushFilter(Box,
            [new FilterFunction((FilterFunctionKind)999, 1)]), PopFilter.Instance), Box, 1, null, null, null));
        Assert.Throws<ArgumentException>(() => RenderPlan.Create(Items(new PushClip(Box), PopPlane.Instance), Box, 1, null, null, null));
        Assert.Throws<ArgumentException>(() => RenderPlan.Create(Items(new PushClip(Box)), Box, 1, null, null, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => RenderPlan.Create(Items(Fill), Box, float.NaN, null, null, null));
    }

    private sealed record Unsupported : DisplayItem;

    private static DisplayList.DisplayList Items(params DisplayItem[] items)
    {
        var list = new DisplayList.DisplayList();
        foreach (var item in items)
        {
            list.Add(item);
        }

        return list;
    }

    private static void AssertOrdered(RenderPlan plan)
    {
        var known = plan.Inputs.Keys.ToHashSet();
        foreach (var pass in plan.Passes)
        {
            Assert.IsTrue(pass.Reads.All(known.Contains));
            Assert.IsTrue(known.Add(pass.Writes));
        }
    }
}
