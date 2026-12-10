// SPDX-License-Identifier: Apache-2.0
using System.Text;
using BenchmarkDotNet.Attributes;
using Starling.Css.Cascade;
using Starling.Css.PropertiesValues;
using Starling.Engine;
using Starling.Html;
using Starling.Layout;
using Starling.Layout.Box;

namespace Starling.Bench;

// One hit test without a hit index, so it collects the paint steps of the root
// stacking context, on a page of 200 overflow:auto boxes with 20 children each.
[MemoryDiagnoser]
public class HitTestBench
{
    private BlockBox _layoutRoot = null!;

    [GlobalSetup]
    public void Setup()
    {
        var html = new StringBuilder("<body style='margin:0'>");
        for (var scroller = 0; scroller < 200; scroller++)
        {
            html.Append("<div style='overflow:auto;height:40px'>");
            for (var child = 0; child < 20; child++)
            {
                html.Append("<div style='height:10px'></div>");
            }

            html.Append("</div>");
        }

        html.Append("</body>");
        var doc = HtmlParser.Parse(html.ToString());
        _layoutRoot = new LayoutEngine(new StyleEngine(new CustomPropertyRegistry())).LayoutDocument(doc, new Size(1024, 768));
    }

    [Benchmark]
    public bool HitTest_ManyScrollContainers()
        => BoxHitTester.HitTest(_layoutRoot, 100, 5).IsHit;
}
