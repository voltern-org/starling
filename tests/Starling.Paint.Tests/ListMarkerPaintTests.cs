// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Css;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Dom;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Layout.Tree;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using Starling.Spec;
using Starling.Css.PropertiesValues;
using LayoutSize = Starling.Layout.Size;

namespace Starling.Paint.Tests;

/// <summary>
/// <see href="https://www.w3.org/TR/css-lists-3/">CSS Lists 3</see>: list
/// markers asserted on painted pixels. The item's content edge is at x=40.
/// </summary>
[TestClass]
public sealed class ListMarkerPaintTests
{
    private const int ContentEdge = 40;

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#list-style-position-property", section: "3.2")]
    public void Outside_disc_hangs_before_the_content_edge()
    {
        using var bmp = Render("outside", "li { color: rgb(0,0,255) }");

        var (left, right) = InkColumns(bmp, IsBlue, 0, ContentEdge);
        right.Should().BeLessThan(ContentEdge - 6, "the marker ends 7px before the content edge");
        left.Should().BeGreaterThan(ContentEdge - 20);
        InkColumns(bmp, IsBlue, ContentEdge - 1, 200).Left.Should().BeInRange(ContentEdge, ContentEdge + 2, "the text starts at the content edge");
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#list-style-position-property", section: "3.2")]
    public void Inside_disc_starts_at_the_content_edge_and_pushes_the_text()
    {
        using var bmp = Render("inside", "li { color: rgb(0,0,255) }");

        var (left, right) = InkColumns(bmp, IsBlue, 0, ContentEdge + 8);
        left.Should().BeInRange(ContentEdge - 1, ContentEdge + 1);
        right.Should().BeLessThan(ContentEdge + 8);
        InkColumns(bmp, IsBlue, right + 2, 200).Left.Should().BeGreaterThan(ContentEdge + 18, "a 1em gap follows the symbol");
    }

    [TestMethod]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-properties", section: "3")]
    public void Item_overflow_clips_an_outside_marker()
    {
        // The marker is a descendant box of the item, which clips its descendants.
        using var bmp = Render("outside", "li { color: rgb(0,0,255); overflow: hidden }");

        CountWhere(bmp, IsBlue, 0, ContentEdge).Should().Be(0);
        CountWhere(bmp, IsBlue, ContentEdge, 200).Should().BeGreaterThan(0);
    }

    [TestMethod]
    [Spec("css-pseudo-4", "https://www.w3.org/TR/css-pseudo-4/#marker-pseudo", section: "3.2")]
    public void Marker_color_applies_to_the_marker_only()
    {
        using var bmp = Render("outside", "li::marker { color: rgb(0,0,255) }");

        CountWhere(bmp, IsBlue, 0, ContentEdge).Should().BeGreaterThan(0);
        CountWhere(bmp, IsBlue, ContentEdge, 200).Should().Be(0, "the item's text keeps its color");
    }

    [TestMethod]
    [Spec("css-pseudo-4", "https://www.w3.org/TR/css-pseudo-4/#marker-pseudo", section: "3.2")]
    public void Marker_ignores_properties_it_does_not_accept()
    {
        using var bmp = Render("outside", "li::marker { color: rgb(0,0,255); background: rgb(255,0,0); padding: 10px }");

        CountWhere(bmp, p => p == (255, 0, 0, 255), 0, 200).Should().Be(0);
        var (left, right) = InkColumns(bmp, IsBlue, 0, ContentEdge);
        left.Should().BeGreaterThan(ContentEdge - 20, "padding does not move the marker");
        right.Should().BeLessThan(ContentEdge - 6);
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#content-property", section: "3.1")]
    public void Marker_content_replaces_the_marker()
    {
        using var bmp = Render("outside", """li::marker { content: "WWW"; color: rgb(0,0,255) }""");

        var (left, right) = InkColumns(bmp, IsBlue, 0, ContentEdge);
        (right - left).Should().BeGreaterThan(20, "three W glyphs are wider than a disc");
        right.Should().BeLessThan(ContentEdge);
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#content-property", section: "3.1")]
    public void Marker_content_none_removes_the_marker()
    {
        using var bmp = Render("outside", "li::marker { color: rgb(0,0,255); content: none }");

        CountWhere(bmp, IsBlue, 0, 200).Should().Be(0);
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#image-markers", section: "3.1")]
    public void Marker_image_hangs_at_its_natural_size_on_the_baseline()
    {
        using var image = Solid(10, 10, (255, 0, 0, 255));
        using var bmp = Render("outside", "li { list-style-image: url(dot.png) }", image);

        var (left, right) = InkColumns(bmp, p => p == (255, 0, 0, 255), 0, ContentEdge);
        left.Should().Be(ContentEdge - 17, "an outside image ends 7px before the content edge");
        right.Should().Be(ContentEdge - 8);
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#image-markers", section: "3.1")]
    public void Missing_marker_image_falls_back_to_the_list_style_type()
    {
        using var bmp = Render("outside", "li { color: rgb(0,0,255); list-style-image: url(missing.png) }");

        var (left, right) = InkColumns(bmp, IsBlue, 0, ContentEdge);
        left.Should().BeGreaterThan(ContentEdge - 20);
        right.Should().BeLessThan(ContentEdge - 6);
    }

    [TestMethod]
    [Spec("css-lists-3", "https://www.w3.org/TR/css-lists-3/#image-markers", section: "3.1")]
    public void Gradient_marker_image_is_a_1em_square()
    {
        using var bmp = Render("outside", "li { list-style-image: linear-gradient(rgb(255,0,0), rgb(255,0,0)) }");

        var (left, right) = InkColumns(bmp, p => p == (255, 0, 0, 255), 0, ContentEdge);
        (right - left + 1).Should().Be(16);
        right.Should().Be(ContentEdge - 8);
    }

    private static bool IsBlue((byte R, byte G, byte B, byte A) p) => p.B > 128 && p.R < 100 && p.G < 100;

    private static (int Left, int Right) InkColumns(RenderedBitmap bmp, Func<(byte, byte, byte, byte), bool> match, int fromX, int toX)
    {
        int left = int.MaxValue, right = int.MinValue;
        for (var y = 0; y < 30; y++)
        {
            for (var x = fromX; x < Math.Min(toX, bmp.Width); x++)
            {
                if (match(bmp.GetPixel(x, y)))
                {
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                }
            }
        }

        return (left, right);
    }

    private static int CountWhere(RenderedBitmap bmp, Func<(byte, byte, byte, byte), bool> match, int fromX, int toX)
    {
        var count = 0;
        for (var y = 0; y < bmp.Height; y++)
        {
            for (var x = fromX; x < Math.Min(toX, bmp.Width); x++)
            {
                if (match(bmp.GetPixel(x, y)))
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static DecodedImage Solid(int width, int height, (byte, byte, byte, byte) color)
        => DecodedImage.CreatePooled(width, height, span =>
        {
            for (var i = 0; i < span.Length; i += 4)
            {
                span[i] = color.Item1;
                span[i + 1] = color.Item2;
                span[i + 2] = color.Item3;
                span[i + 3] = color.Item4;
            }
        });

    private static RenderedBitmap Render(string position, string css, DecodedImage? image = null)
    {
        var document = HtmlParser.Parse($"""
            <body style="margin:8px; font:16px/20px sans-serif">
            <ul style="margin:0; padding-left:32px; list-style-position:{position}"><li>text</li></ul>
            </body>
            """);
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(css, StyleOrigin.Author));
        var images = new Resolver(image);
        var engine = new LayoutEngine(style, DefaultTextMeasurer.Instance, images);
        var root = engine.LayoutDocument(document, new LayoutSize(200, 40));
        var list = new DisplayListBuilder().Build(root, styleOverride: null, images: images);
        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        return backend.Render(list, new LayoutSize(200, 40));
    }

    private sealed class Resolver(DecodedImage? image) : IImageResolver
    {
        public bool TryResolve(Element element, out ResolvedImage resolved)
        {
            resolved = default;
            return false;
        }

        public bool TryResolveUrl(string url, out ImageSource resolved)
        {
            resolved = url == "dot.png" ? image! : null!;
            return resolved is not null;
        }
    }
}
