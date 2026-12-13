// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Canvas;
using Starling.Common.Text;
using Starling.Common.Image;
using Starling.Paint.Canvas;
using Starling.Spec;

namespace Starling.Paint.Tests.Canvas;

/// <summary>
/// The CPU canvas rasterizer behind <c>CanvasRenderingContext2D</c>. Paths
/// arrive in device pixels; every check reads pixels back as straight RGBA.
/// </summary>
[TestClass]
public sealed class CanvasRasterizerTests
{
    private const string Html = "https://html.spec.whatwg.org/multipage/canvas.html";
    private const string Compositing = "https://drafts.fxtf.org/compositing/";

    private static readonly ImageSharpCanvasRasterizer Rasterizer = new(webFonts: null);

    private static CanvasDrawState State(CanvasCompositeOperation op = CanvasCompositeOperation.SourceOver, double alpha = 1) =>
        new(CanvasMatrix.Identity, alpha, op);

    private static CanvasPath Rect(double x, double y, double w, double h)
    {
        var path = new CanvasPath();
        path.MoveTo(x, y);
        path.LineTo(x + w, y);
        path.LineTo(x + w, y + h);
        path.LineTo(x, y + h);
        path.Close();
        return path;
    }

    private static CanvasSolidPaint Solid(byte r, byte g, byte b, double a = 1) => new(new CanvasColor(r, g, b, a));

    private static byte[] Pixel(ICanvasSurface surface, int x, int y)
    {
        var buffer = new byte[4];
        surface.ReadPixels(x, y, 1, 1, buffer);
        return buffer;
    }

    [TestMethod]
    [Spec("html", Html + "#dom-context-2d-fillrect", section: "4.12.5.1.14")]
    public void Pixel_aligned_fill_covers_exactly_its_pixels()
    {
        var surface = Rasterizer.CreateSurface(10, 10, opaque: false);

        surface.Fill(Rect(2, 3, 4, 5), CanvasFillRule.Nonzero, Solid(255, 0, 0), State());

        Pixel(surface, 2, 3).Should().Equal(255, 0, 0, 255);
        Pixel(surface, 5, 7).Should().Equal(255, 0, 0, 255);
        Pixel(surface, 1, 3).Should().Equal(0, 0, 0, 0);
        Pixel(surface, 6, 3).Should().Equal(0, 0, 0, 0);
        Pixel(surface, 2, 8).Should().Equal(0, 0, 0, 0);
    }

    [TestMethod]
    [Spec("compositing-1", Compositing + "#porterduffcompositingoperators_srcover", section: "9.1.4")]
    public void Source_over_blends_with_global_alpha()
    {
        var surface = Rasterizer.CreateSurface(4, 4, opaque: false);
        surface.Fill(Rect(0, 0, 4, 4), CanvasFillRule.Nonzero, Solid(0, 0, 255), State());

        surface.Fill(Rect(0, 0, 4, 4), CanvasFillRule.Nonzero, Solid(255, 0, 0), State(alpha: 0.5));

        // Exact up to one step of 8-bit rounding: 255 * 0.5 = 127.5.
        var pixel = Pixel(surface, 1, 1);
        pixel[0].Should().BeInRange(127, 128);
        pixel[1].Should().Be(0);
        pixel[2].Should().BeInRange(127, 128);
        pixel[3].Should().Be(255);
    }

    [TestMethod]
    [Spec("compositing-1", Compositing + "#porterduffcompositingoperators_src", section: "9.1.2")]
    public void Copy_clears_destination_outside_the_shape()
    {
        var surface = Rasterizer.CreateSurface(4, 4, opaque: false);
        surface.Fill(Rect(0, 0, 4, 4), CanvasFillRule.Nonzero, Solid(0, 255, 0), State());

        surface.Fill(Rect(0, 0, 2, 4), CanvasFillRule.Nonzero, Solid(255, 0, 0), State(CanvasCompositeOperation.Copy));

        Pixel(surface, 0, 0).Should().Equal(255, 0, 0, 255);
        Pixel(surface, 3, 0).Should().Equal(0, 0, 0, 0);
    }

    [TestMethod]
    [Spec("compositing-1", Compositing + "#blendingmultiply", section: "10.1.2")]
    public void Multiply_blends_opaque_colors()
    {
        var surface = Rasterizer.CreateSurface(2, 2, opaque: false);
        surface.Fill(Rect(0, 0, 2, 2), CanvasFillRule.Nonzero, Solid(255, 255, 0), State());

        surface.Fill(Rect(0, 0, 2, 2), CanvasFillRule.Nonzero, Solid(0, 255, 255), State(CanvasCompositeOperation.Multiply));

        Pixel(surface, 0, 0).Should().Equal(0, 255, 0, 255);
    }

