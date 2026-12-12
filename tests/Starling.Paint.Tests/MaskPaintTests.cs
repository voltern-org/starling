// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.Values;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using Starling.Spec;
using Starling.Css.PropertiesValues;
using LayoutSize = Starling.Layout.Size;
using LayoutRect = Starling.Layout.Rect;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Paint.Tests;

/// <summary>
/// CSS Masking 1 §6 — pixel probes of <see cref="PushMask"/> groups
/// rasterized through <see cref="VelloBackend"/>: alpha and luminance
/// masking, gradient mask sources, corner-radius clipping, and mask tiling.
/// </summary>
[TestClass]
public sealed class MaskPaintTests
{
    private static readonly CssColor Red = new(255, 0, 0);
    private static readonly CssColor Green = new(0, 200, 0);

    /// <summary>A red <paramref name="bounds"/> fill masked by <paramref name="mask"/>.</summary>
    private static RenderedBitmap RenderMasked(LayoutRect bounds, DecodedImage mask, BackgroundTiling tiling,
        CornerRadii radii = default, MaskModeKind mode = MaskModeKind.MatchSource)
        => RenderMasked(bounds, new BackgroundTileImage.Raster(mask), tiling, radii, mode);

    private static RenderedBitmap RenderMasked(LayoutRect bounds, BackgroundTileImage mask, BackgroundTiling tiling,
        CornerRadii radii = default, MaskModeKind mode = MaskModeKind.MatchSource)
    {
        var list = new PaintList();
        list.Add(new PushMask(bounds, radii, new MaskSource.Tiled(mask, tiling), mode));
        list.Add(new FillRect(bounds, Red, FillRectPixelAlignment.Preserve));
        list.Add(PopMask.Instance);
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        return backend.Render(list, new LayoutSize(bounds.Right, bounds.Bottom));
    }

    /// <summary>One <paramref name="width"/> x <paramref name="height"/> tile at the origin.</summary>
    private static BackgroundTiling Once(double width, double height)
        => new(BackgroundTileAxis.Single(0, width), BackgroundTileAxis.Single(0, height));

