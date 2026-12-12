// SPDX-License-Identifier: Apache-2.0
using BenchmarkDotNet.Attributes;
using Starling.Common.Image;
using Starling.Css.Cascade;
using Starling.Css.Values;
using Starling.Dom;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Text;
using Starling.Layout.Tree;
using Starling.Paint;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using Starling.Css.PropertiesValues;

namespace Starling.Bench;

// Full-viewport background layers rastered by the CPU backend at a 2x device
// scale. Each display list is built once in Setup; the benchmark times only
// backend.Render. A fresh backend per call keeps the tile cache cold.
[MemoryDiagnoser]
public class BackgroundPaintBench
{
    private const float Scale = 2f;
    private const string ImageUrl = "cover.png";

    private static readonly Size Viewport = new(1024, 768);

    private DecodedImage _image = null!;
    private DisplayList _grid = null!;
    private DisplayList _cover = null!;
    private DisplayList _stripes = null!;
    private DisplayList _conic = null!;

    [Params(false, true)]
    public bool WarmCache { get; set; }

    private VelloBackend? _warm;

    [GlobalSetup]
    public void Setup()
    {
        _image = Photo(1600, 1200);
        _grid = BuildList("background: linear-gradient(90deg, #ccc 1px, transparent 1px) 0 0 / 20px 20px, linear-gradient(#ccc 1px, white 1px) 0 0 / 20px 20px");
        _cover = BuildList($"background: url({ImageUrl}) center / cover no-repeat");
        _stripes = BuildList("background: repeating-linear-gradient(45deg, #36c 0 10px, #fff 10px 20px)");
        _conic = BuildList("background: conic-gradient(from 30deg, red, yellow, lime, aqua, blue, magenta, red)");
        _warm = WarmCache ? new VelloBackend(FontResolver.Default, webFonts: null) : null;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _warm?.Dispose();
        _image.Dispose();
    }

    [Benchmark]
    public int Grid20px() => Render(_grid);

    [Benchmark]
    public int CoverImage() => Render(_cover);

    [Benchmark]
    public int RepeatingLinearStripes() => Render(_stripes);

    [Benchmark]
    public int ConicGradient() => Render(_conic);

    private int Render(DisplayList list)
    {
        if (_warm is { } warm)
        {
            using var cached = warm.Render(list, Viewport, Scale);
            return cached.Width;
        }

        using var backend = new VelloBackend(FontResolver.Default, webFonts: null);
        using var bmp = backend.Render(list, Viewport, Scale);
        return bmp.Width;
    }

    private DisplayList BuildList(string background)
    {
        var images = new SingleImage(ImageUrl, _image);
        var doc = HtmlParser.Parse($"""<!doctype html><html><body style="margin:0"><div style="width:1024px; height:768px; {background}"></div></body></html>""");
        var root = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry()), DefaultTextMeasurer.Instance, images).LayoutDocument(doc, Viewport);
        return new DisplayListBuilder().Build(root, styleOverride: null, images: images);
    }

    // A smooth image with no flat runs, so resampling does real work.
    private static DecodedImage Photo(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var o = ((y * width) + x) * 4;
                pixels[o] = (byte)(x * 255 / width);
                pixels[o + 1] = (byte)(y * 255 / height);
                pixels[o + 2] = (byte)((x ^ y) & 0xff);
                pixels[o + 3] = 255;
            }
        }

        return DecodedImage.FromBuffer(width, height, pixels);
    }

    private sealed class SingleImage(string url, DecodedImage image) : IImageResolver
    {
        public bool TryResolve(Element element, out ResolvedImage resolved)
        {
            resolved = default;
            return false;
        }

        public bool TryResolveUrl(string candidate, out ImageSource decoded)
        {
            decoded = candidate == url ? image : null!;
            return decoded is not null;
        }

        public BackgroundImage? SelectImageSetOption(IReadOnlyList<ImageSetOption> options)
            => CssBackground.SelectImageSetOption(options, Scale, _ => true);
    }
}
