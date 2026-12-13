// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// Hit testing and geometry reach the elements inside an inline
/// <c>&lt;svg&gt;</c>, which has one box for the whole drawing.
/// </summary>
[TestClass]
[Spec("svg2", "https://www.w3.org/TR/SVG2/interact.html#PointerEventsProp", "15.6")]
public sealed class InlineSvgHitTests
{
    private static readonly (byte, byte, byte, byte) Red = (255, 0, 0, 255);
    private static readonly (byte, byte, byte, byte) Blue = (0, 0, 255, 255);

    private static async Task<PageSession> OpenAsync(Pages files, string body)
    {
        var url = files.Write("svg.html",
            "<style>body{margin:0;background:#fff}svg{display:block}#out{position:absolute;top:0;left:110px}</style><p id=out></p>" + body);
        var session = new PageSession(new RenderOptions(new ViewportSize(200, 120), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        return session;
    }

    private static async Task<string> OutAsync(PageSession session) => (await session.QueryAsync("#out")).Single().Text;

    [SpecFact]
    [DataRow("""<rect id="r" x="10" y="10" width="50" height="50"/>""", 20, 20, "r")]
    [DataRow("""<rect id="r" x="10" y="10" width="50" height="50"/>""", 80, 80, "s")]
    [DataRow("""<circle id="c" cx="50" cy="50" r="40"/>""", 50, 50, "c")]
    [DataRow("""<circle id="c" cx="50" cy="50" r="40"/>""", 14, 14, "s")]
    [DataRow("""<circle id="c" cx="50" cy="50" r="40" pointer-events="bounding-box"/>""", 14, 14, "c")]
    [DataRow("""<rect id="r" width="20" height="20" transform="translate(60 60)"/>""", 70, 70, "r")]
    [DataRow("""<rect id="r" width="20" height="20" transform="translate(60 60)"/>""", 10, 10, "s")]
    [DataRow("""<rect id="r" x="20" y="20" width="60" height="60" fill="none" stroke="#000" stroke-width="10"/>""", 50, 50, "s")]
    [DataRow("""<rect id="r" x="20" y="20" width="60" height="60" fill="none" stroke="#000" stroke-width="10"/>""", 17, 50, "r")]
    [DataRow("""<rect id="r" x="20" y="20" width="60" height="60" fill="none" stroke="#000" pointer-events="fill"/>""", 50, 50, "r")]
    [DataRow("""<rect id="r" x="20" y="20" width="60" height="60" fill="none" stroke="#000" pointer-events="stroke"/>""", 50, 50, "s")]
    [DataRow("""<rect id="r" width="100" height="100" pointer-events="none"/>""", 50, 50, "s")]
    [DataRow("""<rect id="r" width="100" height="100" visibility="hidden"/>""", 50, 50, "s")]
    [DataRow("""<rect id="r" width="100" height="100" visibility="hidden" pointer-events="all"/>""", 50, 50, "r")]
    [DataRow("""<path id="p" d="M10 10H90V90H10Z M30 30H70V70H30Z" fill-rule="evenodd"/>""", 50, 50, "s")]
    [DataRow("""<path id="p" d="M10 10H90V90H10Z M30 30H70V70H30Z" fill-rule="evenodd"/>""", 20, 20, "p")]
    [DataRow("""<path id="p" d="M10 10H90V90H10Z M30 30H70V70H30Z"/>""", 50, 50, "p")]
    [DataRow("""<clipPath id="k"><circle cx="50" cy="50" r="20"/></clipPath><rect id="r" width="100" height="100" clip-path="url(#k)"/>""", 50, 50, "r")]
    [DataRow("""<clipPath id="k"><circle cx="50" cy="50" r="20"/></clipPath><rect id="r" width="100" height="100" clip-path="url(#k)"/>""", 10, 10, "s")]
    [DataRow("""<rect id="a" width="60" height="60"/><rect id="b" x="40" y="40" width="60" height="60"/>""", 50, 50, "b")]
    [DataRow("""<defs><rect id="t" width="50" height="50"/></defs><use id="u" href="#t" x="50" y="50"/>""", 75, 75, "u")]
    [DataRow("""<g id="g" transform="scale(2)"><rect id="r" width="20" height="20"/></g>""", 30, 30, "r")]
    [DataRow("""<g transform="scale(4)"><rect id="r" x="5" y="5" width="15" height="15" fill="none" stroke="#000" stroke-width="2" vector-effect="non-scaling-stroke"/></g>""", 17, 50, "s")]
    [DataRow("""<g transform="scale(4)"><rect id="r" x="5" y="5" width="15" height="15" fill="none" stroke="#000" stroke-width="2" vector-effect="non-scaling-stroke"/></g>""", 20, 50, "r")]
    [DataRow("""<style>.thin{vector-effect:non-scaling-stroke}</style><g transform="scale(4)"><rect id="r" class="thin" x="5" y="5" width="15" height="15" fill="none" stroke="#000" stroke-width="2"/></g>""", 17, 50, "s")]
    [DataRow("""<line id="l" x1="0" y1="50" x2="100" y2="50" stroke="#000" stroke-width="10" stroke-dasharray="10 10"/>""", 5, 50, "l")]
    [DataRow("""<line id="l" x1="0" y1="50" x2="100" y2="50" stroke="#000" stroke-width="10" stroke-dasharray="10 10"/>""", 15, 50, "s")]
    [DataRow("""<line id="l" x1="20" y1="50" x2="80" y2="50" stroke="#000" stroke-width="10"/>""", 17, 50, "s")]
    [DataRow("""<line id="l" x1="20" y1="50" x2="80" y2="50" stroke="#000" stroke-width="10" stroke-linecap="square"/>""", 17, 50, "l")]
    [DataRow("""<text id="t" x="10" y="40" font-size="30">Hi</text>""", 15, 30, "t")]
    [DataRow("""<text id="t" x="10" y="40" font-size="30">Hi</text>""", 90, 90, "s")]
    [DataRow("""<text x="10" y="40" font-size="30">A<tspan id="t">BC</tspan></text>""", 45, 30, "t")]
    [DataRow("""<image id="i" x="50" y="50" width="40" height="40" href="data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg'/%3E"/>""", 70, 70, "i")]
    [DataRow("""<image id="i" x="50" y="50" width="40" height="40" href="data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg'/%3E"/>""", 20, 20, "s")]
    public async Task Element_from_point_reaches_the_shape_under_the_point(string content, int x, int y, string expected)
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, $$"""
            <svg id="s" width="100" height="100">{{content}}</svg>
            <script>
              var hit = document.elementFromPoint({{x}}, {{y}});
              document.getElementById('out').textContent = hit ? hit.id : 'null';
            </script>
            """);

        (await OutAsync(session)).Should().Be(expected);
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-scrollintoview", "7")]
    [DataRow("")]
    [DataRow("#box{height:100px;overflow:auto}")]
    public async Task Scroll_into_view_brings_an_svg_child_to_the_top(string scroller)
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, $$"""
            <style>{{scroller}}</style>
            <div id="box"><div style="height:300px"></div>
            <svg id="s" width="100" height="400"><rect id="r" y="200" width="50" height="50"/></svg>
            <div style="height:600px"></div></div>
            <script>
              var r = document.getElementById('r');
              r.scrollIntoView();
              document.getElementById('out').textContent = Math.round(r.getBoundingClientRect().top);
            </script>
            """);