    [TestMethod]
    [Spec("html", Html + "#dom-context-2d-clip", section: "4.12.5.1.15")]
    public void Clip_limits_later_fills()
    {
        var surface = Rasterizer.CreateSurface(8, 8, opaque: false);
        var clip = surface.IntersectClip(null, Rect(0, 0, 4, 8), CanvasFillRule.Nonzero);

        surface.Fill(Rect(0, 0, 8, 8), CanvasFillRule.Nonzero, Solid(0, 0, 255), State() with { Clip = clip });

        Pixel(surface, 1, 1).Should().Equal(0, 0, 255, 255);
        Pixel(surface, 5, 1).Should().Equal(0, 0, 0, 0);
    }

    [TestMethod]
    [Spec("html", Html + "#dom-context-2d-createlineargradient", section: "4.12.5.1.8")]
    public void Linear_gradient_interpolates_between_stops()
    {
        var surface = Rasterizer.CreateSurface(100, 1, opaque: false);
        var gradient = new CanvasLinearGradientPaint(0, 0, 100, 0,
            [new CanvasColorStop(0, new CanvasColor(0, 0, 0, 1)), new CanvasColorStop(1, new CanvasColor(255, 255, 255, 1))]);

        surface.Fill(Rect(0, 0, 100, 1), CanvasFillRule.Nonzero, gradient, State());

        // Pixel 49 samples at x = 49.5, so t = 0.495.
        Pixel(surface, 49, 0)[0].Should().BeInRange(125, 127);
        Pixel(surface, 0, 0)[0].Should().BeLessThan(3);
        Pixel(surface, 99, 0)[0].Should().BeGreaterThan(252);
    }

    [TestMethod]
    [Spec("html", Html + "#shadows", section: "4.12.5.1.19")]
    public void Offset_shadow_draws_beside_the_shape()
    {
        var surface = Rasterizer.CreateSurface(20, 10, opaque: false);

        surface.Fill(Rect(0, 0, 5, 5), CanvasFillRule.Nonzero, Solid(255, 0, 0),
            State() with { Shadow = new CanvasShadow(new CanvasColor(0, 0, 255, 1), 10, 0, 0) });

        Pixel(surface, 2, 2).Should().Equal(255, 0, 0, 255);
        Pixel(surface, 12, 2).Should().Equal(0, 0, 255, 255);
        Pixel(surface, 7, 2).Should().Equal(0, 0, 0, 0);
    }

    [TestMethod]
    [Spec("html", Html + "#dom-context-2d-ispointinstroke", section: "4.12.5.1.15")]
    public void Stroke_contains_points_within_half_the_line_width()
    {
        var path = new CanvasPath();
        path.MoveTo(0, 10);
        path.LineTo(100, 10);
        var style = new CanvasStrokeStyle(4, CanvasLineCap.Butt, CanvasLineJoin.Miter, 10);

        Rasterizer.StrokeContains(path, style, CanvasMatrix.Identity, 50, 11.5).Should().BeTrue();
        Rasterizer.StrokeContains(path, style, CanvasMatrix.Identity, 50, 13).Should().BeFalse();
        Rasterizer.StrokeContains(path, style, new CanvasMatrix(2, 0, 0, 2, 0, 0), 50, 13).Should().BeTrue("the line width scales with the transform");
    }

    [TestMethod]
    public void Written_pixels_read_back_unchanged()
    {
        var surface = Rasterizer.CreateSurface(3, 3, opaque: false);
        var before = surface.Snapshot();
        byte[] source = [10, 20, 30, 40, 50, 60, 70, 128];

        surface.WritePixels(1, 1, 2, 1, source, 8);

        before.Pixels.ToArray().Should().OnlyContain(b => b == 0);
        Pixel(surface, 1, 1).Should().Equal(10, 20, 30, 40);
        Pixel(surface, 2, 1).Should().Equal(50, 60, 70, 128);
        var outside = new byte[8];
        surface.ReadPixels(-1, 0, 2, 1, outside);
        outside.Should().OnlyContain(b => b == 0);
    }

    [TestMethod]
    [Spec("html", Html + "#dom-context-2d-drawimage", section: "4.12.5.1.16")]
    public void Nearest_neighbor_draw_image_scales_each_texel_to_a_block()
    {
        var surface = Rasterizer.CreateSurface(4, 4, opaque: false);
        var image = DecodedImage.FromBuffer(2, 1, [255, 0, 0, 255, 0, 0, 255, 255]);

        surface.DrawImage(image, new CanvasRect(0, 0, 2, 1), new CanvasRect(0, 0, 4, 4), State() with { ImageFilter = CanvasImageFilter.Nearest });

        Pixel(surface, 1, 3).Should().Equal(255, 0, 0, 255);
        Pixel(surface, 2, 0).Should().Equal(0, 0, 255, 255);
    }