    private static RenderedBitmap RenderHtml(string body, int width, int height)
    {
        var document = HtmlParser.Parse($"""<body style="margin:0">{body}</body>""");
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance).LayoutDocument(document, new LayoutSize(width, height));
        var list = new DisplayListBuilder().Build(root);
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        return backend.Render(list, new LayoutSize(width, height));
    }

    /// <summary>A width×height RGBA8888 mask whose left half is opaque white and
    /// right half is fully transparent.</summary>
    private static DecodedImage LeftOpaqueRightTransparentMask(int width, int height)
    {
        var buf = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                buf[i + 0] = 255; // R
                buf[i + 1] = 255; // G
                buf[i + 2] = 255; // B
                buf[i + 3] = (byte)(x < width / 2 ? 255 : 0); // A: opaque left, clear right
            }
        }
        return DecodedImage.FromBuffer(width, height, buf);
    }

    [TestMethod]
    public void Mask_keeps_background_where_opaque_and_removes_it_where_transparent()
    {
        using var mask = LeftOpaqueRightTransparentMask(100, 100);

        // Canvas clears to opaque white; the red background should remain only on
        // the masked (left) half.
        using var bmp = RenderMasked(new LayoutRect(0, 0, 100, 100), mask, Once(100, 100));

        var (lr, lg, lb, _) = bmp.GetPixel(25, 50); // mask opaque → red survives
        var (rr, rg, rb, _) = bmp.GetPixel(75, 50); // mask transparent → white

        lr.Should().BeGreaterThan(200, "the masked (opaque) half keeps the red background");
        lg.Should().BeLessThan(60);
        lb.Should().BeLessThan(60);

        rr.Should().BeGreaterThan(200, "the unmasked (transparent) half is the white canvas");
        rg.Should().BeGreaterThan(200);
        rb.Should().BeGreaterThan(200);
    }

    [TestMethod]
    public void Mask_repeat_tiles_a_small_mask_across_the_box()
    {
        // A 10px-wide mask, left half opaque, tiled across a 100px box: every
        // 10px column repeats opaque(0..5)/clear(5..10). Probe a tile far from
        // the origin to prove tiling reached it.
        using var mask = LeftOpaqueRightTransparentMask(10, 10);
        var tiling = new BackgroundTiling(new BackgroundTileAxis(0, 10, 10, repeats: true), new BackgroundTileAxis(0, 10, 10, repeats: true));
        using var bmp = RenderMasked(new LayoutRect(0, 0, 100, 100), mask, tiling);

        // Tile starting at x=80: opaque 80..85 (red), transparent 85..90 (white).
        var (or, _, ob, _) = bmp.GetPixel(82, 50);
        var (tr, tg, tb, _) = bmp.GetPixel(87, 50);

        or.Should().BeGreaterThan(200, "the opaque part of a far tile keeps red");
        ob.Should().BeLessThan(60);

        tr.Should().BeGreaterThan(200, "the clear part of a far tile shows white");
        tg.Should().BeGreaterThan(200);
        tb.Should().BeGreaterThan(200);
    }

    // ---- Fix #1: corner radii clipping ----------------------------------------

    /// <summary>
    /// A red 100×100 box with a fully-opaque mask and a 50px border-radius should
    /// be clipped to a circle: the centre is red, but the four corners (which lie
    /// outside the rounded shape) must show the white canvas.
    /// </summary>
    [TestMethod]
    public void Mask_with_border_radius_clips_corners_to_rounded_shape()
    {
        // Fully-opaque white mask so the full fill survives — only radii matter.
        var buf = new byte[100 * 100 * 4];
        for (var i = 0; i < buf.Length; i += 4)
        {
            buf[i] = buf[i + 1] = buf[i + 2] = buf[i + 3] = 255;
        }

        using var mask = DecodedImage.FromBuffer(100, 100, buf);

        // 50px uniform radius on a 100px box → circle.
        var radii = CornerRadii.Uniform(50, 50, 50, 50);
        using var bmp = RenderMasked(new LayoutRect(0, 0, 100, 100), mask, Once(100, 100), radii);

        // Centre: inside the circle → red.
        var (cr, cg, cb, _) = bmp.GetPixel(50, 50);
        cr.Should().BeGreaterThan(200, "the circle centre is inside the clip radius and should be red");
        cg.Should().BeLessThan(60);
        cb.Should().BeLessThan(60);

        // Corner (2,2): outside the circle → white canvas.
        var (xr, xg, xb, _) = bmp.GetPixel(2, 2);
        xr.Should().BeGreaterThan(200, "the top-left corner lies outside the rounded clip and should be white");
        xg.Should().BeGreaterThan(200);
        xb.Should().BeGreaterThan(200);
    }

    // ---- Fix #3: luminance vs alpha mask-mode ---------------------------------

    /// <summary>
    /// A pure-white mask in alpha mode should let the full red background through
    /// (alpha=255 → full opacity). The same mask in luminance mode should also pass
    /// because white has luminance ≈ 1.0. Then a pure-black mask in luminance mode
    /// should block the red because black has luminance = 0.
    /// Alpha mask with pure-white: red survives; luminance mask with pure-black: blocked.
    /// </summary>
    [TestMethod]
    public void Luminance_mask_black_blocks_alpha_mask_white_passes()
    {
        // White mask: alpha=255 everywhere (all opaque), colour=white (luma≈1).
        var whiteBuf = new byte[40 * 40 * 4];
        for (var i = 0; i < whiteBuf.Length; i += 4)
        {
            whiteBuf[i] = whiteBuf[i + 1] = whiteBuf[i + 2] = whiteBuf[i + 3] = 255;
        }

        using var whiteMask = DecodedImage.FromBuffer(40, 40, whiteBuf);

        // Black mask: alpha=255 everywhere (fully opaque), colour=black (luma=0).
        var blackBuf = new byte[40 * 40 * 4];
        for (var i = 0; i < blackBuf.Length; i += 4)
        {
            blackBuf[i] = 0;   // R
            blackBuf[i + 1] = 0; // G
            blackBuf[i + 2] = 0; // B
            blackBuf[i + 3] = 255; // A
        }
        using var blackMask = DecodedImage.FromBuffer(40, 40, blackBuf);

        // Alpha mode + white mask → red survives.
        {
            using var bmp = RenderMasked(new LayoutRect(0, 0, 40, 40), whiteMask, Once(40, 40), mode: MaskModeKind.Alpha);
            var (r, g, b, _) = bmp.GetPixel(20, 20);
            r.Should().BeGreaterThan(200, "alpha mode + white mask = full opacity; red should show");
            g.Should().BeLessThan(60);
            b.Should().BeLessThan(60);
        }

        // Luminance mode + black mask → blocked (luma=0 → no fill; canvas stays white).
        {
            using var bmp = RenderMasked(new LayoutRect(0, 0, 40, 40), blackMask, Once(40, 40), mode: MaskModeKind.Luminance);
            var (r, g, b, _) = bmp.GetPixel(20, 20);
            r.Should().BeGreaterThan(200, "luminance mode + black mask = luma=0; canvas white should show");
            g.Should().BeGreaterThan(200);
            b.Should().BeGreaterThan(200);
        }
    }

    /// <summary>
    /// Luminance mode with a white mask and luminance mode with a white mask both
    /// produce a red result (luma=1 → full opacity). This confirms the alpha-mode
    /// and luminance-mode code paths differ and both work for the pass-through case.
    /// </summary>
    [TestMethod]
    public void Luminance_mask_white_passes_same_as_alpha()
    {
        var whiteBuf = new byte[40 * 40 * 4];
        for (var i = 0; i < whiteBuf.Length; i += 4)
        {
            whiteBuf[i] = whiteBuf[i + 1] = whiteBuf[i + 2] = whiteBuf[i + 3] = 255;
        }

        using var whiteMask = DecodedImage.FromBuffer(40, 40, whiteBuf);

        using var bmpAlpha = RenderMasked(new LayoutRect(0, 0, 40, 40), whiteMask, Once(40, 40), mode: MaskModeKind.Alpha);
        using var bmpLuma = RenderMasked(new LayoutRect(0, 0, 40, 40), whiteMask, Once(40, 40), mode: MaskModeKind.Luminance);

        var (ar, ag, ab, _) = bmpAlpha.GetPixel(20, 20);
        var (lr, lg, lb, _) = bmpLuma.GetPixel(20, 20);

        ar.Should().BeGreaterThan(200, "alpha + white mask: red passes");
        lr.Should().BeGreaterThan(200, "luminance + white mask: luma=1 so red passes");
    }

    // ---- Fix #4: gradient mask sources ----------------------------------------

    /// <summary>
    /// A linear-gradient mask from fully-opaque on the left to fully-transparent
    /// on the right: the red background should be bright on the left and fade
    /// (near-white on the canvas) on the right.
    /// </summary>
    [TestMethod]
    public void Gradient_mask_fades_background_left_to_right()
    {
        // linear-gradient(to right, black 0%, transparent 100%) used as mask.
        // black stops: alpha is set via colour stop alpha.
        // We need opaque-to-transparent; use CssColor(0,0,0,255) → CssColor(0,0,0,0).
        var maskGradient = new CssGradient(
            CssGradientKind.Linear,
            Repeating: false,
            new[]
            {
                new CssColorStop(new CssColor(0, 0, 0, 255)),  // opaque
                new CssColorStop(new CssColor(0, 0, 0, 0)),   // transparent
            },
            Line: CssGradientLine.FromAngle(90)); // to right

        using var bmp = RenderMasked(new LayoutRect(0, 0, 100, 40), new BackgroundTileImage.Gradient(maskGradient), Once(100, 40));

        // Left side: mask is opaque → red survives.
        var (lr, lg, lb, _) = bmp.GetPixel(5, 20);
        // Right side: mask is transparent → canvas white shows.
        var (rr, rg, rb, _) = bmp.GetPixel(95, 20);

        lr.Should().BeGreaterThan(200, "left side of gradient mask is opaque; red background should show");
        lg.Should().BeLessThan(80, "left side of gradient mask is opaque; should be red not white");

        // The right side is mostly transparent, so the white canvas dominates.
        rg.Should().BeGreaterThan(150, "right side of gradient mask is transparent; white canvas shows through");
        rb.Should().BeGreaterThan(150, "right side of gradient mask is transparent; white canvas shows through");
    }

    // ---- Fix #2: whole-element masking (PushMask / PopMask) -------------------

    /// <summary>
    /// A PushMask / PopMask bracket containing both a FillRect (background) and a
    /// FillRect (simulated border) should mask the full group. The left half of the
    /// box is red background and green "border" (both FillRects); the right half
    /// should be masked out. After masking, the left half shows content; the right
    /// half shows the white canvas.
    /// </summary>
    [TestMethod]
    public void PushMask_masks_full_element_group_including_border()
    {
        using var mask = LeftOpaqueRightTransparentMask(100, 100);
        var bounds = new LayoutRect(0, 0, 100, 100);

        var list = new PaintList();
        list.Add(new PushMask(bounds, CornerRadii.None, new MaskSource.Tiled(new BackgroundTileImage.Raster(mask), Once(100, 100)), MaskModeKind.MatchSource));
        // Background fill: red
        list.Add(new FillRect(bounds, Red, FillRectPixelAlignment.Preserve));
        // Simulated "border" fill (green, top strip) — should also be masked.
        list.Add(new FillRect(new LayoutRect(0, 0, 100, 5), Green, FillRectPixelAlignment.Preserve));
        list.Add(PopMask.Instance);

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(100, 100));

        // Left half (mask opaque) — both red background and green border should show.
        // The "border" strip at y=2: should be greenish on the left.
        var (lr, lg, lb, _) = bmp.GetPixel(25, 50); // mid-height, left of mask → red
        lr.Should().BeGreaterThan(200, "the left half of the masked group should show the red background");
        lg.Should().BeLessThan(60, "left half red background — green channel should be low");

        // Right half (mask transparent) — canvas white.
        var (rr, rg, rb, _) = bmp.GetPixel(75, 50);
        rr.Should().BeGreaterThan(200, "the right half is masked out; white canvas shows");
        rg.Should().BeGreaterThan(200);
        rb.Should().BeGreaterThan(200);

        // Top-left corner of the "border" strip (left half, green) should be greenish.
        var (br, bg2, bb, _) = bmp.GetPixel(10, 2); // green border strip, left half
        bg2.Should().BeGreaterThan(100, "the top-left of the green border strip should be green (masked group includes border)");
        bb.Should().BeLessThan(100);
    }

    /// <summary>
    /// A layout-sized mask tile (200,000 px square) must not size an
    /// allocation. The opaque no-repeat tile starts at x = 40, so the group
    /// shows from there and stays masked out to its left.
    /// </summary>
    [TestMethod]
    public void Oversized_mask_tile_paints_its_visible_part()
    {
        var buf = new byte[4 * 4 * 4];
        Array.Fill(buf, (byte)255);
        using var mask = DecodedImage.FromBuffer(4, 4, buf);
        var bounds = new LayoutRect(0, 0, 100, 100);

        var list = new PaintList();
        var tiling = new BackgroundTiling(BackgroundTileAxis.Single(40, 200_000), BackgroundTileAxis.Single(0, 200_000));
        list.Add(new PushMask(bounds, CornerRadii.None, new MaskSource.Tiled(new BackgroundTileImage.Raster(mask), tiling), MaskModeKind.MatchSource));
        list.Add(new FillRect(bounds, Red, FillRectPixelAlignment.Preserve));
        list.Add(PopMask.Instance);

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(100, 100));

        bmp.GetPixel(20, 50).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
        bmp.GetPixel(70, 50).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
    }

    // ---- mask-repeat space and round, through the display-list builder ------

    private const string HalfMask = "mask-image: linear-gradient(90deg, black 50%, transparent 50%); mask-size: 10px 10px";

    /// <summary>
    /// mask-repeat: space fits whole tiles with the first and last at the box
    /// edges. Two 10px tiles fit in 25px with one 5px gap: tiles at 0 and 15,
    /// each opaque on its left half.
    /// </summary>
    [TestMethod]
    [Spec("css-masking-1", "https://www.w3.org/TR/css-masking-1/#the-mask-repeat", section: "6.5")]
    public void Mask_repeat_space_places_tiles_with_even_gaps()
    {
        using var bmp = RenderHtml($"""<div style="width:25px; height:20px; background:red; {HalfMask}; mask-repeat: space"></div>""", 25, 20);

        bmp.GetPixel(2, 5).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255), "x=2 is in the opaque half of the first tile");
        bmp.GetPixel(7, 5).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255), "x=7 is in the clear half of the first tile");
        bmp.GetPixel(12, 5).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255), "x=12 is in the gap");
        bmp.GetPixel(17, 5).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255), "x=17 is in the opaque half of the second tile");
    }

    /// <summary>
    /// mask-repeat: round stretches the tile so a whole number fills the box:
    /// round(30 / 10) = 3 tiles of 10px in 30px, and round(25 / 10) = 2 tiles
    /// of 12.5px in 25px, opaque on their left halves.
    /// </summary>
    [TestMethod]
    [Spec("css-masking-1", "https://www.w3.org/TR/css-masking-1/#the-mask-repeat", section: "6.5")]
    public void Mask_repeat_round_stretches_tiles_to_fill_box()
    {
        using var bmp = RenderHtml($"""<div style="width:25px; height:20px; background:red; {HalfMask}; mask-repeat: round"></div>""", 25, 20);

        bmp.GetPixel(5, 5).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255), "x=5 is in the opaque half of the first 12.5px tile");
        bmp.GetPixel(8, 5).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255), "x=8 is in the clear half of the first tile");
        bmp.GetPixel(17, 5).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255), "x=17 is in the opaque half of the second tile");
        bmp.GetPixel(21, 5).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255), "x=21 is in the clear half of the second tile");
    }

    /// <summary>
    /// A gradient mask is an image without natural size: mask-size sizes it
    /// and mask-position places it, as for a background layer.
    /// </summary>
    [TestMethod]
    [Spec("css-masking-1", "https://www.w3.org/TR/css-masking-1/#the-mask-size", section: "6.7")]
    public void Gradient_mask_is_sized_and_positioned_like_a_background()
    {
        using var bmp = RenderHtml("""<div style="width:100px; height:40px; background:red; mask-image: linear-gradient(black, black); mask-size: 20px 20px; mask-position: 30px 10px; mask-repeat: no-repeat"></div>""", 100, 40);

        bmp.GetPixel(40, 20).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
        bmp.GetPixel(25, 20).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
        bmp.GetPixel(40, 35).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
    }
}
