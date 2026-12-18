using System.Runtime.InteropServices.JavaScript;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.FontFace;
using Starling.Css.FontLoading;
using Starling.Dom;
using Starling.Html;
using Starling.Layout.Box;
using Starling.Layout.Compositor;
using Starling.Layout.Tree;
using Starling.Paint;
using Starling.Paint.Svg;
using LayoutRect = Starling.Layout.Rect;
using LayoutSize = Starling.Layout.Size;

public static partial class Demo
{
    private static readonly Painter s_painter = new();
    private static readonly FontFaceRegistry s_fonts = new();
    private static readonly HostImages s_images = new();
    private static BlockBox? s_root;
    private static double s_width;
    private static double s_height;
    private static int s_pixelWidth;
    private static int s_pixelHeight;

    /// <summary>Registers a font file for a family, as an <c>@font-face</c> rule with these descriptors does.</summary>
    [JSExport("addFont")]
    public static bool AddFont(string family, string weight, string style, byte[] file)
        => s_fonts.TryAdd(
            new WebFontFace(family, DeclaredFontFaceTraits.FromDescriptors(weight, "", style), UnicodeRange: null, FontDisplay.Auto),
            file);

    /// <summary>Supplies the straight-alpha RGBA pixels of the image at <paramref name="url"/>.</summary>
    [JSExport("addPixels")]
    public static void AddPixels(string url, byte[] rgba, int width, int height)
        => s_images.Add(url, DecodedImage.FromBuffer(width, height, rgba));

    /// <summary>Supplies the SVG markup of the image at <paramref name="url"/>.</summary>
    [JSExport("addSvg")]
    public static void AddSvg(string url, string markup)
        => s_images.Add(url, SvgImage.ParseText(markup, currentColor: null, budget: null));

    /// <summary>The image URLs the last layout and paint asked for and did not get, one per line.</summary>
    [JSExport("missingImages")]
    public static string MissingImages() => string.Join('\n', s_images.Missing);

    /// <summary>Lays out <paramref name="html"/> in a viewport of CSS pixels and returns the document height.</summary>
    [JSExport("load")]
    public static double Load(string html, double width, double height)
    {
        s_width = width;
        s_height = height;
        s_images.Missing.Clear();
        s_root = s_painter.LayoutDocument(HtmlParser.Parse(html), new LayoutSize(width, height), images: s_images, webFonts: s_fonts);
        return s_root.Frame.Height;
    }

    /// <summary>Paints the viewport at <paramref name="scrollY"/> and returns its RGBA pixels.</summary>
    [JSExport("paint")]
    public static byte[] Paint(double scrollY, double scale)
    {
        if (s_root is null)
        {
            return [];
        }

        using var bitmap = s_painter.PaintCpuViewport(
            s_root, new LayoutRect(0, scrollY, s_width, s_height), (float)scale, s_images, s_fonts);
        s_pixelWidth = bitmap.Width;
        s_pixelHeight = bitmap.Height;
        return bitmap.Rgba;
    }

    /// <summary>
    /// The padding box of the element with <paramref name="id"/> in the last layout, as
    /// x, y, width and height in document CSS pixels before scrolling. Empty when no box has that id.
    /// </summary>
    [JSExport("boxRect")]
    public static double[] BoxRect(string id)
    {
        if (s_root is null || FindBox(s_root, id) is not { } box)
        {
            return [];
        }

        var (x, y) = BoxCoordinates.LayoutOrigin(box);
        var border = box.Border;
        return
        [
            x + border.Left,
            y + border.Top,
            box.Frame.Width - border.Left - border.Right,
            box.Frame.Height - border.Top - border.Bottom,
        ];
    }

    private static Box? FindBox(Box box, string id)
    {
        if (box.Element?.GetAttribute("id") == id)
        {
            return box;
        }

        foreach (var child in box.Children)
        {
            if (FindBox(child, id) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    [JSExport("pixelWidth")]
    public static int PixelWidth() => s_pixelWidth;

    [JSExport("pixelHeight")]
    public static int PixelHeight() => s_pixelHeight;

    // The module cannot fetch, so the host page supplies each image by the URL the document names.
    private sealed class HostImages : IImageResolver
    {
        private readonly Dictionary<string, ImageSource> _byUrl = new(StringComparer.Ordinal);
        private int _version;

        public SortedSet<string> Missing { get; } = new(StringComparer.Ordinal);

        public int Version => _version;

        public void Add(string url, ImageSource image)
        {
            _byUrl[url] = image;
            _version++;
        }

        public bool TryResolve(Element element, out ResolvedImage image)
        {
            if (element.GetAttribute("src") is { Length: > 0 } url && TryResolveUrl(url, out var source))
            {
                image = new ResolvedImage(source.Natural, source);
                return true;
            }

            image = default;
            return false;
        }

        public bool TryResolveUrl(string url, out ImageSource image)
        {
            if (_byUrl.TryGetValue(url, out image!))
            {
                return true;
            }

            Missing.Add(url);
            return false;
        }

        public bool TryResolveInlineSvg(Element svg, Func<Element, ComputedStyle> styleOf, out ResolvedImage image)
        {
            if (svg.OwnerDocument is not { } document)
            {
                image = default;
                return false;
            }

            var drawn = InlineSvgScene.For(document).Sync(svg, styleOf, budget: null);
            image = new ResolvedImage(drawn.Natural, drawn);
            return true;
        }
    }
}
