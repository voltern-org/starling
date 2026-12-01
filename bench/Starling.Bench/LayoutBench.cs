using BenchmarkDotNet.Attributes;
using Starling.Css.Cascade;
using Starling.Css.Parser;
using Starling.Dom;
using Starling.Html;
using Starling.Layout;

namespace Starling.Bench;

// Layout cost on the offline nginx.org snapshot: box-tree construction,
// block formatting, and inline formatting. Style is precomputed in Setup so this bench
// isolates the layout pass.
[MemoryDiagnoser]
public class LayoutBench
{
    private Document _doc = null!;
    private StyleEngine _style = null!;
    private static readonly Size Viewport = new(1024, 768);

    [GlobalSetup]
    public void Setup()
    {
        _doc = HtmlParser.Parse(File.ReadAllText(Fixtures.NginxHtmlPath));
        _style = new StyleEngine();
        _style.AddStyleSheet(CssParser.ParseStyleSheet(File.ReadAllText(Fixtures.NginxCssPath)));
    }

    [Benchmark]
    public double LayoutDocument_NginxOrg()
    {
        var engine = new LayoutEngine(_style);
        var root = engine.LayoutDocument(_doc, Viewport);
        return root.Frame.Height;
    }
}
