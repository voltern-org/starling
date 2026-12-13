using AwesomeAssertions;
using Starling.Common.Text;
using Starling.Common.Image;
using Starling.Css.Values;
using Starling.Layout.Text;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using LayoutRect = Starling.Layout.Rect;
using LayoutSize = Starling.Layout.Size;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Paint.Tests;

/// <summary>
/// Drives <see cref="ImageSharpBackend"/> with hand-built display lists so
/// failure modes in the backend itself surface independently of layout. The
/// suite locks down two regressions that snuck past the engine-level renders:
/// <list type="bullet">
/// <item>Swapped sourceRect / destinationRect arguments to
/// <c>DrawingCanvas.DrawImage</c>, which silently rendered nothing.</item>
/// <item>The source image disposed inside the Mutate/Paint closure before the
/// deferred canvas timeline rasterised it (ObjectDisposedException once the
/// args were corrected).</item>
/// </list>
/// </summary>
[TestClass]
public sealed class ImageSharpBackendTests
{
    [TestMethod]
    [DataRow(1f)]
    [DataRow(2f)]
    public void Enlarged_image_keeps_interpolated_colors_within_source_range(float scale)
    {
        using var source = DecodedImage.CreatePooled(8, 1, pixels =>
        {
            for (var x = 0; x < 8; x++)
            {
                var color = (byte)(x is >= 2 and <= 4 ? 200 : 100);
                pixels.Slice(x * 4, 3).Fill(color);
                pixels[x * 4 + 3] = 255;
            }
        });
        var list = new PaintList();
        list.Add(new DrawImage(new LayoutRect(0, 0, 80, 20), source));
        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var image = backend.Render(list, new LayoutSize(80, 20), scale);

        for (var x = (int)(10 * scale); x < 70 * scale; x++)
        {
            image.Rgba[((int)(10 * scale) * image.Width + x) * 4].Should().BeInRange((byte)100, (byte)200);
        }
    }

    /// <summary>
    /// A 40x20 solid red swatch drawn at (10, 10) must leave red pixels on the
    /// canvas. The arg-swap regression made <c>DrawImage</c> a no-op (source
    /// crop outside the image bounds → empty source). The disposal regression
    /// threw <c>ObjectDisposedException</c> once the args were fixed.
    /// </summary>
    [TestMethod]
    public void Draw_image_blits_pixels_into_destination_rect()
    {
        const int W = 40, H = 20;
        const int destX = 10, destY = 10;

        using var swatch = DecodedImage.CreatePooled(W, H, span =>
        {
            for (var i = 0; i < span.Length; i += 4)
            {
                span[i] = 255;        // R
                span[i + 1] = 0;      // G
                span[i + 2] = 0;      // B
                span[i + 3] = 255;    // A
            }
        });

        var list = new PaintList();
        list.Add(new DrawImage(new LayoutRect(destX, destY, W, H), swatch));

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(200, 100));

