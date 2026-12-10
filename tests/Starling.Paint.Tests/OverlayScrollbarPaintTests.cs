// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.PropertiesValues;
using Starling.Dom;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Scroll;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;
using Starling.Spec;
using LayoutSize = Starling.Layout.Size;

namespace Starling.Paint.Tests;

/// <summary>
/// Overlay scrollbars on a 100x80 viewport. The scroller is 60x60 at the page origin with
/// 300px of content, so its vertical thumb covers x 52 to 58 and y 2 to 18 at rest, and the
/// viewport thumb of a tall page covers x 92 to 98.
/// </summary>
[TestClass]
public sealed class OverlayScrollbarPaintTests
{
    private const string Scroller = "<body style='margin:0'><div id=sc style='overflow:auto;width:60px;height:60px{0}'><div style='height:{1}px{2}'></div></div>{3}</body>";

    private static readonly (byte R, byte G, byte B, byte A) White = (255, 255, 255, 255);
    private static readonly (byte R, byte G, byte B, byte A) Red = (255, 0, 0, 255);
    private static readonly (byte R, byte G, byte B, byte A) Blue = (0, 0, 255, 255);
    private static readonly (byte R, byte G, byte B, byte A) Green = (0, 128, 0, 255);

    private static string Page(string scrollerStyle = "", int contentHeight = 300, string contentStyle = "", string after = "")
        => string.Format(System.Globalization.CultureInfo.InvariantCulture, Scroller, scrollerStyle, contentHeight, contentStyle, after);

    private static RenderedBitmap Render(string html, ScrollbarMode mode = ScrollbarMode.Overlay, double scrollerY = 0)
    {
        var document = HtmlParser.Parse(html);
        var store = new ScrollStateStore();
        var engine = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance) { ScrollState = store };
        var root = engine.LayoutDocument(document, new LayoutSize(100, 80));
        if (scrollerY != 0)
        {
            store.Write(document.GetElementById("sc")!, 0, scrollerY);
        }