        (await OutAsync(session)).Should().Be("0");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-document-elementsfrompoint", "5")]
    public async Task Elements_from_point_lists_the_shapes_under_the_point_topmost_first()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <svg id="s" width="100" height="100"><rect id="a" width="60" height="60"/>
            <g><rect id="b" x="20" y="20" width="60" height="60"/><rect id="c" x="70" y="70" width="20" height="20"/></g></svg>
            <script>
              document.getElementById('out').textContent =
                document.elementsFromPoint(40, 40).map(function (e) { return e.id || e.localName; }).join(',');
            </script>
            """);

        (await OutAsync(session)).Should().Be("b,a,s,body,html");
    }

    [SpecFact]
    public async Task Hits_among_many_shapes_follow_paint_order_and_moves()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <svg id="s" width="100" height="100"><g id="g" transform="translate(2 2)"></g></svg>
            <script>
              var g = document.getElementById('g');
              for (var i = 0; i < 100; i++) {
                var r = document.createElementNS('http://www.w3.org/2000/svg', 'rect');
                r.id = 'r' + i; r.setAttribute('x', (i % 10) * 9); r.setAttribute('y', Math.floor(i / 10) * 9);
                r.setAttribute('width', 7); r.setAttribute('height', 7);
                g.appendChild(r);
              }
              g.insertAdjacentHTML('beforeend', '<circle id="c" cx="48" cy="48" r="6"/>');
              function at(x, y) { return document.elementFromPoint(x, y).id; }
              var before = [at(3, 3), at(10, 3), at(50, 50), at(85, 85), at(91, 91)];
              document.getElementById('r0').setAttribute('x', '90');
              document.getElementById('g').setAttribute('transform', 'translate(1 1)');
              document.getElementById('out').textContent = before.concat([at(3, 3), at(92, 3), at(85, 85)]).join(',');
            </script>
            """);

        (await OutAsync(session)).Should().Be("r0,s,c,r99,s,s,r0,r99");
    }

    [SpecFact]
    public async Task A_view_box_scales_the_hit_area()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <svg id="s" width="100" height="100" viewBox="0 0 50 50"><rect id="r" width="25" height="25"/></svg>
            <script>
              document.getElementById('out').textContent =
                document.elementFromPoint(40, 40).id + ',' + document.elementFromPoint(60, 60).id;
            </script>
            """);

        (await OutAsync(session)).Should().Be("r,s");
    }

    [SpecFact]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-hover-pseudo", "9.2")]
    public async Task Hovering_a_shape_matches_hover_on_that_shape_alone()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <style>rect{fill:#ff0000}rect:hover{fill:#0000ff}</style>
            <svg width="100" height="100"><rect width="50" height="100"/><rect x="50" width="50" height="100"/></svg>
            """);

        await session.MoveAsync(25, 50);
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(25, 50).Should().Be(Blue);
        frame.GetPixel(75, 50).Should().Be(Red);
    }

    [SpecFact]
    [Spec("uievents", "https://www.w3.org/TR/uievents/#event-type-click", "3.4.3.1")]
    public async Task A_click_targets_the_shape_under_the_point()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <svg width="100" height="100"><rect id="a" width="50" height="100"/><rect id="b" x="50" width="50" height="100"/></svg>
            <script>
              document.addEventListener('click', function (e) { document.getElementById('out').textContent += e.target.id; });
            </script>
            """);

        await session.ClickAsync(75, 50);
        await session.ClickAsync(25, 50);

        (await OutAsync(session)).Should().Be("ba");
    }

    [SpecFact]
    [Spec("uievents", "https://www.w3.org/TR/uievents/#event-type-click", "3.4.3.1")]
    public async Task A_selector_click_scrolls_to_and_clicks_a_shape()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <div style="height:400px"></div>
            <svg width="100" height="100"><rect id="a" width="50" height="50"/><rect id="b" x="50" y="50" width="50" height="50"/></svg>
            <div style="height:400px"></div>
            <script>
              document.addEventListener('click', function (e) { document.getElementById('out').textContent = e.target.id; });
            </script>
            """);

        (await session.ClickAsync("#b")).IsOk.Should().BeTrue();

        (await OutAsync(session)).Should().Be("b");
    }

    [SpecFact]
    [Spec("cssom-view-1", "https://www.w3.org/TR/cssom-view-1/#dom-element-getboundingclientrect", "6")]
    [DataRow("", """<rect id="r" x="10" y="20" width="30" height="40"/>""", "15,25,30,40")]
    [DataRow("""viewBox="0 0 50 50" """, """<rect id="r" x="10" y="20" width="10" height="5"/>""", "25,45,20,10")]
    [DataRow("", """<g transform="translate(5 5)"><rect id="r" width="10" height="10" transform="rotate(90 5 5)"/></g>""", "10,10,10,10")]
    [DataRow("""style="transform:translateX(30px)" """, """<rect id="r" width="10" height="10"/>""", "35,5,10,10")]
    public async Task A_shape_reports_its_client_rect(string svgAttributes, string content, string expected)
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, $$"""
            <div style="padding:5px"><svg {{svgAttributes}}width="100" height="100">{{content}}</svg></div>
            <script>
              var b = document.getElementById('r').getBoundingClientRect();
              document.getElementById('out').textContent = [b.x, b.y, b.width, b.height].map(Math.round).join(',');
            </script>
            """);

        (await OutAsync(session)).Should().Be(expected);
    }

    [SpecFact]
    [Spec("svg2", "https://www.w3.org/TR/SVG2/types.html#InterfaceSVGGraphicsElement", "4.6")]
    [DataRow("""<rect id="r" x="10" y="20" width="30" height="40" transform="translate(5 5)"/>""", "[b.x, b.y, b.width, b.height]", "10,20,30,40")]
    [DataRow("""<g id="r"><rect x="10" y="20" width="5" height="5"/><rect x="30" width="5" height="5" transform="translate(0 10)"/></g>""", "[b.x, b.y, b.width, b.height]", "10,10,25,15")]
    [DataRow("""<rect id="r" width="10" height="10" transform="translate(5 5)"/>""", "[c.a, c.b, c.c, c.d, c.e, c.f]", "2,0,0,2,10,10")]
    [DataRow("""<rect id="r" width="10" height="10" transform="translate(5 5)"/>""", "[s.a, s.b, s.c, s.d, s.e, s.f]", "2,0,0,2,15,15")]
    [DataRow("""<path id="r" d="M0 0H30V40"/>""", "[r.getTotalLength()]", "70")]
    [DataRow("""<circle id="r" r="10"/>""", "[r.getTotalLength()]", "63")]
    [DataRow("""<path id="r" d="M0 0H30V40"/>""", "[r.getPointAtLength(40).x, r.getPointAtLength(40).y, r.getPointAtLength(99).y]", "30,10,40")]
    [DataRow("""<rect id="r" x="10" y="20" width="30" height="40"/>""", "[r.isPointInFill({x: 15, y: 25}), r.isPointInFill({x: 5, y: 5})]", "true,false")]
    [DataRow("""<path id="r" d="M0 0H40V40H0Z M10 10H30V30H10Z" fill-rule="evenodd"/>""", "[r.isPointInFill({x: 20, y: 20}), r.isPointInFill({x: 5, y: 5})]", "false,true")]
    [DataRow("""<rect id="r" x="10" y="20" width="30" height="40" stroke-width="4"/>""", "[r.isPointInStroke({x: 11, y: 30}), r.isPointInStroke({x: 20, y: 30})]", "true,false")]
    [DataRow("""<path id="r" d="M0 10H40" stroke-width="4" stroke-dasharray="10 10"/>""", "[r.isPointInStroke({x: 5, y: 10}), r.isPointInStroke({x: 15, y: 10})]", "true,false")]
    [DataRow("""<path id="r" d="M10 10H40" stroke-width="4" stroke-linecap="square"/>""", "[r.isPointInStroke({x: 9, y: 10}), r.isPointInStroke({x: 7, y: 10})]", "true,false")]
    [DataRow("""<path id="r" d="M0 20L20 0L40 20" stroke-width="4"/>""", "[r.isPointInStroke({x: 20, y: -2.5})]", "true")]
    [DataRow("""<path id="r" d="M0 20L20 0L40 20" stroke-width="4" stroke-miterlimit="1"/>""", "[r.isPointInStroke({x: 20, y: -2.5})]", "false")]
    [DataRow("""<g stroke-dasharray="10 10"><path id="r" d="M0 10H40" stroke-width="4"/></g>""", "[r.isPointInStroke({x: 15, y: 10})]", "false")]
    [DataRow("""<rect id="r" width="10" height="10" display="none"/>""", "[b.width, r.getCTM()]", "0,")]
    [DataRow("""<svg x="10" y="20"><rect id="r" width="10" height="10" transform="translate(5 5)"/></svg>""", "[c.a, c.b, c.c, c.d, c.e, c.f]", "1,0,0,1,15,25")]
    [DataRow("""<svg x="10" y="20"><rect id="r" width="10" height="10" transform="translate(5 5)"/></svg>""", "[s.a, s.b, s.c, s.d, s.e, s.f]", "2,0,0,2,35,55")]
    public async Task Geometry_methods_measure_an_element(string content, string expression, string expected)
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, $$"""
            <div style="padding:5px"><svg width="100" height="100" viewBox="0 0 50 50">{{content}}</svg></div>
            <script>
              var r = document.getElementById('r');
              var b = r.getBBox(), c = r.getCTM(), s = r.getScreenCTM();
              document.getElementById('out').textContent =
                {{expression}}.map(function (v) { return typeof v === 'number' ? Math.round(v) : v; }).join(',');
            </script>
            """);

        (await OutAsync(session)).Should().Be(expected);
    }

    [SpecFact]
    [Spec("svg2", "https://www.w3.org/TR/SVG2/types.html#__svg__SVGGraphicsElement__getScreenCTM", "4.6")]
    public async Task The_screen_matrix_follows_css_transforms_around_the_svg()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <div style="transform:translate(10px,4px) rotate(90deg);transform-origin:0 0;margin-left:60px">
            <svg width="50" height="50"><rect id="r" width="10" height="10" transform="translate(5 5)"/></svg></div>
            <script>
              var s = document.getElementById('r').getScreenCTM();
              document.getElementById('out').textContent = [s.a, s.b, s.c, s.d, s.e, s.f].map(Math.round).join(',');
            </script>
            """);

        (await OutAsync(session)).Should().Be("0,1,-1,0,65,9");
    }

    [SpecFact]
    [Spec("intersection-observer", "https://www.w3.org/TR/intersection-observer/#calculate-intersection-rect-algo", "3.2.8")]
    public async Task An_intersection_observer_sees_a_shape_scroll_into_view()
    {
        using var files = new Pages();
        await using var session = await OpenAsync(files, """
            <div style="height:200px"></div>
            <svg width="100" height="100"><rect id="r" x="50" y="50" width="20" height="20"/></svg>
            <div style="height:400px"></div>
            <script>
              new IntersectionObserver(function (entries) {
                var e = entries[entries.length - 1];
                document.getElementById('out').textContent = e.isIntersecting + ':' + Math.round(e.boundingClientRect.top);
              }).observe(document.getElementById('r'));
            </script>
            """);

        await session.AdvanceAsync();
        var before = await OutAsync(session);
        await session.ScrollAsync(10, 10, 0, 200);
        await session.AdvanceAsync();

        before.Should().Be("false:250");
        (await OutAsync(session)).Should().Be("true:50");
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-svg-hit-" + Guid.NewGuid());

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