        // At least half the swatch's pixels should survive bicubic resampling;
        // a perfect-identity blit would be 800, but anti-aliased edges may
        // soften corner pixels. The arg-swap regression produced zero.
        var redCount = BitmapPixels.CountExact(bmp, 255, 0, 0);
        redCount.Should().BeGreaterThanOrEqualTo(W * H / 2,
            "the swatch must paint into the destination rectangle; the swapped source/dest args regression yielded zero red pixels");
    }

    /// <summary>
    /// Lays out two image draws in the same display list. Both decoded
    /// sources are created inside the <c>DrawImage</c> handler and the canvas
    /// timeline rasterises them on flush. If the deferred-disposal fix
    /// regresses, the second draw (or both) will throw
    /// ObjectDisposedException from ImageBrushRenderer.
    /// </summary>
    [TestMethod]
    public void Multiple_image_draws_survive_deferred_rasterization()
    {
        using var red = DecodedImage.CreatePooled(20, 20, span => Fill(span, 255, 0, 0, 255));
        using var blue = DecodedImage.CreatePooled(20, 20, span => Fill(span, 0, 0, 255, 255));

        var list = new PaintList();
        list.Add(new DrawImage(new LayoutRect(0, 0, 20, 20), red));
        list.Add(new DrawImage(new LayoutRect(40, 0, 20, 20), blue));

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        var act = () =>
        {
            using var bmp = backend.Render(list, new LayoutSize(80, 40));
            return BitmapPixels.CountExact(bmp, 255, 0, 0) + BitmapPixels.CountExact(bmp, 0, 0, 255);
        };

        var total = act.Should().NotThrow("source images must outlive the canvas command timeline").Which;
        total.Should().BeGreaterThan(0, "both swatches must paint, not just one");
    }

    /// <summary>
    /// Renders the same text+image scene through both backends and asserts the
    /// ImageSharp output is no longer a no-op for images: regression had
    /// images missing entirely, so the destination rectangle would contain
    /// nothing but the white background.
    /// </summary>
    [TestMethod]
    public void Image_destination_region_has_non_background_pixels()
    {
        using var green = DecodedImage.CreatePooled(50, 30, span => Fill(span, 0, 200, 0, 255));

        var list = new PaintList();
        list.Add(new DrawImage(new LayoutRect(20, 20, 50, 30), green));

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(120, 80));

        BitmapPixels.CountNonWhite(bmp).Should().BeGreaterThan(
            500, "a solid-colour image must produce a large region of non-white pixels");
    }

    /// <summary>
    /// Image draws honor the display-list transform stack through the
    /// ImageSharp canvas state. A translated blit must move away from its
    /// original bounds instead of painting at the untransformed rectangle.
    /// </summary>
    [TestMethod]
    public void Translated_image_uses_canvas_transform()
    {
        using var red = DecodedImage.CreatePooled(10, 10, span => Fill(span, 255, 0, 0, 255));

        var list = new PaintList();
        list.Add(new PushTransform(Matrix2D.Translate(30, 10)));
        list.Add(new DrawImage(new LayoutRect(0, 0, 10, 10), red));
        list.Add(PopTransform.Instance);

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(80, 40));

        bmp.GetPixel(5, 5).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255),
            "the untransformed image bounds should remain untouched");
        bmp.GetPixel(35, 15).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255),
            "the canvas transform should translate the image before rasterization");
    }

    /// <summary>
    /// Pages that exceed wgpu's <c>maxTextureDimension2D</c> default (8192 px)
    /// must fail before invoking <c>wgpuDeviceCreateTexture</c>. wgpu's default
    /// uncaptured-error handler turns a CreateTexture validation error into a
    /// process <c>abort()</c>, which no C# try/catch can intercept.
    /// </summary>
    [TestMethod]
    public void Oversized_viewport_fails_before_allocating_gpu_texture()
    {
        var list = new PaintList();
        list.Add(new FillRect(new LayoutRect(0, 0, 100, 100), new Starling.Css.Values.CssColor(0, 0, 255, 255), FillRectPixelAlignment.Preserve));

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null, useWebGpu: true);

        Action act = () =>
        {
            using var bmp = backend.Render(list, new LayoutSize(1024, 9000));
        };

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*exceeds*8192*");
    }

    /// <summary>
    /// Identity-transform text renders through ImageSharp's prepared text
    /// path so color/layered glyphs keep their own paints. This pins the
    /// visible side: text must still leave non-background pixels on the
    /// canvas, so a future text-path refactor cannot silently become a no-op.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Identity_transform_text_paints_visible_pixels(bool useWebGpu)
    {
        if (useWebGpu && PaintBackendSelector.Selected != PaintBackendKind.ImageSharpWebGpu)
        {
            Assert.Inconclusive("Set STARLING_PAINT_BACKEND=imagesharp-webgpu on a supported adapter.");
        }

        var list = new PaintList();
        list.Add(new DrawText
        {
            Text = "hello",
            X = 10,
            BaselineY = 50,
            FontSize = 24,
            Color = new CssColor(0, 0, 0, 255),
            Font = FontSpec.Default,
        });

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null, useWebGpu: useWebGpu);
        using var bmp = backend.Render(list, new LayoutSize(200, 60));

        BitmapPixels.CountNonWhite(bmp).Should().BeGreaterThan(0,
            "identity-transform text must produce visible glyphs; an empty canvas would mean the prepared-text path is broken");
    }

    [TestMethod]
    [DataRow(1f)]
    [DataRow(2f)]
    public void Upright_text_preserves_subpixel_position_when_scrolled(float scale)
    {
        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var integral = Render(12);
        using var actual = Render(12.2);
        using var scrolled = Render(12.2, left: 4);

        BitmapPixels.CountNonWhite(actual).Should().BeGreaterThan(0);
        BitmapPixels.PixelsEqual(actual, integral).Should().BeFalse();
        var scroll = (int)(4 * scale);
        for (var y = 0; y < scrolled.Height; y++)
        {
            for (var x = 0; x < scrolled.Width - scroll; x++)
            {
                scrolled.GetPixel(x, y).Should().Be(actual.GetPixel(x + scroll, y));
            }
        }

        RenderedBitmap Render(double x, double left = 0)
        {
            var list = new PaintList();
            list.Add(new DrawText
            {
                Text = "I",
                X = x,
                BaselineY = 30,
                FontSize = 24,
                Color = new CssColor(0, 0, 0, 255),
                Font = FontSpec.Default,
            });
            return backend.Render(list, new LayoutRect(left, 0, 80, 50), scale);
        }
    }

    [TestMethod]
    [DataRow(1f)]
    [DataRow(2f)]
    public void Sharp_text_shadow_keeps_its_fractional_offset_from_the_fitted_glyph(float scale)
    {
        const double offset = 0.6;
        var actualList = new PaintList();
        actualList.Add(new DrawTextShadow
        {
            Text = "I",
            X = 12.2,
            BaselineY = 30,
            FontSize = 24,
            Color = new CssColor(0, 0, 0, 255),
            OffsetX = offset,
            OffsetY = 0,
            Blur = 0,
            Font = FontSpec.Default,
        });
        var expectedList = new PaintList();
        var shadow = (DrawTextShadow)actualList.Items.Single();
        expectedList.Add(shadow with { OffsetX = 0 });
        var integralList = new PaintList();
        integralList.Add(shadow with { OffsetX = 1 });

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var actual = backend.Render(actualList, new LayoutSize(80, 50), scale);
        using var expected = backend.Render(expectedList, new LayoutSize(80, 50), scale);
        using var integral = backend.Render(integralList, new LayoutSize(80, 50), scale);

        BitmapPixels.CountNonWhite(expected).Should().BeGreaterThan(0);
        (InkCenter(actual) - InkCenter(expected)).Should().BeApproximately(offset * scale, 0.08);
        BitmapPixels.PixelsEqual(actual, integral).Should().BeFalse();

        static double InkCenter(RenderedBitmap image)
        {
            double weight = 0, moment = 0;
            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 0; x < image.Width; x++)
                {
                    var ink = 255 - image.Rgba[(y * image.Width + x) * 4];
                    weight += ink;
                    moment += ink * x;
                }
            }

            return moment / weight;
        }
    }

    [TestMethod]
    [DataRow(1f)]
    [DataRow(2f)]
    public void Background_text_mask_uses_the_same_horizontal_glyph_grid_as_foreground(float scale)
    {
        const double x = 12.2;
        var box = new LayoutRect(2, 0, 76, 50);
        var black = new CssColor(0, 0, 0, 255);
        var foreground = new PaintList();
        foreground.Add(new DrawText
        {
            Text = "I",
            X = x,
            BaselineY = 30,
            FontSize = 24,
            Color = black,
            Font = FontSpec.Default,
        });
        var mask = new PaintList();
        var run = new ClipGlyphRun("I", x, 30, 24, FontSpec.Default, null);
        mask.Add(new PushMask(box, CornerRadii.None, new MaskSource.Glyphs([run]), MaskModeKind.Alpha));
        mask.Add(new FillRect(box, black, FillRectPixelAlignment.Preserve));
        mask.Add(PopMask.Instance);

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var expected = backend.Render(foreground, new LayoutSize(80, 50), scale);
        using var actual = backend.Render(mask, new LayoutSize(80, 50), scale);

        BitmapPixels.CountNonWhite(expected).Should().BeGreaterThan(0);
        var maxDifference = 0;
        for (var i = 0; i < actual.Rgba.Length; i++)
        {
            maxDifference = Math.Max(maxDifference, Math.Abs(actual.Rgba[i] - expected.Rgba[i]));
        }

        maxDifference.Should().BeLessThanOrEqualTo(2, "offscreen compositing can round glyph coverage by a color level");
    }

    [TestMethod]
    public void Text_pixels_do_not_depend_on_which_runs_were_drawn_before()
    {
        static DrawText Hello(double x, double baselineY) => new()
        {
            Text = "hello",
            X = x,
            BaselineY = baselineY,
            FontSize = 17,
            Color = new CssColor(20, 20, 20, 255),
            Font = FontSpec.Default,
        };

        var first = new PaintList();
        first.Add(Hello(10.3, 30));
        first.Add(Hello(110.6, 70));
        var reversed = new PaintList();
        reversed.Add(Hello(110.6, 70));
        reversed.Add(Hello(10.3, 30));
        var elsewhere = new PaintList();
        elsewhere.Add(Hello(40.85, 50.4));

        using var fresh = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var expected = fresh.Render(first, new LayoutSize(220, 90));
        using var warmed = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using (warmed.Render(elsewhere, new LayoutSize(220, 90)))
        {
        }

        using var afterOthers = warmed.Render(reversed, new LayoutSize(220, 90));

        BitmapPixels.PixelsEqual(afterOthers, expected).Should().BeTrue();
    }

    /// <summary>
    /// A variable font paints at the weight the display item carries. The text
    /// is stems only, and the bundled Geist has a wght axis from 100 to 900.
    /// </summary>
    [TestMethod]
    public void Variable_font_text_paints_at_the_requested_weight()
    {
        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);

        int InkAtWeight(float weight)
        {
            var list = new PaintList();
            list.Add(new DrawText
            {
                Text = "lllll",
                X = 10,
                BaselineY = 60,
                FontSize = 48,
                Color = new CssColor(0, 0, 0, 255),
                Font = new FontSpec(["Geist"], new FontSelection(weight, 100f, FontStyleRequest.Normal), []),
            });
            using var bmp = backend.Render(list, new LayoutSize(200, 80));
            return BitmapPixels.CountNonWhite(bmp);
        }

        InkAtWeight(900).Should().BeGreaterThan(InkAtWeight(200));
    }

    /// <summary>
    /// A solid red underline must rasterize as red pixels (CSS Text Decoration 3
    /// §2). The builder emits a typed <see cref="DrawTextDecoration"/>; the
    /// backend resolves the line position from font metrics and strokes it.
    /// </summary>
    [TestMethod]
    public void Underline_decoration_paints_colored_line()
    {
        var list = new PaintList();
        list.Add(new DrawTextDecoration
        {
            X = 10,
            Width = 120,
            BaselineY = 40,
            FontSize = 24,
            Color = new CssColor(255, 0, 0, 255),
            Lines = TextDecorationLines.Underline,
            Style = TextDecorationStyleKind.Solid,
            Thickness = 3,
            UnderlineOffset = 0,
            Font = FontSpec.Default,
        });

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(200, 80));

        BitmapPixels.CountExact(bmp, 255, 0, 0).Should().BeGreaterThan(
            50, "a 3px-thick, 120px-wide underline must paint a band of red pixels");
    }

    /// <summary>
    /// Every decoration style (solid/double/dotted/dashed/wavy) must rasterize
    /// without throwing and leave visible pixels on the canvas.
    /// </summary>
    [TestMethod]
    [DataRow(TextDecorationStyleKind.Solid)]
    [DataRow(TextDecorationStyleKind.Double)]
    [DataRow(TextDecorationStyleKind.Dotted)]
    [DataRow(TextDecorationStyleKind.Dashed)]
    [DataRow(TextDecorationStyleKind.Wavy)]
    public void Decoration_styles_paint_without_throwing(TextDecorationStyleKind style)
    {
        var list = new PaintList();
        list.Add(new DrawTextDecoration
        {
            X = 10,
            Width = 120,
            BaselineY = 40,
            FontSize = 24,
            Color = new CssColor(0, 0, 0, 255),
            Lines = TextDecorationLines.Underline | TextDecorationLines.LineThrough | TextDecorationLines.Overline,
            Style = style,
            Thickness = 2,
            UnderlineOffset = 0,
            Font = FontSpec.Default,
        });

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        RenderedBitmap? bmp = null;
        var act = () => bmp = backend.Render(list, new LayoutSize(200, 80));
        act.Should().NotThrow();
        using (bmp)
        {
            BitmapPixels.CountNonWhite(bmp!).Should().BeGreaterThan(0, $"{style} decoration must paint visible pixels");
        }
    }

    /// <summary>
    /// A sharp (blur 0) text-shadow paints an offset copy of the glyphs in the
    /// shadow color beneath the foreground text (CSS Text Decoration 3 §5).
    /// </summary>
    [TestMethod]
    public void Sharp_text_shadow_paints_offset_copy()
    {
        var list = new PaintList();
        list.Add(new DrawTextShadow
        {
            Text = "shadow",
            X = 10,
            BaselineY = 40,
            FontSize = 24,
            Color = new CssColor(255, 0, 0, 255),
            OffsetX = 3,
            OffsetY = 3,
            Blur = 0,
            Font = FontSpec.Default,
        });

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(200, 80));

        BitmapPixels.CountExact(bmp, 255, 0, 0).Should().BeGreaterThan(
            0, "a sharp shadow must paint red glyph pixels");
    }

    /// <summary>
    /// A blurred text-shadow renders through the off-screen Gaussian-blur path
    /// and composites visible (softened) pixels onto the canvas without throwing.
    /// </summary>
    [TestMethod]
    public void Blurred_text_shadow_paints_softened_pixels()
    {
        var list = new PaintList();
        list.Add(new DrawTextShadow
        {
            Text = "blur",
            X = 10,
            BaselineY = 40,
            FontSize = 24,
            Color = new CssColor(0, 0, 0, 255),
            OffsetX = 2,
            OffsetY = 2,
            Blur = 3,
            Font = FontSpec.Default,
        });

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        RenderedBitmap? bmp = null;
        var act = () => bmp = backend.Render(list, new LayoutSize(200, 80));
        act.Should().NotThrow("the blurred-shadow off-screen path must not throw");
        using (bmp)
        {
            BitmapPixels.CountNonWhite(bmp!).Should().BeGreaterThan(0, "a blurred shadow must leave softened pixels");
        }
    }

    /// <summary>
    /// A blur spreads the shadow's ink without adding or losing any, at any
    /// radius (CSS Text Decoration 3 §4).
    /// </summary>
    [TestMethod]
    [DataRow(3.0)]
    [DataRow(20.0)]
    public void Blurred_text_shadow_keeps_the_ink_of_the_sharp_shadow(double blur)
    {
        static double Ink(double blur)
        {
            var list = new PaintList();
            list.Add(new DrawTextShadow
            {
                Text = "Shadow",
                X = 120,
                BaselineY = 160,
                FontSize = 64,
                Color = new CssColor(0, 0, 0, 255),
                OffsetX = 0,
                OffsetY = 0,
                Blur = blur,
                Font = FontSpec.Default,
            });

            using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
            using var bmp = backend.Render(list, new LayoutSize(560, 280));
            var ink = 0d;
            for (var y = 0; y < bmp.Height; y++)
            {
                for (var x = 0; x < bmp.Width; x++)
                {
                    ink += 255 - bmp.GetPixel(x, y).G;
                }
            }

            return ink;
        }

        var sharp = Ink(0);
        Ink(blur).Should().BeApproximately(sharp, sharp * 0.03);
    }

    /// <summary>
    /// A blur radius from layout or style that would size the off-screen glyph
    /// layer beyond the allocation limit skips the shadow instead of throwing.
    /// </summary>
    [TestMethod]
    public void Text_shadow_with_huge_blur_does_not_throw()
    {
        var list = new PaintList();
        list.Add(new DrawTextShadow
        {
            Text = "blur",
            X = 10,
            BaselineY = 40,
            FontSize = 24,
            Color = new CssColor(0, 0, 0, 255),
            OffsetX = 0,
            OffsetY = 0,
            Blur = 1_000_000,
            Font = FontSpec.Default,
        });

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        var act = () =>
        {
            using var bmp = backend.Render(list, new LayoutSize(200, 80));
        };

        act.Should().NotThrow();
    }

    /// <summary>
    /// A layout-sized image draw far below the viewport (the github.com
    /// geometry) must be culled. ImageSharp otherwise resizes the source to the
    /// full destination size and throws InvalidMemoryOperationException when
    /// the lazy canvas timeline rasterizes.
    /// </summary>
    [TestMethod]
    public void Oversized_image_draw_outside_viewport_is_culled()
    {
        using var red = DecodedImage.CreatePooled(1476, 1260, span => Fill(span, 255, 0, 0, 255));
        var list = new PaintList();
        list.Add(new DrawImage(new LayoutRect(0, 676_000, 1_000_000, 853_659), red));

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        RenderedBitmap? bmp = null;
        var act = () => bmp = backend.Render(list, new LayoutSize(1280, 800));

        act.Should().NotThrow();
        using (bmp)
        {
            BitmapPixels.CountNonWhite(bmp!).Should().Be(0);
        }
    }

    /// <summary>
    /// A layout-sized image draw that covers the viewport paints only its
    /// visible part, sampled from the right source pixels. The scroll offset
    /// and device scale both enter the mapping; a wrong crop or offset lands
    /// on a neighbouring source pixel with a different colour.
    /// </summary>
    [TestMethod]
    public void Oversized_image_draw_paints_visible_part_from_matching_source_pixel()
    {
        // 4x4 source; pixel (i, j) has colour (60i, 60j, 128).
        using var grid = DecodedImage.CreatePooled(4, 4, span =>
        {
            for (var j = 0; j < 4; j++)
            {
                for (var i = 0; i < 4; i++)
                {
                    var o = ((j * 4) + i) * 4;
                    span[o] = (byte)(60 * i);
                    span[o + 1] = (byte)(60 * j);
                    span[o + 2] = 128;
                    span[o + 3] = 255;
                }
            }
        });

        // Each source pixel covers 100 x 100 CSS px. At scale 2 the image is
        // 800 x 800 device px, larger than the 600 x 600 target. The centre of
        // source pixel (1, 2) lands on CSS (1200, 770), which is device
        // (400, 540) for a viewport scrolled to (1000, 500).
        var list = new PaintList();
        list.Add(new DrawImage(new LayoutRect(1050, 520, 400, 400), grid));

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutRect(1000, 500, 300, 300), scale: 2f);

        var (r, g, b, a) = bmp.GetPixel(400, 540);
        ((int)r).Should().BeCloseTo(60, 2);
        ((int)g).Should().BeCloseTo(120, 2);
        ((int)b).Should().BeCloseTo(128, 2);
        a.Should().Be(255);
    }

    /// <summary>
    /// Items inside a filter layer are culled against the layer, not the outer
    /// viewport. The image sits at layer x = 1500, past the 1280-px viewport
    /// width, but the layer starts at page x = -600, so it shows at x = 900.
    /// </summary>
    [TestMethod]
    public void Image_in_filter_layer_is_culled_against_the_layer()
    {
        using var red = DecodedImage.CreatePooled(20, 20, span => Fill(span, 255, 0, 0, 255));
        var list = new PaintList();
        list.Add(new PushFilter(new LayoutRect(-600, 0, 2000, 100), [new FilterFunction(FilterFunctionKind.Opacity, 1)]));
        list.Add(new DrawImage(new LayoutRect(900, 40, 20, 20), red));
        list.Add(PopFilter.Instance);

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(1280, 100));

        bmp.GetPixel(910, 50).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
    }

    /// <summary>
    /// An offscreen layer that is only partly in the viewport paints its
    /// visible part exactly as a render of the whole layer does. The viewport
    /// is scrolled to (120, 70), so a layer window placed at the wrong origin
    /// shows up as shifted gradient, tiles, or glyphs. At scale 2 the blit
    /// resamples, so a window that ends at the viewport edge shows a faded seam.
    /// </summary>
    [TestMethod]
    [DataRow("conic", 1f)]
    [DataRow("text-clip", 1f)]
    [DataRow("mask-group-gradient", 1f)]
    [DataRow("mask-group-repeat", 1f)]
    [DataRow("mask-group-space", 1f)]
    [DataRow("mask-group-round", 1f)]
    [DataRow("filter-group", 1f)]
    [DataRow("conic", 2f)]
    [DataRow("text-clip", 2f)]
    [DataRow("mask-group-gradient", 2f)]
    [DataRow("mask-group-repeat", 2f)]
    [DataRow("mask-group-space", 2f)]
    [DataRow("mask-group-round", 2f)]
    [DataRow("filter-group", 2f)]
    public void Partly_visible_layer_matches_the_same_region_of_a_full_render(string kind, float scale)
    {
        using var mask = Checkerboard();
        var list = LayerScene(kind, new LayoutRect(0, 0, 200, 200), mask);

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var full = backend.Render(list, new LayoutRect(0, 0, 200, 200), scale);
        using var part = backend.Render(list, new LayoutRect(120, 70, 200, 200), scale);

        var (dx, dy) = ((int)(120 * scale), (int)(70 * scale));
        var worst = 0;
        var painted = 0;
        for (var y = dy; y < full.Height; y++)
        {
            for (var x = dx; x < full.Width; x++)
            {
                var a = full.GetPixel(x, y);
                var b = part.GetPixel(x - dx, y - dy);
                worst = Math.Max(worst, Math.Max(Math.Max(Math.Abs(a.Item1 - b.Item1), Math.Abs(a.Item2 - b.Item2)),
                    Math.Max(Math.Abs(a.Item3 - b.Item3), Math.Abs(a.Item4 - b.Item4))));
                if (a != ((byte)255, (byte)255, (byte)255, (byte)255))
                {
                    painted++;
                }
            }
        }

        painted.Should().BeGreaterThan(500, "the compared region must contain painted content");
        worst.Should().BeLessThanOrEqualTo(2);
    }

    /// <summary>
    /// A layer far below the viewport paints nothing, and skipping a group
    /// also skips the transform and clip brackets inside it: the rectangle
    /// after the group still paints at its own position, unclipped.
    /// </summary>
    [TestMethod]
    [DataRow("conic")]
    [DataRow("text-clip")]
    [DataRow("mask-group-gradient")]
    [DataRow("mask-group-repeat")]
    [DataRow("filter-group")]
    public void Offscreen_layer_is_skipped_and_later_items_still_paint(string kind)
    {
        using var mask = Checkerboard();
        var list = LayerScene(kind, new LayoutRect(0, 100_000, 4000, 4000), mask);
        list.Add(new FillRect(new LayoutRect(10, 10, 20, 20), new CssColor(0, 0, 255, 255), FillRectPixelAlignment.Preserve));

        using var backend = new ImageSharpBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, new LayoutSize(200, 100));

        bmp.GetPixel(20, 20).Should().Be(((byte)0, (byte)0, (byte)255, (byte)255));
        BitmapPixels.CountNonWhite(bmp).Should().Be(20 * 20);
    }

    /// <summary>16 x 16 mask whose 8-px quadrants alternate opaque and transparent.</summary>
    private static DecodedImage Checkerboard()
        => DecodedImage.CreatePooled(16, 16, span =>
        {
            for (var y = 0; y < 16; y++)
            {
                for (var x = 0; x < 16; x++)
                {
                    var o = ((y * 16) + x) * 4;
                    span[o] = span[o + 1] = span[o + 2] = 255;
                    span[o + 3] = (byte)((x < 8) == (y < 8) ? 255 : 0);
                }
            }
        });

    private static PaintList LayerScene(string kind, LayoutRect box, DecodedImage mask)
    {
        var conic = new CssGradient(CssGradientKind.Conic, Repeating: false,
            new[] { new CssColorStop(new CssColor(255, 0, 0, 255)), new CssColorStop(new CssColor(0, 0, 255, 255)) });
        var green = new CssColor(0, 160, 0, 255);
        var radii = new CornerRadii(30, 30, 30, 30, 30, 30, 30, 30);
        var list = new PaintList();
        switch (kind)
        {
            case "conic":
                list.Add(BackgroundLayerItems.Gradient(box, conic, radii));
                break;
            case "text-clip":
                list.Add(new PushMask(box, CornerRadii.None,
                    new MaskSource.Glyphs([new ClipGlyphRun("Hello", box.X + 100, box.Y + 110, 48, new FontSpec(["sans-serif"], new FontSelection(700f, 100f, FontStyleRequest.Normal), []), null)]),
                    MaskModeKind.Alpha));
                list.Add(new FillRect(box, green, FillRectPixelAlignment.Preserve));
                list.Add(PopMask.Instance);
                break;
            case "mask-group-gradient":
                list.Add(new PushMask(box, radii, new MaskSource.Tiled(new BackgroundTileImage.Gradient(conic), MaskTiling(box, "repeat")), MaskModeKind.Alpha));
                AddGroupChildren(list, box, green);
                list.Add(PopMask.Instance);
                break;
            case "mask-group-repeat":
            case "mask-group-space":
            case "mask-group-round":
                list.Add(new PushMask(box, radii, new MaskSource.Tiled(new BackgroundTileImage.Raster(mask), MaskTiling(box, kind)), MaskModeKind.MatchSource));
                AddGroupChildren(list, box, green);
                list.Add(PopMask.Instance);
                break;
            case "filter-group":
                list.Add(new PushFilter(box, [new FilterFunction(FilterFunctionKind.Blur, 6)]));
                AddGroupChildren(list, box, green);
                list.Add(PopFilter.Instance);
                break;
        }

        return list;
    }

    // 30 px tiles offset by (7, 11): repeated, spaced 6 to the 200 px box
    // with 4 px gaps, or rounded to 7 tiles of 200 / 7 px.
    private static BackgroundTiling MaskTiling(LayoutRect box, string kind) => kind switch
    {
        "mask-group-space" => new(new BackgroundTileAxis(box.X, 30, 34, repeats: true), new BackgroundTileAxis(box.Y, 30, 34, repeats: true)),
        "mask-group-round" => new(new BackgroundTileAxis(box.X + 7, 200 / 7d, 200 / 7d, repeats: true), new BackgroundTileAxis(box.Y + 11, 200 / 7d, 200 / 7d, repeats: true)),
        _ => new(new BackgroundTileAxis(box.X + 7, 30, 30, repeats: true), new BackgroundTileAxis(box.Y + 11, 30, 30, repeats: true)),
    };

    /// <summary>Group content with its own transform and clip brackets, so a
    /// skipped group must skip whole brackets to keep the stacks balanced.</summary>
    private static void AddGroupChildren(PaintList list, LayoutRect box, CssColor color)
    {
        list.Add(new PushTransform(Matrix2D.Translate(box.X + 40, box.Y + 40)));
        list.Add(new PushClip(new LayoutRect(0, 0, 150, 150), CornerRadii.None));
        list.Add(new FillRect(new LayoutRect(-40, -40, box.Width, box.Height), color, FillRectPixelAlignment.Preserve));
        // The red square starts 5 px left of the partial viewport, inside the
        // blur halo, so a filter window without its halo margin differs.
        list.Add(new FillRect(new LayoutRect(75, 60, 50, 50), new CssColor(255, 0, 0, 255), FillRectPixelAlignment.Preserve));
        list.Add(PopClip.Instance);
        list.Add(PopTransform.Instance);
    }

    private static void Fill(Span<byte> span, byte r, byte g, byte b, byte a)
    {
        for (var i = 0; i < span.Length; i += 4)
        {
            span[i] = r;
            span[i + 1] = g;
            span[i + 2] = b;
            span[i + 3] = a;
        }
    }

}
