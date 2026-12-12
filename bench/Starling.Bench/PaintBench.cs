using BenchmarkDotNet.Attributes;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Paint.DisplayList;
using Starling.Css.PropertiesValues;

namespace Starling.Bench;

// Measure display-list construction separately from layout and rasterization.
[MemoryDiagnoser]
public class PaintBench
{
    private BlockBox _layoutRoot = null!;

    [GlobalSetup]
    public void Setup()
    {
        var doc = HtmlParser.Parse(File.ReadAllText(Fixtures.NginxHtmlPath));
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(File.ReadAllText(Fixtures.NginxCssPath)));
        _layoutRoot = new LayoutEngine(style).LayoutDocument(doc, new Size(1024, 768));
    }

    [Benchmark]
    public int BuildDisplayList_NginxOrg()
        => new DisplayListBuilder().Build(_layoutRoot).Items.Count;
}
