// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// Paint, hit testing and script geometry place every box at the same
/// viewport position. Each test reads painted pixels, then checks that the
/// pointer path, <c>elementFromPoint</c> and <c>getBoundingClientRect</c>
/// agree with them.
/// </summary>
[TestClass]
public sealed class CoordinateAgreementTests
{
    private const string Probe = """
        <script>
        document.addEventListener('click', function (e) {
          var t = e.target, b = t.getBoundingClientRect(), at = document.elementFromPoint(e.clientX, e.clientY);
          var inside = e.clientX >= b.left && e.clientX <= b.right && e.clientY >= b.top && e.clientY <= b.bottom;
          document.title = t.id + '|' + (at ? at.id : 'null') + '|' + (inside ? 'in' : 'out:' + [b.left, b.top, b.width, b.height].join(','));
        });
        </script>
        """;

    [SpecFact]
    [Spec("css-position-3", "https://drafts.csswg.org/css-position-3/#fixed-pos", "3.1")]
    public async Task Fixed_box_inside_a_scrolled_container_paints_and_hits_at_its_viewport_position()
    {
        // The fixed box sits beside the scroller, so the scroller's clip must
        // not cut it, and neither the scroller's offset nor the page's moves it.
        using var files = new Pages();
        var url = files.Write("fixed.html", """
            <style>html{background:#ffffff}body{margin:0;height:3000px}</style>
            <div style="height:400px"></div>
            <div id=sc style="overflow:auto;width:150px;height:100px;background:#00ff00">
              <div style="height:1000px"></div>
              <div id=fx style="position:fixed;left:200px;top:20px;width:40px;height:30px;background:#ff0000"></div>
            </div>
            <script>window.scrollTo(0, 350); document.getElementById('sc').scrollTop = 37;</script>
            """ + Probe);
        await using var session = await LoadAsync(url);

        (await ClickTitleAsync(session, 220, 35)).Should().Be("fx|fx|in");
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(220, 35).Should().Be(Red);
    }

    [SpecFact]
    [Spec("css-position-3", "https://drafts.csswg.org/css-position-3/#fixed-pos", "3.1")]
    public async Task Fixed_box_in_a_stacking_context_inside_a_scroller_escapes_the_scroller()
    {
        using var files = new Pages();
        var url = files.Write("fixed-context.html", """
            <style>html{background:#ffffff}body{margin:0;height:3000px}</style>
            <div style="height:400px"></div>
            <div id=sc style="overflow:auto;width:150px;height:100px;background:#00ff00">
              <div style="height:1000px"></div>
              <div id=ctx style="position:relative;z-index:1;height:20px">
                <div id=fx style="position:fixed;left:200px;top:20px;width:40px;height:30px;background:#ff0000"></div>
              </div>
            </div>
            <script>window.scrollTo(0, 350); document.getElementById('sc').scrollTop = 37;</script>
            """ + Probe);
        await using var session = await LoadAsync(url);

        (await ClickTitleAsync(session, 220, 35)).Should().Be("fx|fx|in");
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(220, 35).Should().Be(Red);
    }

    [SpecFact]
    [Spec("css-position-3", "https://drafts.csswg.org/css-position-3/#fixed-pos", "3.1")]
    [Spec("css-color-4", "https://drafts.csswg.org/css-color-4/#transparency", "14.1")]
    [DataRow("opacity:0.5", 127)]
    [DataRow("clip-path:inset(-1000px)", 0)]
    [DataRow("mix-blend-mode:multiply", 0)]
    public async Task Fixed_box_inside_a_group_that_is_not_its_containing_block_escapes_the_scroller(string group, int green)
    {
        using var files = new Pages();
        var url = files.Write("fixed-group.html", $$"""
            <style>html{background:#ffffff}body{margin:0;height:3000px}</style>
            <div style="height:400px"></div>
            <div id=sc style="overflow:auto;width:150px;height:100px;background:#00ff00">
              <div style="height:1000px"></div>
              <div style="{{group}};height:20px">
                <div id=fx style="position:fixed;left:200px;top:20px;width:40px;height:30px;background:#ff0000"></div>
              </div>
            </div>
            <script>window.scrollTo(0, 350); document.getElementById('sc').scrollTop = 37;</script>
            """ + Probe);
        await using var session = await LoadAsync(url);

        (await ClickTitleAsync(session, 220, 35)).Should().Be("fx|fx|in");
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        var (r, g, b, _) = frame.GetPixel(220, 35);
        r.Should().Be(255);
        ((int)g).Should().BeInRange(green - 1, green + 1);
        ((int)b).Should().BeInRange(green - 1, green + 1);
        frame.GetPixel(100, 70).Should().Be(((byte)0, (byte)255, (byte)0, (byte)255), "the scroller still paints its own content");
    }

