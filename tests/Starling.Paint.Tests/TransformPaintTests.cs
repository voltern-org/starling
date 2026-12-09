// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Scroll;
using Starling.Layout.Text;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using Starling.Spec;
using Starling.Css.PropertiesValues;
using LayoutSize = Starling.Layout.Size;

namespace Starling.Paint.Tests;

/// <summary>
/// CSS Transforms 1 and 2 painted through the CPU backend: individual
/// transform properties, 3D functions, perspective and backface visibility.
/// Every test probes painted pixels.
/// </summary>
[TestClass]
[Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/")]
public sealed class TransformPaintTests
{
    private const int View = 200;

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#individual-transforms")]
    public void Translate_property_moves_the_painted_box()
    {
        using var bmp = Render("<div style=\"width:40px;height:40px;background-color:#ff0000;translate:50px 0\"></div>");

        IsRed(bmp.GetPixel(70, 20)).Should().BeTrue("translate: 50px 0 paints the box at x 50..90");
        IsRed(bmp.GetPixel(10, 20)).Should().BeFalse("the untranslated position is empty");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#individual-transforms")]
    public void Rotate_and_scale_properties_paint()
    {
        using var scaled = Render(
            "<div style=\"margin:50px;width:40px;height:40px;background-color:#ff0000;scale:2\"></div>");
        IsRed(scaled.GetPixel(35, 35)).Should().BeTrue("scale: 2 about the centre grows the box to 30..110");
        IsRed(scaled.GetPixel(105, 105)).Should().BeTrue("scale: 2 about the centre grows the box to 30..110");

        using var rotated = Render(
            "<div style=\"margin:50px;width:100px;height:20px;background-color:#ff0000;rotate:90deg\"></div>");
        IsRed(rotated.GetPixel(100, 15)).Should().BeTrue("rotate: 90deg turns the bar upright about its centre");
        IsRed(rotated.GetPixel(55, 60)).Should().BeFalse("the bar's unrotated left end is empty");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#ctm")]
    public void Individual_properties_apply_before_the_transform_list()
    {
        // Order: translate, rotate, scale, then transform. The box spans 20..60;
        // scale(2) about its centre gives 0..80, and translate: 100px, applied
        // outside the scale, moves that to 100..180. Translating inside the
        // scale would double the shift and start the box at 200.
        using var bmp = Render(
            "<div style=\"margin:20px;width:40px;height:40px;background-color:#ff0000;translate:100px;transform:scale(2)\"></div>");

        IsRed(bmp.GetPixel(105, 40)).Should().BeTrue("the scaled box starts at x 100");
        IsRed(bmp.GetPixel(95, 40)).Should().BeFalse("the scaled box starts at x 100");
        IsRed(bmp.GetPixel(175, 40)).Should().BeTrue("the scaled box ends at x 180");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#funcdef-translate3d")]
    public void Translate3d_percentages_centre_a_box()
    {
        using var bmp = Render(
            "<div style=\"position:relative;width:200px;height:200px\">" +
            "<div style=\"position:absolute;left:50%;top:50%;width:40px;height:40px;background-color:#ff0000;" +
            "transform:translate3d(-50%, -50%, 0)\"></div></div>");

        IsRed(bmp.GetPixel(100, 100)).Should().BeTrue("the centred box covers the container centre");
        IsRed(bmp.GetPixel(82, 82)).Should().BeTrue("the box spans 80..120");
        IsRed(bmp.GetPixel(118, 118)).Should().BeTrue("the box spans 80..120");
        IsRed(bmp.GetPixel(125, 125)).Should().BeFalse("the untransformed box would reach 125");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#funcdef-translatez")]
    public void TranslateZ_hint_keeps_the_rest_of_the_list()
    {
        using var bmp = Render(
            "<div style=\"width:40px;height:40px;background-color:#ff0000;transform:translateX(60px) translateZ(0)\"></div>");

        IsRed(bmp.GetPixel(80, 20)).Should().BeTrue("translateZ(0) leaves translateX(60px) in effect");
        IsRed(bmp.GetPixel(20, 20)).Should().BeFalse("the box is not painted untransformed");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#backface-visibility-property")]
    public void Backface_hidden_box_turned_away_is_not_painted()
    {
        const string Box = "<div style=\"margin:50px;width:100px;height:100px;background-color:#ff0000;{0}\"></div>";

        using var hidden = Render(string.Format(Box, "transform:rotateY(180deg);backface-visibility:hidden"));
        BitmapPixels.Count(hidden, IsRed).Should().Be(0, "the back face of a hidden element is not drawn");

        using var visible = Render(string.Format(Box, "transform:rotateY(180deg)"));
        IsRed(visible.GetPixel(100, 100)).Should().BeTrue("a visible back face paints mirrored");

        using var mirrored = Render(string.Format(Box, "transform:scaleX(-1);backface-visibility:hidden"));
        IsRed(mirrored.GetPixel(100, 100)).Should().BeTrue("a 2D mirror still shows the front face");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#perspective-property")]
    public void Perspective_projects_a_tilted_box_to_a_trapezoid()
    {
        // A 100x100 box at 50..150, rotateX(45deg) about its centre under a
        // 200px perspective from (100,100). The top edge recedes to y 70 with
        // half-width 42.5; the bottom edge nears to y 143 with half-width 60.7.
        using var bmp = Render(
            "<div style=\"display:flow-root;width:200px;height:200px;perspective:200px\">" +
            "<div style=\"margin:50px;width:100px;height:100px;background-color:#ff0000;transform:rotateX(45deg)\"></div></div>");

        IsRed(bmp.GetPixel(100, 100)).Should().BeTrue("the centre stays put");
        IsRed(bmp.GetPixel(100, 66)).Should().BeFalse("the receding top edge drops to y 70");
        IsRed(bmp.GetPixel(100, 139)).Should().BeTrue("the near bottom edge reaches y 143");
        IsRed(bmp.GetPixel(100, 147)).Should().BeFalse("the bottom edge stops at y 143");
        IsRed(bmp.GetPixel(45, 138)).Should().BeTrue("the near edge is wider than the box");
        IsRed(bmp.GetPixel(54, 74)).Should().BeFalse("the far edge is narrower than the box");
        BitmapPixels.Count(bmp, IsRed).Should().BeInRange(7100, 8000, "the trapezoid covers about 7540 px");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#perspective-origin-property")]
    public void Perspective_origin_is_the_border_box_centre_of_a_padded_parent()
    {
        // The same 100x100 box at 50..150, now placed by 20px of parent padding
        // and a 30px margin. The vanishing point stays at the border-box centre.
        using var bmp = Render(
            "<div style=\"display:flow-root;padding:20px;width:160px;height:160px;perspective:200px\">" +
            "<div style=\"margin:30px;width:100px;height:100px;background-color:#ff0000;transform:rotateX(45deg)\"></div></div>");

        IsRed(bmp.GetPixel(100, 66)).Should().BeFalse("the receding top edge drops to y 70");
        IsRed(bmp.GetPixel(100, 139)).Should().BeTrue("the near bottom edge reaches y 143");
        IsRed(bmp.GetPixel(45, 138)).Should().BeTrue("the near edge widens symmetrically about x 100");
        IsRed(bmp.GetPixel(155, 138)).Should().BeTrue("the near edge widens symmetrically about x 100");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#perspective-property")]
    public void A_perspective_plane_composes_with_an_ancestor_transform()
    {
        using var bmp = Render(
            "<div style=\"transform:translate(10px, 20px)\">" +
            "<div style=\"display:flow-root;width:200px;height:200px;perspective:200px\">" +
            "<div style=\"margin:50px;width:100px;height:100px;background-color:#ff0000;transform:rotateX(45deg)\"></div></div></div>");

        IsRed(bmp.GetPixel(110, 120)).Should().BeTrue("the centre moves with the ancestor");
        IsRed(bmp.GetPixel(110, 86)).Should().BeFalse("the receding top edge drops to y 90");
        IsRed(bmp.GetPixel(110, 159)).Should().BeTrue("the near bottom edge reaches y 163");
        IsRed(bmp.GetPixel(110, 167)).Should().BeFalse("the bottom edge stops at y 163");
        BitmapPixels.Count(bmp, IsRed).Should().BeInRange(7100, 8000, "the trapezoid keeps its area");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#perspective-origin-property")]
    public void Perspective_origin_of_a_scrolled_container_stays_on_its_border_box()
    {
        // The scroller's vanishing point is its border-box centre (100, 100).
        // Scrolled by 50, the tilted box paints at 50..150, as in the
        // unscrolled trapezoid case, so the projection must match it.
        var document = HtmlParser.Parse(
            "<body style=\"margin:0\"><div id=\"sc\" style=\"overflow:auto;width:200px;height:200px;perspective:200px\">" +
            "<div style=\"height:100px\"></div>" +
            "<div style=\"margin-left:50px;width:100px;height:100px;background-color:#ff0000;transform:rotateX(45deg)\"></div>" +
            "<div style=\"height:200px\"></div></div></body>");
        var store = new ScrollStateStore();
        var engine = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance) { ScrollState = store };
        var root = engine.LayoutDocument(document, new LayoutSize(View, View));
        store.Write(document.GetElementById("sc")!, 0, 50);
        var list = new DisplayListBuilder().Build(
            root, viewport: null, styleOverride: null, images: null,
            scrollOffsets: store.GetOffset, canvasRect: null, stickyShifts: store.GetStickyShift);
        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(View, View));

        IsRed(bmp.GetPixel(100, 66)).Should().BeFalse("the receding top edge drops to y 70");
        IsRed(bmp.GetPixel(100, 139)).Should().BeTrue("the near bottom edge reaches y 143");
        IsRed(bmp.GetPixel(45, 138)).Should().BeTrue("the near edge widens symmetrically about x 100");
        IsRed(bmp.GetPixel(155, 138)).Should().BeTrue("the near edge widens symmetrically about x 100");
    }

    [SpecFact]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#transformable-element")]
    public void Transform_on_a_non_atomic_inline_is_ignored_and_on_an_inline_block_applies()
    {
        using var inline = Render(
            "<div style=\"font-size:20px;line-height:20px\"><span style=\"color:#ff0000;background-color:#ff0000;transform:translateX(100px)\">XX</span></div>");
        IsRed(inline.GetPixel(5, 10)).Should().BeTrue("an inline box is not transformable, so it paints in place");
        IsRed(inline.GetPixel(110, 10)).Should().BeFalse("an inline box is not transformable");

        using var block = Render(
            "<div style=\"font-size:20px;line-height:20px\"><span style=\"display:inline-block;width:20px;height:20px;background-color:#ff0000;transform:translateX(100px)\"></span></div>");
        IsRed(block.GetPixel(110, 10)).Should().BeTrue("an inline-block is transformable");
        IsRed(block.GetPixel(5, 10)).Should().BeFalse("an inline-block is transformable");
    }

    [SpecFact]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#transform-box")]
    [DataRow("content-box", 20)]
    [DataRow("fill-box", 20)]
    [DataRow("border-box", 40)]
    [DataRow("stroke-box", 40)]
    [DataRow("view-box", 40)]
    public void Transform_box_sets_the_percentage_basis_of_an_html_box(string box, int shift)
    {
        // An 80px border box around a 40px content box.
        using var bmp = Render(
            $"<div style=\"padding:0 20px;width:40px;height:20px;background-color:#ff0000;transform-box:{box};transform:translateX(50%)\"></div>");

        IsRed(bmp.GetPixel(shift + 2, 10)).Should().BeTrue($"{box} moves the box by {shift}px");
        IsRed(bmp.GetPixel(shift - 2, 10)).Should().BeFalse($"{box} moves the box by {shift}px");
    }

    [SpecFact]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#transform-origin-property")]
    public void Transform_origin_z_offset_moves_the_rotation_axis_in_depth()
    {
        // Rotating 180deg about an axis 100px behind the plane sends it to
        // z -200. Under perspective 200px from (100, 100) the 100px box shrinks
        // to 50px about the centre: 75..125.
        using var bmp = Render(
            "<div style=\"display:flow-root;width:200px;height:200px;perspective:200px\">" +
            "<div style=\"margin:50px;width:100px;height:100px;background-color:#ff0000;" +
            "transform-origin:50% 50% -100px;transform:rotateY(180deg)\"></div></div>");

        IsRed(bmp.GetPixel(100, 100)).Should().BeTrue("the centre stays put");
        IsRed(bmp.GetPixel(80, 80)).Should().BeTrue("the receded box spans 75..125");
        IsRed(bmp.GetPixel(70, 100)).Should().BeFalse("the receded box spans 75..125");
        BitmapPixels.Count(bmp, IsRed).Should().BeInRange(2300, 2700, "the box covers about 50x50");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#perspective-property")]
    public void Receding_plane_averages_fine_detail_instead_of_aliasing()
    {
        // 1px black and white rows on a plane tilted 70deg under perspective.
        // Near the far edge one device row covers about five layer rows, so
        // an area filter paints mid grey there. Below y = 152 the rows are
        // magnified and keep their contrast.
        using var bmp = Render(
            "<div style=\"display:flow-root;width:200px;height:200px;perspective:200px\">" +
            "<div style=\"width:200px;height:200px;transform:rotateX(70deg);" +
            "background-image:repeating-linear-gradient(180deg, #000 0 1px, #fff 1px 2px)\"></div></div>");

        var far = 0;
        var farGrey = 0;
        for (var y = 80; y < 88; y++)
        {
            for (var x = 90; x < 110; x++)
            {
                var (r, _, _, _) = bmp.GetPixel(x, y);
                far++;
                if (r is > 70 and < 185)
                {
                    farGrey++;
                }
            }
        }

        farGrey.Should().BeGreaterThan(far * 9 / 10, "minified rows average to grey");

        var darkest = 255;
        var lightest = 0;
        for (var y = 158; y < 165; y++)
        {
            var (r, _, _, _) = bmp.GetPixel(100, y);
            darkest = Math.Min(darkest, r);
            lightest = Math.Max(lightest, r);
        }

        (lightest - darkest).Should().BeGreaterThan(120, "magnified rows keep their contrast");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#3d-rendering-contexts")]
    public void Cube_faces_paint_nearest_last_whatever_their_tree_order()
    {
        // A 100px cube turned 30deg under 400px perspective. The front face
        // covers x 78..172 and the left face x 35..78; the back face behind
        // them spans x 35..116 and the right face x 116..172. The faces come
        // in tree order left, front, right, back.
        using var bmp = Render(
            "<div style=\"position:relative;width:200px;height:200px;perspective:400px\">" +
            "<div style=\"position:absolute;left:50px;top:50px;width:100px;height:100px;transform-style:preserve-3d;transform:rotateY(30deg)\">" +
            Face("#ff0", "rotateY(-90deg) translateZ(50px)") +
            Face("#00f", "translateZ(50px)") +
            Face("#0f0", "rotateY(90deg) translateZ(50px)") +
            Face("#f00", "rotateY(180deg) translateZ(50px)") +
            "</div></div>");

        Colour(bmp.GetPixel(100, 100)).Should().Be("blue", "the front face is in front of the back face");
        Colour(bmp.GetPixel(150, 100)).Should().Be("blue", "the front face is in front of the right face");
        Colour(bmp.GetPixel(55, 100)).Should().Be("yellow", "the left face is in front of the back face");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#3d-rendering-contexts")]
    public void Intersecting_planes_split_where_they_cross()
    {
        // Two squares turned 45deg in opposite directions cross along the
        // vertical centre line. Each is nearer the viewer on one side.
        using var bmp = Render(CrossingPlanes(string.Empty));

        Colour(bmp.GetPixel(80, 100)).Should().Be("red", "the red plane is nearer left of the crossing");
        Colour(bmp.GetPixel(120, 100)).Should().Be("blue", "the blue plane is nearer right of the crossing");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#3d-rendering-contexts")]
    public void Coplanar_planes_keep_painting_order()
    {
        // Green is a grandchild through a preserve-3d child, red a later
        // child; both lie at z 0, so red paints over green as in a flat page.
        // The small tilted box gives the context depth.
        using var bmp = Render(
            "<div style=\"position:relative;width:200px;height:200px;transform-style:preserve-3d\">" +
            "<div style=\"position:absolute;inset:0;transform-style:preserve-3d;transform:translateZ(0)\">" +
            "<div style=\"position:absolute;left:50px;top:50px;width:100px;height:100px;background:#0f0;transform:translateZ(0)\"></div>" +
            "</div>" +
            "<div style=\"position:absolute;left:50px;top:50px;width:100px;height:100px;background:#f00;transform:translateZ(0)\"></div>" +
            "<div style=\"position:absolute;left:0;top:180px;width:20px;height:20px;background:#00f;transform:rotateX(30deg)\"></div>" +
            "</div>");

        Colour(bmp.GetPixel(100, 100)).Should().Be("red");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#3d-rendering-contexts")]
    public void Pieces_of_a_split_plane_leave_no_seam_where_nothing_covers_the_split()
    {
        // The splitting plane is transparent apart from a border, so nothing
        // covers the crossing at x 100.4 and the two pieces of blue meet there.
        using var bmp = Render(
            "<div style=\"position:absolute;left:50.4px;top:50px;width:100px;height:100px;transform-style:preserve-3d\">" +
            "<div style=\"position:absolute;inset:0;border:2px solid #f00;transform:rotateY(45deg)\"></div>" +
            Face("#00f", "rotateY(-45deg)") +
            "</div>");

        for (var y = 60; y < 140; y++)
        {
            for (var x = 98; x <= 102; x++)
            {
                bmp.GetPixel(x, y).Should().Be(((byte)0, (byte)0, (byte)255, (byte)255), $"({x}, {y}) is inside the blue plane");
            }
        }
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#3d-rendering-contexts")]
    public void Pieces_of_a_translucent_split_plane_cover_the_split_once()
    {
        using var bmp = Render(
            "<div style=\"position:absolute;left:50.4px;top:50px;width:100px;height:100px;transform-style:preserve-3d\">" +
            "<div style=\"position:absolute;inset:0;border:2px solid #f00;transform:rotateY(45deg)\"></div>" +
            Face("rgba(0,0,255,0.5)", "rotateY(-45deg)") +
            "</div>");

        for (var y = 60; y < 140; y++)
        {
            var expected = bmp.GetPixel(96, y);
            for (var x = 98; x <= 102; x++)
            {
                bmp.GetPixel(x, y).Should().Be(expected, $"({x}, {y}) is inside the translucent plane");
            }
        }
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#grouping-property-values")]
    [DataRow("overflow:hidden")]
    [DataRow("overflow-x:clip;overflow-y:hidden")]
    [DataRow("overflow:auto")]
    [DataRow("opacity:0.999")]
    [DataRow("mask-image:linear-gradient(#000, #000)")]
    [DataRow("isolation:isolate")]
    [DataRow("filter:saturate(1)")]
    [DataRow("clip-path:inset(0)")]
    [DataRow("contain:paint")]
    [DataRow("content-visibility:auto")]
    [DataRow("mix-blend-mode:multiply")]
    public void Grouping_property_flattens_a_preserve_3d_box(string grouping)
    {
        using var bmp = Render(CrossingPlanes(grouping));

        Colour(bmp.GetPixel(80, 100)).Should().Be("blue", "a flattened box paints its children in tree order");
        Colour(bmp.GetPixel(120, 100)).Should().Be("blue", "a flattened box paints its children in tree order");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#grouping-property-values")]
    public void Hidden_overflow_flattens_a_preserve_3d_box_and_clips_its_children()
    {
        // The child is turned in depth and moved to x 133..227; the box clips at x 150.
        using var bmp = Render(
            "<div style=\"position:absolute;left:50px;top:50px;width:100px;height:100px;transform-style:preserve-3d;overflow:hidden\">" +
            Face("#f00", "translateX(80px) rotateY(20deg)") +
            "</div>");

        Colour(bmp.GetPixel(140, 100)).Should().Be("red");
        Colour(bmp.GetPixel(170, 100)).Should().Be("white", "the flattened box clips its overflow");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#grouping-property-values")]
    public void Overflow_clip_keeps_a_preserve_3d_box_in_its_3d_context()
    {
        using var bmp = Render(CrossingPlanes("overflow:clip"));

        Colour(bmp.GetPixel(80, 100)).Should().Be("red", "the planes still sort by depth");
        Colour(bmp.GetPixel(120, 100)).Should().Be("blue", "the planes still sort by depth");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-clip")]
    [DataRow("overflow:clip", 140, 160)]
    [DataRow("overflow:clip;overflow-clip-margin:20px", 160, 180)]
    [DataRow("overflow:clip;border-right:10px solid #000;overflow-clip-margin:border-box", 155, 165)]
    public void Overflow_clip_clips_the_planes_of_a_3d_context_at_its_clip_edge(string overflow, int inside, int outside)
    {
        // The child is turned in depth and moved to x 133..227; the clip edge
        // is the padding box, outset by the margin, at x 150 unless moved.
        using var bmp = Render(
            "<div style=\"position:absolute;left:50px;top:50px;width:100px;height:100px;transform-style:preserve-3d;" + overflow + "\">" +
            Face("#f00", "translateX(80px) rotateY(20deg)") +
            "<div style=\"position:absolute;left:0;top:0;width:10px;height:10px;transform:rotateX(30deg)\"></div>" +
            "</div>");

        Colour(bmp.GetPixel(inside, 100)).Should().Be("red");
        Colour(bmp.GetPixel(outside, 100)).Should().Be("white", "the clip cuts the plane at its clip edge");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-clip")]
    public void Overflow_clip_on_one_axis_leaves_the_other_unclipped_in_a_3d_context()
    {
        using var bmp = Render(
            "<div style=\"position:absolute;left:50px;top:20px;width:100px;height:100px;transform-style:preserve-3d;overflow-x:clip\">" +
            Face("#f00", "translate(80px, 60px) rotateY(20deg)") +
            "</div>");

        Colour(bmp.GetPixel(140, 150)).Should().Be("red", "the y axis does not clip");
        Colour(bmp.GetPixel(170, 150)).Should().Be("white", "the x axis clips");
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#backface-visibility-property")]
    [DataRow("rotateY(0deg)", "blue")]
    [DataRow("rotateY(180deg)", "red")]
    [DataRow("rotateY(160deg)", "red")]
    public void Card_flip_shows_the_face_turned_to_the_viewer(string turn, string colour)
    {
        // Each face hides its back face; the back face starts turned away.
        using var bmp = Render(
            "<div style=\"position:relative;width:200px;height:200px;perspective:600px\">" +
            "<div style=\"position:absolute;left:50px;top:50px;width:100px;height:100px;transform-style:preserve-3d;transform:" + turn + "\">" +
            "<div style=\"position:absolute;inset:0;background:#00f;backface-visibility:hidden\"></div>" +
            "<div style=\"position:absolute;inset:0;background:#f00;backface-visibility:hidden;transform:rotateY(180deg)\"></div>" +
            "</div></div>");

        Colour(bmp.GetPixel(100, 100)).Should().Be(colour);
    }

    [SpecFact]
    [Spec("css-transforms-2", "https://www.w3.org/TR/css-transforms-2/#3d-rendering-contexts")]
    public void Preserve_3d_without_depth_paints_like_flat()
    {
        // Every box in the context lies in one plane, so paint order alone
        // decides, exactly as for transform-style: flat.
        const string Page =
            "<div style=\"position:relative;width:180px;height:180px;margin:10px;background:#eee;z-index:0;transform-style:{0}\">" +
            "<div style=\"position:absolute;left:20px;top:20px;width:60px;height:60px;background:#00f;z-index:-1;transform:rotate(10deg)\"></div>" +
            "<div style=\"width:90px;height:40px;background:#0f0;translate:0.5px 30.25px\">text</div>" +
            "<div style=\"position:relative;left:40px;width:60px;height:60px;background:#f00\"></div>" +
            "</div>";

        using var preserved = Render(string.Format(Page, "preserve-3d"));
        using var flat = Render(string.Format(Page, "flat"));

        BitmapPixels.PixelsEqual(preserved, flat).Should().BeTrue();
    }

    private static string Face(string colour, string transform)
        => "<div style=\"position:absolute;inset:0;background:" + colour + ";transform:" + transform + "\"></div>";

    private static string CrossingPlanes(string rootStyle)
        => "<div style=\"position:absolute;left:50px;top:50px;width:100px;height:100px;transform-style:preserve-3d;" + rootStyle + "\">" +
           Face("#f00", "rotateY(45deg)") +
           Face("#00f", "rotateY(-45deg)") +
           "</div>";

    private static string Colour((byte R, byte G, byte B, byte A) p) => (p.R > 180, p.G > 180, p.B > 180) switch
    {
        (true, false, false) => "red",
        (false, true, false) => "green",
        (false, false, true) => "blue",
        (true, true, false) => "yellow",
        (true, true, true) => "white",
        _ => $"rgb({p.R},{p.G},{p.B})",
    };

    private static RenderedBitmap Render(string body)
    {
        var document = HtmlParser.Parse("<body style=\"margin:0\">" + body + "</body>");
        return new Painter().RenderDocument(document, new LayoutSize(View, View), defaultFontSize: 16f);
    }

    private static bool IsRed((byte R, byte G, byte B, byte A) p) => p.R > 180 && p.G < 80 && p.B < 80;

    private static bool IsRed(byte r, byte g, byte b, byte a) => r > 180 && g < 80 && b < 80;
}
