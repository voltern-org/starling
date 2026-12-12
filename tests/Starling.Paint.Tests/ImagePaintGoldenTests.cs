using AwesomeAssertions;
using Starling.Common.Canvas;
using Starling.Common.Image;
using Starling.Dom;
using Starling.Html;
using Starling.Layout.Tree;
using Starling.Paint.Vello;
using LayoutSize = Starling.Layout.Size;

namespace Starling.Paint.Tests;

[TestClass]
[TestCategory("GoldenImage")]
public sealed class ImagePaintGoldenTests
{
    [TestMethod]
    public void Inline_png_image_paints_image_pixels()
    {
        using var swatch = RoundTrip(40, 20, new Rgba32(255, 0, 0, 255), CanvasImageFormat.Png);
        const string Html = "<body><p>before<img id=swatch>after</p></body>";
        var document = HtmlParser.Parse(Html);
        var imgElement = FindById(document, "swatch");
        var resolver = new ManualImageResolver();
        resolver.Add(imgElement, swatch);

        var painter = new Painter();
        using var rendered = painter.RenderDocument(
            document, new LayoutSize(320, 180), defaultFontSize: 16f, images: resolver);

        BitmapPixels.CountExact(rendered, 255, 0, 0).Should().BeGreaterThanOrEqualTo(
            500, "the 40x20 red swatch (800 px) should land in the output");
    }

    [TestMethod]
    public void Inline_jpeg_image_paints_image_pixels()
    {
        // JPEG is lossy, so count pixels in a colour band instead of exact matches.
        using var swatch = RoundTrip(60, 20, new Rgba32(0, 0, 255, 255), CanvasImageFormat.Jpeg);
        const string Html = "<body><p>before<img id=swatch>after</p></body>";
        var document = HtmlParser.Parse(Html);
        var imgElement = FindById(document, "swatch");
        var resolver = new ManualImageResolver();
        resolver.Add(imgElement, swatch);

        var painter = new Painter();
        using var rendered = painter.RenderDocument(
            document, new LayoutSize(320, 180), defaultFontSize: 16f, images: resolver);

        BitmapPixels.CountBluish(rendered).Should().BeGreaterThanOrEqualTo(
            500, "the 60x20 blue JPEG swatch should dominate a region of the output");
    }

    [TestMethod]
    public void Broken_src_falls_back_to_alt_text_and_does_not_crash()
    {
        // No image registered → BoxTreeBuilder should degrade to a TextBox
        // carrying the alt content. The pipeline should complete and the
        // alt text should render somewhere in the output.
        const string Html = "<body><p><img alt=\"alt text\"></p></body>";
        var document = HtmlParser.Parse(Html);

        var painter = new Painter();
        using var rendered = painter.RenderDocument(document, new LayoutSize(320, 180), defaultFontSize: 16f);

        BitmapPixels.CountNonWhite(rendered).Should().BeGreaterThan(
            30, "alt text should render as glyphs when the image fails to resolve");
    }

    private static DecodedImage RoundTrip(int width, int height, Rgba32 color, CanvasImageFormat format)
    {
        using var surface = new RasterSurface(width, height, color);
        using var source = DecodedImage.CreatePooled(width, height, surface.CopyPixelDataTo);
        var bytes = RasterImageEncoder.Encode(source, format, null);
        return RasterImageDecoder.Decode(bytes);
    }

    private static Element FindById(Document document, string id)
    {
        foreach (var img in document.GetElementsByTagName("img"))
        {
            if (img.Id == id)
            {
                return img;
            }
        }

        throw new InvalidOperationException($"No <img id='{id}'> in fixture");
    }

    private sealed class ManualImageResolver : IImageResolver
    {
        public bool TryResolveUrl(string url, out ImageSource image)
        {
            image = null!;
            return false;
        }

        private readonly Dictionary<Element, ResolvedImage> _byElement = [];

        public void Add(Element element, DecodedImage image)
        {
            _byElement[element] = new ResolvedImage(NaturalSize.Of(image.Width, image.Height), image);
        }

        public bool TryResolve(Element element, out ResolvedImage image)
            => _byElement.TryGetValue(element, out image);
    }
}
