using BenchmarkDotNet.Attributes;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Html;
using Starling.Layout;
using Starling.Paint;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using Starling.Css.PropertiesValues;

namespace Starling.Bench;

// Setup builds each display list once to isolate Vello CPU raster cost.
// PaintBench measures display-list construction separately.
[MemoryDiagnoser]
public class RasterBench
{
    private static readonly Size Viewport = new(1024, 768);
    private VelloBackend _backend = null!;
    private DisplayList _solid = null!;
    private DisplayList _borders = null!;
    private DisplayList _text = null!;

    [GlobalSetup]
    public void Setup()
    {
        _backend = new VelloBackend(FontResolver.Default, webFonts: null);
        _solid = BuildList(Fixtures.SolidBackgrounds(150), Fixtures.SolidBackgroundsCss);
        _borders = BuildList(Fixtures.ManyBorders(150), Fixtures.ManyBordersCss);
        _text = BuildList(Fixtures.TextHeavyParagraphs(80), css: null);
    }

    [GlobalCleanup]
    public void Cleanup() => _backend.Dispose();

    [Benchmark]
    public int Raster_SolidBackgrounds() => Render(_solid);

    [Benchmark]
    public int Raster_ManyBorders() => Render(_borders);

    [Benchmark]
    public int Raster_TextHeavy() => Render(_text);

    private int Render(DisplayList list)
    {
        using var bmp = _backend.Render(list, Viewport, 1.0f);
        return bmp.Width;
    }

    private static DisplayList BuildList(string html, string? css)
    {
        var doc = HtmlParser.Parse(html);
        var style = new StyleEngine(new CustomPropertyRegistry());
        if (css is not null)
        {
            style.AddStyleSheet(CssParser.ParseStyleSheet(css));
        }

        var root = new LayoutEngine(style).LayoutDocument(doc, Viewport);
        return new DisplayListBuilder().Build(root);
    }
}