    [TestMethod]
    public void Snapshot_is_stable_until_the_next_write()
    {
        var surface = Rasterizer.CreateSurface(2, 2, opaque: false);
        var first = surface.Snapshot();

        surface.Snapshot().Should().BeSameAs(first);
        using var reader = first.BorrowPixels();
        surface.Fill(Rect(0, 0, 1, 1), CanvasFillRule.Nonzero, Solid(1, 2, 3), State());
        var second = surface.Snapshot();

        second.Should().NotBeSameAs(first);
        second.Version.Should().Be(first.Version.Next());
        reader.Version.Should().Be(first.Version);
        reader.Pixels.Span[..4].ToArray().Should().Equal(0, 0, 0, 0);
        surface.ClearAll();
        second.Pixels.Span[..4].ToArray().Should().Equal(1, 2, 3, 255);
        surface.Snapshot().Version.Should().Be(second.Version.Next());
        Rasterizer.CreateSurface(2, 2, opaque: false).Snapshot().Version.SourceId.Should().NotBe(first.Version.SourceId);
    }

    [TestMethod]
    public void Png_encoding_starts_with_the_png_signature()
    {
        var surface = Rasterizer.CreateSurface(3, 2, opaque: false);

        var png = Rasterizer.Encode(surface.Snapshot(), CanvasImageFormat.Png, null);

        png.Take(8).Should().Equal(137, 80, 78, 71, 13, 10, 26, 10);
    }

    [TestMethod]
    [Spec("html", Html + "#dom-context-2d-measuretext", section: "4.12.5.1.10")]
    public void Measured_advance_grows_with_the_text()
    {
        var font = new CanvasFont(["sans-serif"], 20, FontSelection.Default);
        var options = new CanvasTextOptions(RightToLeft: false, LetterSpacing: 0, WordSpacing: 0, Kerning: true);

        var one = Rasterizer.MeasureText("W", font, options);
        var three = Rasterizer.MeasureText("WWW", font, options);

        one.Advance.Should().BeGreaterThan(5);
        three.Advance.Should().BeApproximately(one.Advance * 3, 0.5);
        one.FontAscent.Should().BeGreaterThan(one.InkAscent - 0.01);
        one.InkAscent.Should().BeGreaterThan(5);
    }

    [TestMethod]
    [Spec("html", Html + "#dom-context-2d-filltext", section: "4.12.5.1.10")]
    public void Fill_text_paints_glyph_ink()
    {
        var surface = Rasterizer.CreateSurface(40, 30, opaque: false);
        var run = new CanvasTextRun("H", new CanvasFont(["sans-serif"], 24, FontSelection.Default),
            new CanvasTextOptions(RightToLeft: false, LetterSpacing: 0, WordSpacing: 0, Kerning: true), 5, 25, 1);

        surface.FillText(run, Solid(0, 0, 0), State());

        var pixels = new byte[40 * 30 * 4];
        surface.ReadPixels(0, 0, 40, 30, pixels);
        var inked = 0;
        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] > 128)
            {
                inked++;
            }
        }

        inked.Should().BeGreaterThan(20);
        Pixel(surface, 39, 0).Should().Equal(0, 0, 0, 0);
    }

    [TestMethod]
    [Spec("html", Html + "#dom-context-2d-fillrect", section: "4.12.5.1.13")]
    public void A_full_surface_fill_allocates_far_less_than_the_bitmap()
    {
        const int Side = 4096;
        var surface = Rasterizer.CreateSurface(Side, Side, opaque: false);
        surface.Fill(Rect(0, 0, 1, 1), CanvasFillRule.Nonzero, Solid(0, 0, 0), State());

        var before = GC.GetAllocatedBytesForCurrentThread();
        surface.Fill(Rect(0, 0, Side, Side), CanvasFillRule.Nonzero, Solid(255, 0, 0), State());
        var plain = GC.GetAllocatedBytesForCurrentThread() - before;

        before = GC.GetAllocatedBytesForCurrentThread();
        surface.Fill(Rect(0, 0, Side, Side), CanvasFillRule.Nonzero, Solid(0, 255, 0),
            State() with { Shadow = new CanvasShadow(new CanvasColor(0, 0, 255, 1), 3, 3, 8) });
        var shadowed = GC.GetAllocatedBytesForCurrentThread() - before;

        Pixel(surface, Side - 1, Side - 1).Should().Equal(0, 255, 0, 255);
        // The bitmap itself is 64 MiB. A fill holds one byte of coverage per
        // pixel, and a shadow adds a byte mask and the blur's scratch copy.
        plain.Should().BeLessThan(24L << 20);
        shadowed.Should().BeLessThan(64L << 20);
    }
}