        return new Painter().PaintCpuViewport(root, new Rect(0, 0, 100, 80), 1f, images: null, webFonts: null, store,
            styleOverride: null, editing: null, paintOrder: null, overlay: null, mode);
    }

    private static int NonWhiteInRow(RenderedBitmap bitmap, int y, int fromX, int toX)
    {
        var count = 0;
        for (var x = fromX; x < toX; x++)
        {
            if (bitmap.GetPixel(x, y) != White)
            {
                count++;
            }
        }

        return count;
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-auto", "3.1")]
    public void Overflowing_auto_box_paints_a_thumb_at_its_right_edge()
    {
        using var bitmap = Render(Page());

        bitmap.GetPixel(55, 10).Should().NotBe(White, "the thumb is at the top of the right edge");
        bitmap.GetPixel(30, 10).Should().Be(White, "the bar paints only at the edge");
        bitmap.GetPixel(55, 50).Should().Be(White, "the thumb is shorter than the track");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-hidden", "3.1")]
    [Spec("css-scrollbars-1", "https://www.w3.org/TR/css-scrollbars-1/#valdef-scrollbar-width-none", "3")]
    [DataRow(";overflow:hidden", 300, DisplayName = "overflow hidden")]
    [DataRow(";overflow:clip", 300, DisplayName = "overflow clip")]
    [DataRow(";scrollbar-width:none", 300, DisplayName = "scrollbar-width none")]
    [DataRow("", 20, DisplayName = "no overflow")]
    [DataRow(";overflow:scroll;scrollbar-width:none", 20, DisplayName = "overflow scroll with scrollbar-width none")]
    public void Box_without_a_scrolling_interface_paints_no_bar(string scrollerStyle, int contentHeight)
    {
        using var bitmap = Render(Page(scrollerStyle, contentHeight));

        BitmapPixels.CountNonWhite(bitmap).Should().Be(0);
    }

    [TestMethod]
    public void Thumb_moves_from_top_to_bottom_when_the_offset_reaches_the_end()
    {
        using var bitmap = Render(Page(), scrollerY: 240);

        bitmap.GetPixel(55, 50).Should().NotBe(White, "the thumb is at the bottom of the track");
        bitmap.GetPixel(55, 10).Should().Be(White, "the thumb left the top");
    }

    [SpecFact]
    [Spec("css-scrollbars-1", "https://www.w3.org/TR/css-scrollbars-1/#scrollbar-color", "2")]
    public void Scrollbar_color_paints_the_thumb_and_track_colours()
    {
        using var bitmap = Render(Page(";scrollbar-color:rgb(255,0,0) rgb(0,0,255)"));

        bitmap.GetPixel(55, 10).Should().Be(Red, "the first colour paints the thumb");
        bitmap.GetPixel(55, 40).Should().Be(Blue, "the second colour paints the track");
        bitmap.GetPixel(30, 40).Should().Be(White, "the track paints only at the edge");
    }

    [SpecFact]
    [Spec("css-scrollbars-1", "https://www.w3.org/TR/css-scrollbars-1/#scrollbar-width", "3")]
    public void Thin_thumb_is_thinner_than_the_auto_thumb()
    {
        using var auto = Render(Page());
        using var thin = Render(Page(";scrollbar-width:thin"));

        var autoWidth = NonWhiteInRow(auto, 10, 40, 60);
        var thinWidth = NonWhiteInRow(thin, 10, 40, 60);

        thinWidth.Should().BePositive();
        thinWidth.Should().BeLessThan(autoWidth);
    }

    [TestMethod]
    public void Later_sibling_with_a_higher_z_index_covers_the_thumb()
    {
        using var bitmap = Render(Page(after: "<div style='position:absolute;top:0;left:40px;width:30px;height:30px;background:rgb(0,128,0);z-index:10'></div>"));

        bitmap.GetPixel(55, 10).Should().Be(Green);
    }

    [TestMethod]
    public void Positioned_descendant_of_the_scroller_does_not_cover_the_thumb()
    {
        using var bitmap = Render(Page(contentStyle: ";position:relative;background:rgb(0,128,0)"));

        bitmap.GetPixel(30, 10).Should().Be(Green, "the descendant fills the scrollport");
        bitmap.GetPixel(55, 10).Should().NotBe(Green, "the thumb paints over the descendant");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-auto", "3.1")]
    public void Rounded_corners_clip_the_thumb()
    {
        using var square = Render(Page());
        using var rounded = Render(Page(";border-radius:30px"));

        square.GetPixel(55, 6).Should().NotBe(White, "the thumb reaches the corner of a square box");
        rounded.GetPixel(55, 6).Should().Be(White, "the corner lies outside the rounded padding box");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-propagation", "3.3")]
    public void Body_overflow_hidden_hides_the_viewport_bar()
    {
        using var visible = Render("<body style='margin:0;height:300px'></body>");
        using var hidden = Render("<body style='margin:0;height:300px;overflow:hidden'></body>");

        visible.GetPixel(95, 10).Should().NotBe(White, "a tall page shows the viewport thumb");
        hidden.GetPixel(95, 10).Should().Be(White, "the body's overflow applies to the viewport");
    }

    [SpecFact]
    [Spec("css-scrollbars-1", "https://www.w3.org/TR/css-scrollbars-1/#scrollbar-color", "2")]
    public void Viewport_bar_takes_scrollbar_color_from_the_root_element_and_not_the_body()
    {
        using var bitmap = Render("""
            <html style='scrollbar-color:rgb(255,0,0) rgb(0,0,255)'>
            <body style='margin:0;height:300px;scrollbar-color:rgb(0,128,0) rgb(0,128,0);scrollbar-width:none'></body></html>
            """);

        bitmap.GetPixel(95, 10).Should().Be(Red);
        bitmap.GetPixel(95, 60).Should().Be(Blue);
    }

    [SpecFact]
    [Spec("css-scrollbars-1", "https://www.w3.org/TR/css-scrollbars-1/#scrollbar-width", "3")]
    public void Viewport_bar_takes_scrollbar_width_none_from_the_root_element_and_not_the_body()
    {
        using var bitmap = Render("""
            <html style='scrollbar-width:none'><body style='margin:0;height:300px;scrollbar-width:auto'></body></html>
            """);

        BitmapPixels.CountNonWhite(bitmap).Should().Be(0);
    }

    [TestMethod]
    [DataRow(";position:relative;z-index:0", DisplayName = "positioned with z-index")]
    [DataRow(";opacity:0.99", DisplayName = "opacity")]
    public void Scroller_that_is_a_stacking_context_paints_its_thumb_over_its_content(string scrollerStyle)
    {
        using var bitmap = Render(Page(scrollerStyle, contentStyle: ";position:relative;background:rgb(0,128,0)"));

        bitmap.GetPixel(30, 10).Should().NotBe(White, "the content fills the scrollport");
        bitmap.GetPixel(55, 10).Should().NotBe(bitmap.GetPixel(30, 10), "the thumb paints over the content");
        bitmap.GetPixel(55, 50).Should().Be(bitmap.GetPixel(30, 50), "the thumb is shorter than the track");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-auto", "3.1")]
    public void Both_axes_paint_bars_that_stop_short_of_the_corner()
    {
        using var bitmap = Render(Page(";scrollbar-color:rgb(255,0,0) rgb(0,0,255)", contentStyle: ";width:300px"));

        bitmap.GetPixel(10, 55).Should().Be(Red, "the horizontal thumb starts at the left of the bottom edge");
        bitmap.GetPixel(40, 55).Should().Be(Blue, "the horizontal track runs along the bottom edge");
        bitmap.GetPixel(55, 10).Should().Be(Red, "the vertical thumb starts at the top of the right edge");
        bitmap.GetPixel(55, 55).Should().Be(White, "neither track enters the corner");
    }

    [TestMethod]
    public void Default_thumb_is_visible_on_a_dark_page()
    {
        using var bitmap = Render(Page(contentStyle: ";background:rgb(0,0,0)"));

        bitmap.GetPixel(30, 10).Should().Be(((byte)0, (byte)0, (byte)0, (byte)255));
        var (r, g, b, _) = bitmap.GetPixel(55, 10);
        ((int)r + g + b).Should().BeGreaterThan(150, "the thumb contrasts with black");
    }

    [TestMethod]
    public void Mode_none_paints_no_bars()
    {
        const string page = "<body style='margin:0;height:300px'><div id=sc style='overflow:auto;width:60px;height:60px'><div style='height:300px'></div></div></body>";

        using var overlay = Render(page);
        using var none = Render(page, ScrollbarMode.None);

        BitmapPixels.CountNonWhite(overlay).Should().BePositive("the same page shows bars in overlay mode");
        BitmapPixels.CountNonWhite(none).Should().Be(0);
    }

    [SpecFact]
    [Spec("css-scrollbars-1", "https://www.w3.org/TR/css-scrollbars-1/#scrollbar-width", "3")]
    public void Root_scrollbar_width_none_hides_only_the_viewport_bar()
    {
        using var bitmap = Render("""
            <html style='scrollbar-width:none'><body style='margin:0;height:300px'>
            <div id=sc style='overflow:auto;width:60px;height:60px'><div style='height:300px'></div></div></body></html>
            """);

        bitmap.GetPixel(95, 10).Should().Be(White, "the root's none applies to the viewport");
        bitmap.GetPixel(55, 10).Should().NotBe(White, "scrollbar-width is not inherited");
    }

    [TestMethod]
    public void Earlier_positioned_box_covers_the_thumb_of_a_scroller_whose_positioned_child_escapes()
    {
        using var bitmap = Render("""
            <body style='margin:0'><div style='position:absolute;top:0;left:0;width:100px;height:100px;background:rgb(0,128,0)'></div>
            <div id=sc style='overflow:auto;width:60px;height:60px'><div style='height:300px'></div>
            <div style='position:absolute;top:200px'>x</div></div></body>
            """);

        bitmap.GetPixel(55, 10).Should().Be(Green);
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-auto", "3.1")]
    public void Vertical_track_takes_the_corner_when_the_horizontal_bar_does_not_fit()
    {
        using var bitmap = Render(Page(";width:22px;scrollbar-color:rgb(255,0,0) rgb(0,0,255)", contentStyle: ";width:300px"));

        bitmap.GetPixel(17, 10).Should().Be(Red, "the vertical thumb shows");
        bitmap.GetPixel(10, 55).Should().Be(White, "the horizontal bar does not fit");
        bitmap.GetPixel(17, 55).Should().Be(Blue, "the vertical track reaches the corner");
    }

    [SpecFact]
    [Spec("css-flexbox-1", "https://www.w3.org/TR/css-flexbox-1/#valdef-flex-direction-row-reverse", "5.1")]
    public void Thumb_of_a_row_reverse_scroller_rests_at_the_right_end()
    {
        using var bitmap = Render(Page(";display:flex;flex-direction:row-reverse", contentHeight: 10, contentStyle: ";flex:none;width:300px"));

        bitmap.GetPixel(50, 55).Should().NotBe(White, "the scroll origin is the right end");
        bitmap.GetPixel(10, 55).Should().Be(White);
    }

    [TestMethod]
    public void Nested_scrollers_show_their_own_bars_inside_the_outer_clip()
    {
        using var bitmap = Render("""
            <body style='margin:0'><div id=sc style='overflow-x:hidden;overflow-y:auto;width:60px;height:60px'>
            <div style='overflow:auto;width:40px;height:28px'><div style='height:300px'></div></div>
            <div style='overflow:auto;width:70px;height:28px'><div style='height:300px'></div></div>
            <div style='height:300px'></div></div></body>
            """);

        bitmap.GetPixel(55, 10).Should().NotBe(White, "the outer thumb shows");
        bitmap.GetPixel(35, 10).Should().NotBe(White, "the first inner thumb shows");
        bitmap.GetPixel(65, 36).Should().Be(White, "the outer scrollport clips the second inner thumb");
    }

    [SpecFact]
    [Spec("css-transforms-1", "https://www.w3.org/TR/css-transforms-1/#transform-property", "6")]
    public void Thumb_moves_with_a_transformed_scroller()
    {
        using var bitmap = Render(Page(";transform:translateX(20px)"));

        bitmap.GetPixel(75, 10).Should().NotBe(White);
        bitmap.GetPixel(55, 10).Should().Be(White);
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-propagation", "3.3")]
    public void Root_overflow_hidden_with_body_overflow_auto_shows_no_viewport_bar()
    {
        using var bitmap = Render("<html style='overflow:hidden'><body style='margin:0;height:300px;overflow:auto'></body></html>");

        BitmapPixels.CountNonWhite(bitmap).Should().Be(0);
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-propagation", "3.3")]
    public void Body_overflow_auto_paints_only_the_viewport_bar()
    {
        using var bitmap = Render("<body style='margin:0;width:60px;height:200px;overflow:auto'><div style='height:600px'></div></body>");

        bitmap.GetPixel(95, 10).Should().NotBe(White, "the body's auto applies to the viewport");
        bitmap.GetPixel(55, 10).Should().Be(White, "the body's used overflow is visible, so it is not a scroll container");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-propagation", "3.3")]
    public void Body_overflow_hidden_does_not_clip_the_body()
    {
        using var bitmap = Render("<body style='margin:0;height:20px;overflow:hidden'><div style='height:60px;width:40px;background:rgb(0,128,0)'></div></body>");

        bitmap.GetPixel(10, 50).Should().Be(Green, "the body's used overflow is visible");
        bitmap.GetPixel(95, 10).Should().Be(White, "the viewport's overflow is hidden");
    }

    [TestMethod]
    public void Rtl_scroller_paints_its_vertical_thumb_at_the_left_padding_edge()
    {
        using var bitmap = Render(Page(";direction:rtl"));

        bitmap.GetPixel(5, 10).Should().NotBe(White, "the thumb is at the top of the left edge");
        bitmap.GetPixel(55, 10).Should().Be(White, "no bar paints at the right edge");
        bitmap.GetPixel(30, 10).Should().Be(White, "the bar paints only at the edge");
    }

    [TestMethod]
    public void Rtl_scroller_with_both_bars_leaves_the_bottom_left_corner_empty()
    {
        using var bitmap = Render(Page(";direction:rtl;overflow-x:scroll;scrollbar-color:rgb(255,0,0) rgb(0,0,255)"));

        bitmap.GetPixel(5, 10).Should().Be(Red, "the vertical thumb is at the left edge");
        bitmap.GetPixel(5, 55).Should().Be(White, "neither track enters the corner");
        bitmap.GetPixel(13, 55).Should().Be(Blue, "the horizontal track starts past the corner");
        bitmap.GetPixel(55, 55).Should().Be(Blue, "the horizontal track reaches the right edge");
        bitmap.GetPixel(55, 10).Should().Be(White, "no vertical bar paints at the right edge");
    }

    [TestMethod]
    public void Rtl_root_keeps_the_viewport_bar_at_the_right()
    {
        using var bitmap = Render("<html dir=rtl><body style='margin:0;height:300px'></body></html>");

        bitmap.GetPixel(95, 10).Should().NotBe(White);
        bitmap.GetPixel(5, 10).Should().Be(White);
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-scroll", "3.1")]
    public void Scroll_box_without_overflow_paints_tracks_in_its_track_colour_and_no_thumb()
    {
        using var bitmap = Render(Page(";overflow:scroll;scrollbar-color:rgb(255,0,0) rgb(0,0,255)", contentHeight: 20));

        bitmap.GetPixel(55, 10).Should().Be(Blue, "the vertical track shows");
        bitmap.GetPixel(30, 55).Should().Be(Blue, "the horizontal track shows");
        bitmap.GetPixel(55, 55).Should().Be(White, "neither track enters the corner");
        BitmapPixels.CountExact(bitmap, 255, 0, 0).Should().Be(0, "no thumb shows without a scroll range");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-scroll", "3.1")]
    public void Scroll_box_without_overflow_paints_a_default_track_and_no_thumb()
    {
        using var bitmap = Render(Page(";overflow-x:hidden;overflow-y:scroll", contentHeight: 20));

        bitmap.GetPixel(55, 10).Should().NotBe(White, "the track shows in the default colour");
        bitmap.GetPixel(55, 40).Should().Be(bitmap.GetPixel(55, 10), "the track is one colour, with no thumb");
        bitmap.GetPixel(30, 55).Should().Be(White, "the hidden axis shows no bar");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-scroll", "3.1")]
    public void Overflowing_scroll_box_paints_its_thumb_over_a_default_track()
    {
        using var bitmap = Render(Page(";overflow-x:hidden;overflow-y:scroll"));

        bitmap.GetPixel(55, 40).Should().NotBe(White, "the track shows below the thumb");
        bitmap.GetPixel(55, 10).Should().NotBe(bitmap.GetPixel(55, 40), "the thumb paints over the track");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-scroll", "3.1")]
    public void Viewport_with_overflow_scroll_paints_a_track_on_a_short_page()
    {
        using var bitmap = Render("<html style='overflow-y:scroll'><body style='margin:0'></body></html>");

        bitmap.GetPixel(95, 10).Should().NotBe(White, "the viewport track shows without overflow");
        bitmap.GetPixel(95, 60).Should().Be(bitmap.GetPixel(95, 10), "no thumb shows");
        bitmap.GetPixel(50, 10).Should().Be(White);
    }

    [TestMethod]
    [DataRow(double.NaN, 60, 240, 0, DisplayName = "NaN scrollport width")]
    [DataRow(60, double.PositiveInfinity, 240, 0, DisplayName = "infinite scrollport height")]
    [DataRow(60, 60, double.NaN, 0, DisplayName = "NaN range")]
    [DataRow(60, 60, double.PositiveInfinity, 0, DisplayName = "infinite range")]
    [DataRow(60, 60, 240, double.NaN, DisplayName = "NaN offset")]
    [DataRow(60, 60, 240, double.NegativeInfinity, DisplayName = "infinite offset")]
    public void Geometry_with_a_non_finite_input_shows_no_bar(double width, double height, double max, double offset)
    {
        var scroll = new ScrollState(0, offset, width, height, ScrollRange.None, ScrollRange.Of(0, max), PendingEvent: false);

        var geometry = ScrollbarGeometry.Of(new Rect(0, 0, width, height), scroll, StyleOf(Page(";overflow:scroll")));

        geometry.Vertical.Should().BeNull();
        geometry.Horizontal.Should().BeNull();
    }

    [TestMethod]
    public void Geometry_of_an_rtl_scroller_places_its_bars_at_the_left_and_bottom()
    {
        var scroll = new ScrollState(0, 0, 60, 60, ScrollRange.Of(0, 240), ScrollRange.Of(0, 240), PendingEvent: false);

        var geometry = ScrollbarGeometry.Of(new Rect(10, 20, 60, 60), scroll, StyleOf(Page(";direction:rtl")));

        geometry.Vertical!.Value.Track.Should().Be(new Rect(12, 22, 6, 48));
        geometry.Vertical!.Value.Thumb.Should().Be(new Rect(12, 22, 6, 16));
        geometry.Horizontal!.Value.Track.Should().Be(new Rect(20, 72, 48, 6));
    }

    private static ScrollbarStyle StyleOf(string html)
    {
        var document = HtmlParser.Parse(html);
        var engine = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance) { ScrollState = new ScrollStateStore() };
        var root = engine.LayoutDocument(document, new LayoutSize(100, 80));
        return ScrollbarStyle.ForElement(Find(root, document.GetElementById("sc")!)!.Style!)!;
    }

    private static Starling.Layout.Box.Box? Find(Starling.Layout.Box.Box box, Element element)
    {
        if (ReferenceEquals(box.Element, element))
        {
            return box;
        }

        foreach (var child in box.Children)
        {
            if (Find(child, element) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
