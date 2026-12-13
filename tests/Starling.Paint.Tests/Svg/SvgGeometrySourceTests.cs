// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.Values;
using Starling.Html;
using Starling.Layout;
using Starling.Paint.DisplayList;
using Starling.Paint.Svg;
using Starling.Spec;

namespace Starling.Paint.Tests.Svg;

[TestClass]
public sealed class SvgGeometrySourceTests
{
    [Spec("svg2", "https://www.w3.org/TR/SVG2/coords.html#ComputingAViewportsTransform")]
    [SpecFact]
    public void Inline_shapes_keep_paint_order_and_map_to_device_pixels_without_rasterizing()
    {
        var document = HtmlParser.Parse("""
            <svg id="image" viewBox="0 0 20 10">
              <defs><linearGradient id="unused"/></defs>
              <g fill="red" transform="translate(3 1)">
                <rect width="50%" height="6" rx="2"/>
                <circle cx="4" cy="3" r="2" transform="scale(2)" fill="blue"/>
              </g>
            </svg>
            """);
        var budget = new PixelBudget(65536);
        var image = InlineSvgScene.For(document).Sync(document.GetElementById("image")!, new StyleEngine(new()).Compute, budget);
        var fills = SvgGeometrySource.GetFills(image, 80, 80, 2);

        Assert.AreEqual(2, fills.Count);
        Assert.AreEqual(new ClipShape.RoundedBox(new Rect(0, 0, 10, 6), CornerRadii.Uniform(2, 2, 2, 2)), fills[0].Shape);
        Assert.AreEqual(new CssColor(255, 0, 0), fills[0].Color);
        Assert.AreEqual(new Matrix2D(4, 0, 0, 4, 12, 24), fills[0].Transform);
        Assert.AreEqual(new ClipShape.Ellipse(4, 3, 2, 2), fills[1].Shape);
        Assert.AreEqual(new CssColor(0, 0, 255), fills[1].Color);
        Assert.AreEqual(new Matrix2D(8, 0, 0, 8, 12, 24), fills[1].Transform);
        Assert.AreEqual(0L, budget.UsedBytes);
    }

    [Spec("svg2", "https://www.w3.org/TR/SVG2/painting.html#FillRuleProperty")]
    [SpecFact]
    public void Paths_preserve_holes_and_fold_single_fill_opacity_into_current_color()
    {
        var image = SvgImage.ParseText("""
            <svg>
              <g opacity="0.5" fill="currentColor" fill-opacity="0.5" fill-rule="evenodd">
                <path opacity="0.5" d="M0 0H10V10H0Z M2 2H8V8H2Z"/>
                <rect width="5" height="5" fill="none"/>
              </g>
              <g display="none"><text>hidden</text></g>
            </svg>
            """, new CssColor(11, 22, 33), null);
        var fill = SvgGeometrySource.GetFills(image, 20, 20, 2).Single();

        Assert.AreEqual(new CssColor(11, 22, 33, 32), fill.Color);
        Assert.AreEqual(Matrix2D.Scale(2, 2), fill.Transform);
        Assert.IsTrue(fill.Shape.Contains(1, 1));
        Assert.IsFalse(fill.Shape.Contains(5, 5));
    }

    [TestMethod]
    public void Concurrent_extractions_resolve_object_boxes_at_their_own_viewport()
    {
        var image = SvgImage.ParseText("""
            <svg><g style="transform-box:fill-box;transform-origin:center;transform:scale(2)">
              <ellipse cx="50%" cy="50%" rx="25%" ry="25%"/>
            </g></svg>
            """, null, null);
        Parallel.For(1, 65, i =>
        {
            var fill = SvgGeometrySource.GetFills(image, 4 * i, 40, 1).Single();
            Assert.AreEqual(new ClipShape.Ellipse(2 * i, 20, i, 10), fill.Shape);
            Assert.AreEqual(new Matrix2D(2, 0, 0, 2, -2 * i, -20), fill.Transform);
        });
    }

    [TestMethod]
    [DataRow("<rect width='1' height='1' stroke='red'/>")]
    [DataRow("<rect width='1' height='1' fill='url(#gradient)'/>")]
    [DataRow("<g filter='url(#blur)'/>")]
    [DataRow("<g clip-path='url(#clip)'/>")]
    [DataRow("<g mask='url(#mask)'/>")]
    [DataRow("<g style='mix-blend-mode:multiply'/>")]
    [DataRow("<path d='M0 0L1 1' marker-end='url(#arrow)'/>")]
    [DataRow("<g opacity='.5'><circle r='2'/><circle r='1'/></g>")]
    [DataRow("<text>label</text>")]
    [DataRow("<use href='#icon'/>")]
    [DataRow("<image href='photo.png'/>")]
    [DataRow("<svg><circle r='2'/></svg>")]
    public void Unsupported_content_rejects_the_whole_source(string content)
    {
        var image = SvgImage.ParseText($"<svg><circle r='5'/>{content}</svg>", null, null);
        Assert.Throws<NotSupportedException>(() => SvgGeometrySource.GetFills(image, 10, 10, 1));
    }
}
