// SPDX-License-Identifier: Apache-2.0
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

// Large-radius blur cost on the supported CPU backend at a 2x device scale.
// Each display list is built once in Setup; the benchmark times only
// backend.Render.
[MemoryDiagnoser]
public class CpuBlurBench
{
    private static readonly Size Viewport = new(1024, 768);
    private const float Scale = 2f;

    private const string Content = """
        <div class="tiles">
          <i style="background:#e33"></i><i style="background:#3a3"></i><i style="background:#33e"></i>
          <i style="background:#ee3"></i><i style="background:#3ee"></i><i style="background:#e3e"></i>
        </div>
        """;

    private const string Css = """
        body { margin: 0; }
        .tiles i { display: inline-block; width: 160px; height: 300px; }
        .filtered { filter: blur(40px); }
        .glass { position: absolute; left: 0; top: 100px; width: 1024px; height: 400px;
                 backdrop-filter: blur(40px); }
        .shadowed { font: 120px/1 serif; text-shadow: 0 0 40px #000; }
        .inset { width: 1024px; height: 600px; box-shadow: inset 0 0 80px 10px #000; }
        """;

    private VelloBackend _backend = null!;
    private DisplayList _filter = null!;
    private DisplayList _backdrop = null!;
    private DisplayList _textShadow = null!;
    private DisplayList _insetShadow = null!;

    [GlobalSetup]
    public void Setup()
    {
        _backend = new VelloBackend(FontResolver.Default, webFonts: null);
        _filter = BuildList($"<div class=\"filtered\">{Content}</div>");
        _backdrop = BuildList($"{Content}<div class=\"glass\"></div>");
        _textShadow = BuildList("<p class=\"shadowed\">Shadowed text<br>over two lines</p>");
        _insetShadow = BuildList("<div class=\"inset\"></div>");
    }

    [GlobalCleanup]
    public void Cleanup() => _backend.Dispose();

    [Benchmark]
    public int FilterBlur40() => Render(_filter);

    [Benchmark]
    public int BackdropBlur40() => Render(_backdrop);

    [Benchmark]
    public int TextShadowBlur40() => Render(_textShadow);

    [Benchmark]
    public int InsetShadowBlur80() => Render(_insetShadow);

    private int Render(DisplayList list)
    {
        using var bmp = _backend.Render(list, Viewport, Scale);
        return bmp.Width;
    }

    private static DisplayList BuildList(string body)
    {
        var doc = HtmlParser.Parse($"<!doctype html><html><body>{body}</body></html>");
        var style = new StyleEngine(new CustomPropertyRegistry());
        style.AddStyleSheet(CssParser.ParseStyleSheet(Css));
        var root = new LayoutEngine(style).LayoutDocument(doc, Viewport);
        return new DisplayListBuilder().Build(root);
    }
}