    [SpecFact]
    [Spec("css-position-3", "https://drafts.csswg.org/css-position-3/#def-cb", "2.1")]
    public async Task Absolute_box_whose_containing_block_is_above_a_scroller_escapes_the_scroller()
    {
        using var files = new Pages();
        var url = files.Write("abs.html", """
            <style>html{background:#ffffff}body{margin:0}</style>
            <div style="position:relative;width:300px;height:200px">
              <div id=sc style="overflow:auto;width:150px;height:100px;background:#00ff00">
                <div style="height:1000px"></div>
                <div id=ab style="position:absolute;left:200px;top:20px;width:40px;height:30px;background:#ff0000"></div>
              </div>
            </div>
            <script>document.getElementById('sc').scrollTop = 37;</script>
            """ + Probe);
        await using var session = await LoadAsync(url);

        (await ClickTitleAsync(session, 220, 35)).Should().Be("ab|ab|in");
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(220, 35).Should().Be(Red);
    }

    [SpecFact]
    [Spec("compositing-1", "https://drafts.fxtf.org/compositing-1/#mix-blend-mode", "5.2")]
    public async Task Context_with_blended_content_and_an_escaping_fixed_box_stays_isolated()
    {
        using var files = new Pages();
        var url = files.Write("fixed-blend.html", """
            <style>html{background:#ffffff}body{margin:0;height:3000px}</style>
            <div style="height:400px"></div>
            <div id=sc style="overflow:auto;width:150px;height:100px;background:#00ff00">
              <div style="height:37px"></div>
              <div id=ctx style="position:relative;z-index:1;height:1000px">
                <div style="width:40px;height:40px;background:#ff0000;mix-blend-mode:multiply"></div>
                <div id=fx style="position:fixed;left:200px;top:20px;width:40px;height:30px;background:#0000ff"></div>
              </div>
            </div>
            <script>window.scrollTo(0, 350); document.getElementById('sc').scrollTop = 37;</script>
            """ + Probe);
        await using var session = await LoadAsync(url);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(20, 70).Should().Be(Red, "the z-index context isolates its blended child from the green behind it");
        frame.GetPixel(100, 70).Should().Be(((byte)0, (byte)255, (byte)0, (byte)255));
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-getboundingclientrect", "7")]
    [Spec("css-transforms-2", "https://drafts.csswg.org/css-transforms-2/#perspective-property", "6")]
    public async Task Painted_pixels_hit_test_to_their_element_and_lie_in_its_client_rect()
    {
        using var files = new Pages();
        var url = files.Write("mix.html", """
            <style>
            html{background:#ffffff} body{margin:0;height:2000px}
            div{box-sizing:border-box}
            #outer{position:absolute;left:10px;top:120px;width:180px;height:160px;overflow:auto;background:#eeeeee}
            #inner{margin:200px 0 0 20px;width:130px;height:120px;overflow:auto;background:#dddddd}
            #sticky{position:sticky;top:0;height:20px;background:#ff0000}
            #rot2d{margin:30px 0 0 30px;width:50px;height:50px;transform:rotate(30deg);background:#00ff00}
            #scene{position:absolute;left:220px;top:120px;width:150px;height:150px;perspective:200px}
            #rot3d{margin:25px;width:100px;height:100px;transform:rotateY(50deg);background:#0000ff}
            #fix{position:fixed;left:300px;top:10px;width:60px;height:40px;background:#ff00ff}
            #scaled{position:absolute;left:20px;top:330px;width:40px;height:40px;transform:scale(1.5) translate(30px,10px);transform-origin:0 0;background:#00ffff}
            </style>
            <div id=outer>
              <div id=inner>
                <div id=sticky></div>
                <div id=rot2d></div>
                <div style="height:300px"></div>
              </div>
              <div style="height:400px"></div>
            </div>
            <div id=scene><div id=rot3d></div></div>
            <div id=fix></div>
            <div id=scaled></div>
            <script>
            window.scrollTo(0, 60);
            document.getElementById('outer').scrollTop = 150;
            document.getElementById('inner').scrollTop = 15;
            </script>
            """ + Probe);
        await using var session = await LoadAsync(url);

        var colors = new (string Id, (byte, byte, byte, byte) Color)[]
        {
            ("sticky", Red),
            ("rot2d", (0, 255, 0, 255)),
            ("rot3d", (0, 0, 255, 255)),
            ("fix", (255, 0, 255, 255)),
            ("scaled", (0, 255, 255, 255)),
        };
        var samples = new List<(string Id, int X, int Y)>();
        using (var frame = await session.ExportFrameAsync(CancellationToken.None))
        {
            foreach (var (id, color) in colors)
            {
                var point = InteriorPixel(frame, color);
                point.Should().NotBeNull($"{id} must paint inside the viewport");
                samples.Add((id, point!.Value.X, point.Value.Y));
            }
        }

        foreach (var (id, x, y) in samples)
        {
            (await ClickTitleAsync(session, x + 0.5, y + 0.5)).Should().Be($"{id}|{id}|in", $"pixel ({x}, {y}) paints {id}");
        }
    }

    [SpecFact]
    [Spec("css-shapes-1", "https://drafts.csswg.org/css-shapes-1/#basic-shape-functions", "4")]
    [Spec("css-masking-1", "https://drafts.fxtf.org/css-masking-1/#the-clip-path", "5.1")]
    [DataRow("path('M 0 0 L 100 0 L 0 100 Z')", 20, 20, true)]
    [DataRow("path('M 0 0 L 100 0 L 0 100 Z')", 80, 80, false)]
    [DataRow("path(evenodd, 'M 0 0 H 100 V 100 H 0 Z M 25 25 H 75 V 75 H 25 Z')", 50, 50, false)]
    [DataRow("path(evenodd, 'M 0 0 H 100 V 100 H 0 Z M 25 25 H 75 V 75 H 25 Z')", 10, 50, true)]
    [DataRow("path('M 0 0 H 100 V 100 H 0 Z M 25 25 H 75 V 75 H 25 Z')", 50, 50, true)]
    [DataRow("path('M 50 0 A 50 50 0 1 1 50 100 A 50 50 0 1 1 50 0 Z')", 50, 50, true)]
    [DataRow("path('M 50 0 A 50 50 0 1 1 50 100 A 50 50 0 1 1 50 0 Z')", 8, 8, false)]
    [DataRow("polygon(evenodd, 0 0, 100% 0, 100% 100%, 0 100%, 0 0, 25% 25%, 75% 25%, 75% 75%, 25% 75%, 25% 25%)", 50, 50, false)]
    [DataRow("polygon(0 0, 100% 0, 100% 100%, 0 100%, 0 0, 25% 25%, 75% 25%, 75% 75%, 25% 75%, 25% 25%)", 50, 50, true)]
    [DataRow("inset(calc(10% + 10px))", 15, 50, false)]
    [DataRow("inset(calc(10% + 10px))", 25, 50, true)]
    [DataRow("rect(10px 90px 90px 10px)", 5, 50, false)]
    [DataRow("rect(10px 90px 90px 10px)", 50, 50, true)]
    [DataRow("xywh(0 0 50% 100% round 10px)", 75, 50, false)]
    [DataRow("xywh(0 0 50% 100% round 10px)", 25, 50, true)]
    public async Task Clip_path_shapes_paint_and_hit_test_the_same_region(string clipPath, int x, int y, bool inside)
    {
        using var files = new Pages();
        var url = files.Write("shape.html", $$"""
            <style>html{background:#ffffff}body{margin:0;height:300px}</style>
            <div id=shape style="width:100px;height:100px;background:#ff0000;clip-path:{{clipPath}}"></div>
            """ + Probe);
        await using var session = await LoadAsync(url);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        (frame.GetPixel(x, y) == Red).Should().Be(inside);
        (await ClickTitleAsync(session, x, y))!.Split('|')[1].Should().Be(inside ? "shape" : "");
    }

    [SpecFact]
    [Spec("css-masking-1", "https://drafts.fxtf.org/css-masking-1/#ClipPathElement", "14.3.5")]
    [DataRow("<clipPath id=c><rect x=10 y=10 width=30 height=30 /></clipPath>", 20, 20, true)]
    [DataRow("<clipPath id=c><rect x=10 y=10 width=30 height=30 /></clipPath>", 60, 60, false)]
    [DataRow("<clipPath id=c clipPathUnits=objectBoundingBox><circle cx=.5 cy=.5 r=.25 /></clipPath>", 50, 50, true)]
    [DataRow("<clipPath id=c clipPathUnits=objectBoundingBox><circle cx=.5 cy=.5 r=.25 /></clipPath>", 15, 15, false)]
    [DataRow("<clipPath id=c transform='translate(50 0)'><rect width=50 height=100 /></clipPath>", 75, 50, true)]
    [DataRow("<clipPath id=c transform='translate(50 0)'><rect width=50 height=100 /></clipPath>", 25, 50, false)]
    [DataRow("<clipPath id=c><rect width=50 height=100 transform='translate(50 0)' /></clipPath>", 25, 50, false)]
    [DataRow("<clipPath id=c><rect width=20 height=100 /><rect x=80 width=20 height=100 /></clipPath>", 90, 50, true)]
    [DataRow("<clipPath id=c><rect width=20 height=100 /><rect x=80 width=20 height=100 /></clipPath>", 50, 50, false)]
    [DataRow("<clipPath id=c clip-path='url(#d)'><rect width=100 height=50 /></clipPath><clipPath id=d><rect width=50 height=100 /></clipPath>", 25, 25, true)]
    [DataRow("<clipPath id=c clip-path='url(#d)'><rect width=100 height=50 /></clipPath><clipPath id=d><rect width=50 height=100 /></clipPath>", 75, 25, false)]
    [DataRow("<clipPath id=c><path clip-rule=evenodd d='M 0 0 H 100 V 100 H 0 Z M 25 25 H 75 V 75 H 25 Z' /></clipPath>", 50, 50, false)]
    [DataRow("<clipPath id=c><path clip-rule=evenodd d='M 0 0 H 100 V 100 H 0 Z M 25 25 H 75 V 75 H 25 Z' /></clipPath>", 10, 50, true)]
    [DataRow("<clipPath id=c><rect width=100 height=100 style='display:none' /><rect width=10 height=10 /></clipPath>", 50, 50, false)]
    [DataRow("<clipPath id=c></clipPath>", 50, 50, false)]
    [DataRow("<mask id=c><rect width=10 height=10 /></mask>", 50, 50, true)]
    public async Task Clip_path_references_to_svg_clip_paths_paint_and_hit_test_the_same_region(string defs, int x, int y, bool inside)
    {
        using var files = new Pages();
        var url = files.Write("reference.html", $$"""
            <style>html{background:#ffffff}body{margin:0;height:300px}</style>
            <div id=shape style="width:100px;height:100px;background:#ff0000;clip-path:url(#c)"></div>
            <svg width=0 height=0 style="position:absolute"><defs>{{defs}}</defs></svg>
            """ + Probe);
        await using var session = await LoadAsync(url);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        (frame.GetPixel(x, y) == Red).Should().Be(inside);
        (await ClickTitleAsync(session, x, y))!.Split('|')[1].Should().Be(inside ? "shape" : "");
    }

    private static readonly (byte, byte, byte, byte) Red = (255, 0, 0, 255);

    /// <summary>The pixel of <paramref name="color"/> nearest the centroid of
    /// those whose four neighbours share the colour, so anti-aliased edges
    /// never count.</summary>
    private static (int X, int Y)? InteriorPixel(RenderedBitmap frame, (byte, byte, byte, byte) color)
    {
        var points = new List<(int X, int Y)>();
        for (var y = 1; y < frame.Height - 1; y++)
        {
            for (var x = 1; x < frame.Width - 1; x++)
            {
                if (frame.GetPixel(x, y) == color && frame.GetPixel(x - 1, y) == color && frame.GetPixel(x + 1, y) == color
                    && frame.GetPixel(x, y - 1) == color && frame.GetPixel(x, y + 1) == color)
                {
                    points.Add((x, y));
                }
            }
        }

        if (points.Count == 0)
        {
            return null;
        }

        var cx = points.Average(p => p.X);
        var cy = points.Average(p => p.Y);
        return points.MinBy(p => ((p.X - cx) * (p.X - cx)) + ((p.Y - cy) * (p.Y - cy)));
    }

    private static async Task<PageSession> LoadAsync(string url)
    {
        var session = new PageSession(new RenderOptions(new ViewportSize(400, 300), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        return session;
    }

    private static async Task<string?> ClickTitleAsync(PageSession session, double x, double y)
    {
        var clicked = await session.ClickAsync(x, y);
        clicked.IsOk.Should().BeTrue();
        return clicked.Value.Title;
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-agreement-" + Guid.NewGuid());

        public Pages() => System.IO.Directory.CreateDirectory(Directory);

        public string Write(string name, string html)
        {
            var path = Path.Combine(Directory, name);
            File.WriteAllText(path, "<!doctype html><html><head></head><body>" + html + "</body></html>");
            return new Uri(path).AbsoluteUri;
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
