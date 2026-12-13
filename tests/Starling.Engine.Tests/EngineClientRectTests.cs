// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// CSSOM View geometry that script reads from a live page: client rects in
/// viewport coordinates under document and nested scrolling, per-fragment
/// rects of inline boxes and text ranges, and the APIs derived from them.
/// Each page writes what it read into <c>document.title</c>.
/// </summary>
[TestClass]
public sealed class EngineClientRectTests
{
    private const string Script = """
        function f(n) { return Math.round(n * 100) / 100; }
        function r(b) { return f(b.left) + ',' + f(b.top) + ',' + f(b.width) + ',' + f(b.height); }
        function $(id) { return document.getElementById(id); }
        """;

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-getboundingclientrect", "7")]
    public async Task getBoundingClientRect_is_relative_to_the_scrolled_viewport()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0;height:3000px}</style>
            <div id=a style="position:absolute;left:10px;top:300px;width:50px;height:40px"></div>
            <div id=fixed style="position:fixed;left:20px;top:30px;width:10px;height:10px"></div>
            <script>
            window.scrollTo(5, 100);
            document.title = 'a=' + r($('a').getBoundingClientRect()) + ' fixed=' + r($('fixed').getBoundingClientRect())
                + ' scroll=' + window.scrollX + ',' + window.scrollY + ',' + window.pageYOffset;
            </script>
            """, width: 400, height: 300);

        title.Should().Be("a=10,200,50,40 fixed=20,30,10,10 scroll=0,100,100");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#images-3", "15.4.2")]
    public async Task A_broken_inline_img_with_alt_has_the_rect_of_its_text()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0;font:16px/20px sans-serif}</style>
            <div style="width:400px"><img id=e src="missing.png" width="1280" height="900" alt="alt text" style="max-width:100%;height:auto"></div>
            <div><span id=s>alt text</span></div>
            <script>
            addEventListener('load', () => {
                const e = $('e').getBoundingClientRect(), s = $('s').getBoundingClientRect();
                const hit = document.elementFromPoint(e.left + e.width / 2, e.top + e.height / 2);
                document.title = (e.width > 0 && f(e.width) === f(s.width) && f(e.height) === f(s.height))
                    + ' ' + $('e').getClientRects().length + ' ' + (hit && hit.id);
            });
            </script>
            """, width: 800, height: 600);

        title.Should().Be("true 1 e");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-getclientrects", "7")]
    public async Task Client_rects_inside_a_scrolled_container_subtract_its_offset_and_are_not_clipped()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0}</style>
            <div id=outer style="height:20px"></div>
            <div id=sc style="overflow:auto;width:100px;height:100px;border:5px solid">
              <div style="height:150px"></div>
              <div id=t style="height:300px"></div>
            </div>
            <script>
            $('sc').scrollTop = 120;
            document.title = 't=' + r($('t').getBoundingClientRect()) + ' n=' + $('t').getClientRects().length
                + ' offsetTop=' + $('t').offsetTop;
            </script>
            """, width: 400, height: 300);

        // 20 (spacer) + 5 (border) + 150 (sibling) - 120 (scroll) = 55; the
        // rect keeps its full height although the scroller clips it.
        title.Should().Be("t=5,55,100,300 n=1 offsetTop=175");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-getclientrects", "7")]
    public async Task Client_rects_follow_an_empty_grid_through_columns()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body { margin: 0 }</style>
            <div id=columns style="width:100px; height:100px; columns:2; column-gap:0">
              <div id=grid style="display:grid; height:200px"></div>
            </div>
            <script>
            function rects() {
                const pieces = $('grid').getClientRects(), values = [];
                for (let i = 0; i < pieces.length; i++) values.push(r(pieces[i]));
                return values.join('/');
            }
            const fragmented = rects();
            $('columns').style.columnCount = 'auto';
            document.title = fragmented + ';' + rects();
            </script>
            """, width: 400, height: 300);

        title.Should().Be("0,0,50,100/50,0,50,100;0,0,100,200");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-getclientrects", "7")]
    public async Task Inline_element_reports_one_rect_per_line_fragment()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:8px;font:16px/20px sans-serif}p{margin:0 0 8px}</style>
            <p>before <span id=s>inline span</span> after</p>
            <p style="width:120px">before <span id=w>a span that wraps over lines</span></p>
            <script>
            var s = $('s').getBoundingClientRect(), w = $('w').getClientRects(), wb = $('w').getBoundingClientRect();
            var lines = [];
            for (var i = 0; i < w.length; i++) lines.push(r(w[i]));
            document.title = [
                's.left>8=' + (s.left > 8), 's.width>0=' + (s.width > 0), 's.height>0=' + (s.height > 0),
                's.n=' + $('s').getClientRects().length,
                'offsetLeft=' + ($('s').offsetLeft === Math.round(s.left)), 'offsetWidth=' + ($('s').offsetWidth === Math.round(s.width)),
                'w.n=' + w.length,
                'w.first.left>8=' + (w[0].left > 8), 'w.second.left=' + f(w[1].left),
                'union.left=' + f(wb.left), 'union.top=' + f(wb.top) + '/' + f(w[0].top),
                'union.bottom=' + (f(wb.bottom) === f(w[w.length - 1].bottom)),
                'w.offsetLeft=' + ($('w').offsetLeft === Math.round(w[0].left)),
            ].join(' ');
            </script>
            """, width: 800, height: 600);

        title.Should().Contain("s.left>8=true s.width>0=true s.height>0=true s.n=1 offsetLeft=true offsetWidth=true");
        title.Should().Contain("w.n=3 w.first.left>8=true w.second.left=8 union.left=8");
        title.Should().Contain("union.bottom=true w.offsetLeft=true");
        title.Should().MatchRegex(@"union\.top=(?<t>[\d.]+)/\k<t> ");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-getclientrects", "7")]
    public async Task Inline_element_around_a_replaced_element_and_display_none_element()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:8px;font:16px/20px sans-serif}</style>
            <div>x <a id=a href="#"><img id=img style="width:30px;height:30px;vertical-align:top"></a></div>
            <div id=none style="display:none">hidden</div>
            <script>
            var a = $('a').getBoundingClientRect(), img = $('img').getBoundingClientRect();
            document.title = 'a.n=' + $('a').getClientRects().length + ' a.left=' + (f(a.left) === f(img.left))
                + ' a.width=' + (f(a.width) === f(img.width)) + ' none.n=' + $('none').getClientRects().length
                + ' none=' + r($('none').getBoundingClientRect());
            </script>
            """, width: 800, height: 600);

        title.Should().Be("a.n=1 a.left=true a.width=true none.n=0 none=0,0,0,0");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-range-getclientrects", "9")]
    public async Task Range_rects_cover_only_the_selected_characters_with_the_text_height()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:8px}#d{width:100px;font:16px/20px sans-serif}</style>
            <div id=d>aaaa bbbb cccc dddd eeee ffff</div>
            <script>
            var t = $('d').firstChild, range = document.createRange();
            range.selectNodeContents(t);
            var whole = range.getClientRects(), wholeBox = range.getBoundingClientRect();
            range.setStart(t, 0); range.setEnd(t, 2);
            var aa = range.getClientRects(), aaBox = range.getBoundingClientRect();
            range.setStart(t, 5); range.setEnd(t, 9);
            var bb = range.getBoundingClientRect();
            document.title = [
                'whole.n=' + whole.length, 'aa.n=' + aa.length,
                'aa.left=' + f(aaBox.left), 'aa.narrower=' + (aaBox.width < whole[0].width / 4),
                'bb.after=' + (bb.left > aaBox.right), 'bb.top=' + (f(bb.top) === f(aaBox.top)),
                'height<20=' + (aaBox.height < 20 && aaBox.height > 14),
                'wholeBox.height<60=' + (wholeBox.height < 60),
            ].join(' ');
            </script>
            """, width: 800, height: 600);

        title.Should().Be("whole.n=3 aa.n=1 aa.left=8 aa.narrower=true bb.after=true bb.top=true height<20=true wholeBox.height<60=true");
    }

    // As in Chrome: one zero-width rect at the boundary, on the next line when
    // the boundary follows the space that wraps a line, and no rect when the
    // boundary is between element children.
    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-range-getclientrects", "9")]
    public async Task Collapsed_range_in_text_returns_one_zero_width_rect_at_the_offset()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:8px}#d{width:100px;font:16px/20px sans-serif}</style>
            <div id=d>aaaa bbbb cccc dddd eeee ffff</div>
            <div id=sp style="font:16px/20px sans-serif">a   b</div>
            <div id=g><b>x</b><i>y</i></div><div id=e></div>
            <script>
            var t = $('d').firstChild;
            function eq(a, b) { return Math.abs(a - b) < 0.01; }
            function span(node, s, e) { var g = document.createRange(); g.setStart(node, s); g.setEnd(node, e); return g; }
            function at(node, o) {
                var g = span(node, o, o), l = g.getClientRects();
                return l.length === 1 && l[0].width === 0 && r(l[0]) === r(g.getBoundingClientRect()) ? l[0] : { left: NaN, top: NaN, height: NaN };
            }
            function on(c, x, line) { return eq(c.left, x) && eq(c.top, line.top) && eq(c.height, line.height); }
            var lines = span(t, 0, t.data.length).getClientRects(), aa = span(t, 0, 2).getBoundingClientRect();
            var sp = $('sp').firstChild, a = span(sp, 0, 1).getBoundingClientRect(), b = span(sp, 4, 5).getBoundingClientRect();
            var sel = getSelection();
            sel.collapse(t, 2);
            var selected = sel.getRangeAt(0).getClientRects();
            function none(node, o) { var g = span(node, o, o); return g.getClientRects().length + '/' + r(g.getBoundingClientRect()); }
            document.title = [
                'lines=' + lines.length,
                'c0=' + on(at(t, 0), lines[0].left, aa), 'c2=' + on(at(t, 2), aa.right, aa),
                'c9=' + on(at(t, 9), lines[0].right, lines[0]), 'c10=' + on(at(t, 10), lines[1].left, lines[1]),
                'end=' + on(at(t, t.data.length), lines[2].right, lines[2]),
                'sp1=' + eq(at(sp, 1).left, a.right), 'sp2=' + eq(at(sp, 2).left, b.left), 'sp3=' + eq(at(sp, 3).left, b.left),
                'sel=' + (selected.length === 1 && r(selected[0]) === r(at(t, 2))),
                'elem=' + none($('g'), 1), 'empty=' + none($('e'), 0),
            ].join(' ');
            </script>
            """, width: 800, height: 600);

        title.Should().Be("lines=3 c0=true c2=true c9=true c10=true end=true sp1=true sp2=true sp3=true sel=true elem=0/0,0,0,0 empty=0/0,0,0,0");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-range-getclientrects", "9")]
    public async Task Collapsed_range_in_right_to_left_text_sits_on_the_edge_between_its_characters()
    {
        // Each boundary is located against the engine's own character rects,
        // so the check holds for either visual order of the characters.
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:8px}</style>
            <div id=d dir=rtl style="width:200px;font:16px/20px sans-serif">&#x05D0;&#x05D1;&#x05D2;</div>
            <script>
            var t = $('d').firstChild;
            function eq(a, b) { return Math.abs(a - b) < 0.01; }
            function span(s, e) { var g = document.createRange(); g.setStart(t, s); g.setEnd(t, e); return g.getBoundingClientRect(); }
            function shared(x, y) { return eq(x.right, y.left) ? x.right : eq(x.left, y.right) ? x.left : NaN; }
            function outer(x, y) { return eq(x.right, y.left) ? x.left : eq(x.left, y.right) ? x.right : NaN; }
            var a = span(0, 1), b = span(1, 2), c = span(2, 3), c1 = span(1, 1);
            document.title = [
                'c0=' + eq(span(0, 0).left, outer(a, b)), 'c1=' + eq(c1.left, shared(a, b)),
                'c2=' + eq(span(2, 2).left, shared(b, c)), 'c3=' + eq(span(3, 3).left, outer(c, b)),
                'width=' + c1.width, 'top=' + (c1.top === a.top && c1.height === a.height),
            ].join(' ');
            </script>
            """, width: 800, height: 600);

        title.Should().Be("c0=true c1=true c2=true c3=true width=0 top=true");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-range-getclientrects", "9")]
    public async Task Collapsed_range_rect_follows_transformed_and_scrolled_ancestors()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0;font:16px/20px sans-serif}</style>
            <div id=sc style="overflow:auto;width:200px;height:50px;margin-top:10px">
              <div style="height:100px"></div>
              <div style="transform:translate(30px,5px) scale(2);transform-origin:0 0"><span id=s>abcd</span></div>
            </div>
            <script>
            $('sc').scrollTop = 60;
            var t = $('s').firstChild;
            function span(s, e) { var g = document.createRange(); g.setStart(t, s); g.setEnd(t, e); return g.getBoundingClientRect(); }
            var ab = span(0, 2), c = span(2, 2), c0 = span(0, 0);
            document.title = [
                'x=' + (f(c.left) === f(ab.right)), 'top=' + f(c.top) + '/' + f(ab.top), 'height=' + (f(c.height) === f(ab.height)),
                'scaled=' + (ab.height > 30), 'c0=' + f(c0.left), 'width=' + c.width,
            ].join(' ');
            </script>
            """, width: 400, height: 300);

        // The line box starts at 10 + 100 - 60 + 5 = 55; the content area sits inside it.
        title.Should().MatchRegex(@"^x=true top=(?<t>5\d(\.\d+)?)/\k<t> height=true scaled=true c0=30 width=0$");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-mouseevent-offsetx", "10")]
    public async Task MouseEvent_offsetX_and_offsetY_use_the_scrolled_target_position()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0;height:3000px}</style>
            <div id=t style="position:absolute;left:40px;top:500px;width:100px;height:100px;border:2px solid"></div>
            <script>
            window.scrollTo(0, 450);
            var seen = '';
            $('t').addEventListener('click', function (e) { seen = e.offsetX + ',' + e.offsetY; });
            $('t').dispatchEvent(new MouseEvent('click', { clientX: 52, clientY: 72 }));
            document.title = 'offset=' + seen;
            </script>
            """, width: 400, height: 300);

        // The padding edge sits at (42, 502) in the document and (42, 52) in the viewport.
        title.Should().Be("offset=10,20");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-document-elementfrompoint", "5")]
    public async Task elementFromPoint_finds_content_scrolled_inside_a_container()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0}</style>
            <div id=sc style="overflow:auto;width:100px;height:100px">
              <div id=top style="height:150px"></div>
              <div id=low style="height:150px"></div>
            </div>
            <script>
            $('sc').scrollTop = 120;
            document.title = 'at=' + document.elementFromPoint(10, 50).id;
            </script>
            """, width: 400, height: 300);

        title.Should().Be("at=low");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-scrollintoview", "7")]
    public async Task scrollIntoView_aligns_through_nested_scrollers_and_the_viewport()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0;height:3000px}</style>
            <div style="height:1000px"></div>
            <div id=sc style="overflow:auto;width:100px;height:100px">
              <div style="height:400px"></div>
              <div id=t style="height:20px"></div>
              <div style="height:400px"></div>
            </div>
            <script>
            $('t').scrollIntoView({ block: 'start' });
            var start = $('sc').scrollTop + '/' + window.scrollY + '/' + f($('t').getBoundingClientRect().top);
            $('t').scrollIntoView({ block: 'end' });
            var end = f($('t').getBoundingClientRect().bottom);
            $('t').scrollIntoView({ block: 'center' });
            var center = f($('t').getBoundingClientRect().top);
            document.title = 'start=' + start + ' end=' + end + ' center=' + center;
            </script>
            """, width: 400, height: 300);

        // End: the scroller aligns t's bottom with its port bottom (sc top +
        // 100), then the viewport aligns that with its own bottom (300).
        title.Should().Be("start=400/1000/0 end=300 center=140");
    }

    [TestMethod]
    public async Task Lazy_load_observer_fires_after_the_host_or_script_scrolls_the_target_into_view()
    {
        using var files = new Pages();
        var url = files.Write("lazy.html", """
            <style>body{margin:0}.spacer{height:2000px}.t{height:50px}</style>
            <div class=spacer></div><div id=host class=t></div>
            <div class=spacer></div><div id=script class=t></div>
            <script>
            var log = [];
            var io = new IntersectionObserver(function (entries) {
              entries.forEach(function (e) { log.push(e.target.id + ':' + e.isIntersecting); });
              document.title = log.join(' ');
            });
            io.observe(document.getElementById('host'));
            io.observe(document.getElementById('script'));
            document.addEventListener('click', function () { window.scrollTo(0, 3900); });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 0);
        (await session.GetStateAsync()).Title.Should().Be("host:false script:false");

        await session.ScrollToAsync(0, 1900);
        await session.AdvanceAsync(clock, 16);
        (await session.GetStateAsync()).Title.Should().Be("host:false script:false host:true");

        await session.ClickAsync(10, 10);
        await session.AdvanceAsync(clock, 32);
        (await session.GetStateAsync()).Title.Should().Be("host:false script:false host:true host:false script:true");
    }

    [SpecFact]
    [Spec("intersection-observer", "https://w3c.github.io/IntersectionObserver/#calculate-intersection-rect-algo", "3.2.8")]
    public async Task Observer_clips_by_each_ancestor_scroller_up_to_an_element_root()
    {
        using var files = new Pages();
        var url = files.Write("io.html", """
            <style>body{margin:0} div{box-sizing:border-box}</style>
            <div id=root style="overflow:hidden;width:100px;height:100px;border:5px solid;position:relative">
              <div id=clip style="overflow:hidden;width:50px;height:50px">
                <div id=part style="margin:40px 0 0 40px;width:40px;height:40px"></div>
                <div id=hidden style="width:40px;height:40px"></div>
                <div id=escape style="position:absolute;left:60px;top:60px;width:10px;height:10px"></div>
              </div>
            </div>
            <script>
            function f(n) { return Math.round(n * 100) / 100; }
            function r(b) { return f(b.left) + ',' + f(b.top) + ',' + f(b.width) + ',' + f(b.height); }
            var log = {};
            var io = new IntersectionObserver(function (entries) {
              entries.forEach(function (e) {
                log[e.target.id] = e.isIntersecting + ' ' + f(e.intersectionRatio) + ' ' + r(e.intersectionRect);
                log.root = r(e.rootBounds);
              });
              document.title = ['part', 'hidden', 'escape', 'root'].map(function (k) { return k + '=' + log[k]; }).join(' | ');
            }, { root: document.getElementById('root') });
            ['part', 'hidden', 'escape'].forEach(function (id) { io.observe(document.getElementById(id)); });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(300, 300), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 16);

        // part (45..85) is cut to clip's 5..55 box; hidden sits below clip's
        // bottom; escape's containing block is the root, so clip does not cut
        // it. The root bounds are root's padding box.
        (await session.GetStateAsync()).Title.Should().Be(
            "part=true 0.06 45,45,10,10 | hidden=false 0 0,0,0,0 | escape=true 1 65,65,10,10 | root=5,5,90,90");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-getclientrects", "7")]
    [Spec("css-transforms-1", "https://drafts.csswg.org/css-transforms-1/#transform-rendering", "6")]
    public async Task Client_rects_are_the_bounding_boxes_of_transformed_fragments()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0;font:16px/20px sans-serif} div{box-sizing:border-box}</style>
            <div id=rot style="position:absolute;left:50px;top:50px;width:100px;height:100px;transform:rotate(45deg)"></div>
            <div id=outer style="position:absolute;left:200px;top:0;width:100px;height:100px;transform:scale(2);transform-origin:0 0">
              <div id=inner style="margin:10px 0 0 10px;width:20px;height:30px;transform:translate(5px,5px)"></div>
              <span id=sp>ab</span>
            </div>
            <script>
            var sp = $('sp').getClientRects()[0], text = document.createRange();
            text.selectNodeContents($('sp').firstChild);
            var tr = text.getBoundingClientRect();
            document.title = [
                'rot=' + r($('rot').getBoundingClientRect()),
                'inner=' + r($('inner').getBoundingClientRect()),
                'innerRects=' + r($('inner').getClientRects()[0]),
                'sp.left=' + f(sp.left), 'sp.top>=80=' + (sp.top >= 80),
                'text.h=' + (tr.height > 28 && tr.height <= 40), 'text.top>=60=' + (tr.top >= 60),
                'offset=' + $('inner').offsetLeft + ',' + $('inner').offsetTop + ',' + $('inner').offsetWidth + ',' + $('inner').offsetHeight,
                'client=' + $('outer').clientWidth + ',' + $('rot').offsetWidth,
            ].join(' ');
            </script>
            """, width: 800, height: 600);

        // rot: a 100px square turned 45deg about its centre (100, 100) spans
        // 50 * sqrt(2) on each side. inner: (10 + 5) * 2 = 30 from outer's
        // origin, 40x60 after the scale. The span's line sits below inner.
        title.Should().Be(
            "rot=29.29,29.29,141.42,141.42 inner=230,30,40,60 innerRects=230,30,40,60 sp.left=200 sp.top>=80=true "
            + "text.h=true text.top>=60=true offset=10,10,20,30 client=100,100");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-getboundingclientrect", "7")]
    [Spec("css-transforms-2", "https://drafts.csswg.org/css-transforms-2/#perspective-property", "6")]
    public async Task Client_rects_project_3d_transforms_through_the_parent_perspective()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0}</style>
            <div style="position:absolute;left:100px;top:100px;width:200px;height:200px;perspective:200px">
              <div id=t style="margin:50px;width:100px;height:100px;transform:rotateY(60deg)"></div>
            </div>
            <script>
            var b = $('t').getBoundingClientRect(), q = $('t').getBoxQuads()[0];
            function p(pt) { return f(pt.x) + ',' + f(pt.y); }
            document.title = 'b=' + r(b) + ' quads=' + $('t').getBoxQuads().length + ' p1=' + p(q.p1) + ' p2=' + p(q.p2)
                + ' p3=' + p(q.p3) + ' p4=' + p(q.p4);
            </script>
            """, width: 800, height: 600);

        // The centre is (200, 200). The left edge comes toward the viewer
        // (z = 50 sin 60deg), so it grows by 200 / (200 - 43.3); the right
        // edge recedes and shrinks by 200 / (200 + 43.3).
        title.Should().Be("b=168.09,136.18,52.46,127.63 quads=1 p1=168.09,136.18 p2=220.55,158.9 p3=220.55,241.1 p4=168.09,263.82");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-getclientrects", "7")]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visudet.html#inline-non-replaced", "10.6.1")]
    public async Task Empty_inline_element_has_a_zero_width_rect_where_it_sits_on_its_line()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0} div{width:200px;font-size:20px}</style>
            <div><span id=a>ab</span><span id=e></span><span id=c>cd</span></div>
            <div style="text-align:center"><span id=lone></span></div>
            <script>
            var a = $('a').getBoundingClientRect(), e = $('e').getBoundingClientRect(), lone = $('lone').getBoundingClientRect();
            var line2 = $('lone').parentNode.getBoundingClientRect();
            document.title = 'rects=' + $('e').getClientRects().length + ' w=' + e.width + ' left=' + (e.left === a.right)
                + ' top=' + (e.top === a.top) + ' h=' + (e.height === a.height)
                + ' lone=' + f(lone.left) + ',' + f(lone.width) + ',' + (lone.height === a.height) + ',' + (lone.top >= line2.top);
            </script>
            """, width: 800, height: 600);

        title.Should().Be("rects=1 w=0 left=true top=true h=true lone=100,0,true,true");
    }

    [SpecFact]
    [Spec("css2", "https://www.w3.org/TR/CSS22/visudet.html#inline-non-replaced", "10.6.1")]
    public async Task Inline_element_holding_only_an_image_is_as_tall_as_its_font()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0} div{font-size:20px} img{width:30px;height:50px}</style>
            <div><span id=s><img src="data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='30' height='50'/%3E"></span><span id=t>x</span></div>
            <script>
            var s = $('s').getBoundingClientRect(), t = $('t').getBoundingClientRect(), i = document.querySelector('img').getBoundingClientRect();
            document.title = 'rects=' + $('s').getClientRects().length + ' w=' + f(s.width) + ' left=' + f(s.left)
                + ' h=' + (s.height === t.height) + ' top=' + (s.top === t.top) + ' img=' + f(i.height);
            </script>
            """, width: 800, height: 600);

        title.Should().Be("rects=1 w=30 left=0 h=true top=true img=50");
    }

    [SpecFact]
    [Spec("css-text-3", "https://drafts.csswg.org/css-text-3/#text-transform-property", "2.1")]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-range-getclientrects", "11")]
    public async Task Range_rects_map_source_offsets_to_transformed_and_collapsed_glyphs()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0} div{font-size:20px;white-space:nowrap}</style>
            <div><span id=u style="text-transform:uppercase">  a&szlig;   b</span></div>
            <div><span id=ss>SS</span> <span id=b>B</span></div>
            <script>
            var text = $('u').firstChild;
            function at(from, to) { var r = document.createRange(); r.setStart(text, from); r.setEnd(text, to); return r.getBoundingClientRect(); }
            function near(x, y) { return Math.abs(x - y) < 0.01; }
            var sharp = at(3, 4), gap = at(4, 7), last = at(7, 8), lead = at(0, 3), u = $('u').getBoundingClientRect();
            document.title = 'sharp=' + near(sharp.width, $('ss').getBoundingClientRect().width)
                + ' last=' + near(last.width, $('b').getBoundingClientRect().width) + ',' + near(last.right, u.right)
                + ' gap=' + near(gap.left, sharp.right) + ',' + near(gap.right, last.left)
                + ' lead=' + near(lead.left, u.left) + ',' + near(lead.right, sharp.left);
            </script>
            """, width: 800, height: 600);

        title.Should().Be("sharp=true last=true,true gap=true,true lead=true,true");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#the-geometryutils-interface", "11.1")]
    public async Task Text_and_document_nodes_have_box_quads_and_convert_methods()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0;font:20px/20px monospace}</style>
            <div id=d style="position:absolute;left:100px;top:50px;width:40px;height:40px"></div>
            <p id=p style="position:absolute;left:10px;top:200px;margin:0">ab</p>
            <script>
            function q(x) { return [x.p1, x.p2, x.p3, x.p4].map(function (p) { return Math.round(p.x) + ',' + Math.round(p.y); }).join(' '); }
            var text = $('p').firstChild;
            var tq = text.getBoxQuads();
            var dq = document.getBoxQuads({ relativeTo: $('d') });
            var fromDiv = text.convertPointFromNode({ x: 5, y: 5 }, $('d'));
            var docPoint = document.convertPointFromNode({ x: 5, y: 5 }, $('d'));
            var docRect = document.convertRectFromNode(new DOMRect(0, 0, 1, 1), text);
            document.title = 'text=' + tq.length + ':' + q(tq[0]) + ' doc=' + dq.length + ':' + q(dq[0])
                + ' fromDiv=' + Math.round(fromDiv.x) + ',' + Math.round(fromDiv.y)
                + ' docPoint=' + docPoint.x + ',' + docPoint.y + ' docRect=' + q(docRect);
            </script>
            """, width: 800, height: 600);

        title.Should().Be("text=1:10,200 34,200 34,220 10,220 doc=1:-100,-50 700,-50 700,550 -100,550"
            + " fromDiv=95,-145 docPoint=105,55 docRect=10,200 11,200 11,201 10,201");
    }

    [SpecFact]
    [Spec("css-tables-3", "https://drafts.csswg.org/css-tables-3/#bounding-box-assignment", "3.8")]
    public async Task Table_parts_report_their_grid_areas()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0} table{border-spacing:0} td{width:50px;height:20px;padding:0}</style>
            <table>
              <caption id=cap style="font-size:8px;line-height:10px;padding:0">c</caption>
              <colgroup id=g><col id=c1><col id=c2></colgroup><col id=c3>
              <thead id=h><tr id=r1><td id=d1></td><td></td><td></td></tr></thead>
              <tbody id=b><tr id=r2><td></td><td></td><td></td></tr></tbody>
            </table>
            <table id=t2 style="border-spacing:0 10px"><col id=c4><tbody><tr><td></td></tr></tbody><tbody><tr><td></td></tr></tbody></table>
            <script>
            document.title = ['cap', 'g', 'c1', 'c2', 'c3', 'h', 'r1', 'b', 'r2', 'd1', 'c4']
                .map(function (id) { return id + '=' + r($(id).getBoundingClientRect()); }).join(' ')
                + ' gap=' + document.elementFromPoint(25, 85).id;
            </script>
            """, width: 800, height: 600);

        title.Should().Be("cap=0,0,150,10 g=0,10,100,40 c1=0,10,50,40 c2=50,10,50,40 c3=100,10,50,40"
            + " h=0,10,150,20 r1=0,10,150,20 b=0,30,150,20 r2=0,30,150,20 d1=0,10,50,20 c4=0,60,50,50 gap=t2");
    }

    [SpecFact]
    [Spec("css-overflow-4", "https://drafts.csswg.org/css-overflow-4/#overflow-clip-margin")]
    public async Task Overflow_clip_adds_its_content_to_scrollable_overflow_up_to_its_clip_edge()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0} .sc{overflow:auto;width:100px;height:100px} .c{width:90px;height:50px}</style>
            <div id=margin class=sc><div class=c style="overflow:clip;overflow-clip-margin:20px"><div style="width:400px;height:400px"></div></div></div>
            <div id=axis class=sc><div class=c style="overflow-x:clip"><div style="width:400px;height:400px"></div></div></div>
            <script>
            function size(id) { var e = $(id); return e.scrollWidth + 'x' + e.scrollHeight; }
            document.title = 'margin=' + size('margin') + ' axis=' + size('axis');
            </script>
            """, width: 800, height: 600);

        title.Should().Be("margin=110x100 axis=100x400");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://drafts.csswg.org/css-overflow-3/#scrollable", "2.2")]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#scrolling-area", "4")]
    public async Task Scrollable_overflow_counts_reachable_sides_and_boxes_in_the_containing_block_chain()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0} .sc{overflow:auto;width:100px;height:100px}</style>
            <div id=outer style="position:relative;overflow:auto;width:300px;height:100px">
              <div id=escape class=sc><div style="position:absolute;left:500px;top:0;width:40px;height:40px"></div></div>
            </div>
            <div id=page class=sc><div style="position:absolute;left:2000px;top:0;width:40px;height:40px"></div></div>
            <div id=own class=sc style="position:relative"><div><div style="position:absolute;left:500px;top:0;width:40px;height:40px"></div></div></div>
            <div id=start class=sc><div style="margin:-80px 0 0 -80px;width:250px;height:250px"></div></div>
            <script>
            function size(id) { var e = $(id); return e.scrollWidth + 'x' + e.scrollHeight; }
            var start = $('start');
            start.scrollLeft = -50; start.scrollTop = -50;
            var before = start.scrollLeft + ',' + start.scrollTop;
            start.scrollLeft = 1000; start.scrollTop = 1000;
            document.title = 'escape=' + size('escape') + ' outer=' + size('outer')
                + ' doc=' + document.documentElement.scrollWidth + ' own=' + size('own') + ' start=' + size('start')
                + ' min=' + before + ' max=' + start.scrollLeft + ',' + start.scrollTop;
            </script>
            """, width: 800, height: 600);

        // A box that escapes the scroller to a containing block outside it
        // adds nothing to the scroller and is in its containing block's area. Overflow above and left of the padding box cannot be
        // reached in a left-to-right, top-to-bottom box, so only the 70px the
        // child reaches past the right and bottom edges counts.
        title.Should().Be("escape=100x100 outer=540x100 doc=2040 own=540x100 start=170x170 min=0,0 max=70,70");
    }

    [SpecFact]
    [Spec("css-flexbox-1", "https://drafts.csswg.org/css-flexbox-1/#flex-wrap-property", "5.2")]
    public async Task Wrap_reverse_stacks_lines_from_the_cross_end_and_swaps_cross_alignment()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0} .f{display:flex;flex-wrap:wrap-reverse;align-content:flex-start;align-items:flex-start} .f>div{flex:none}</style>
            <div id=row class=f style="width:300px;height:200px">
              <div id=a style="width:100px;height:30px"></div><div id=b style="width:100px;height:50px;align-self:flex-end"></div>
              <div id=c style="width:100px;height:30px;margin-top:auto"></div><div id=d style="width:100px;height:50px;margin-bottom:5px"></div>
            </div>
            <div id=col class=f style="flex-direction:column;width:300px;height:100px">
              <div id=e style="width:40px;height:50px"></div><div id=g style="width:50px;height:50px;align-self:flex-end"></div>
              <div id=h style="width:50px;height:50px"></div>
            </div>
            <div id=sc class=f style="overflow:auto;width:100px;height:50px">
              <div style="width:100px;height:40px"></div><div id=s2 style="width:100px;height:40px"></div>
            </div>
            <script>
            function at(id, base) { var r = $(id).getBoundingClientRect(), o = $(base).getBoundingClientRect(); return id + '=' + (r.left - o.left) + ',' + (r.top - o.top); }
            var sc = $('sc');
            var range = sc.scrollHeight + ',' + sc.scrollTop;
            sc.scrollTop = -1000;
            document.title = [at('a', 'row'), at('b', 'row'), at('c', 'row'), at('d', 'row'),
              at('e', 'col'), at('g', 'col'), at('h', 'col'), 'sc=' + range + ',' + sc.scrollTop + ',' + (Math.round($('s2').getBoundingClientRect().top - sc.getBoundingClientRect().top))].join(' ');
            </script>
            """, width: 800, height: 600);

        // Row: the first line sits at the bottom, 50px tall; flex-start is the
        // line's bottom edge and flex-end its top, and margin-top:auto still
        // pushes down. The second line stacks above it. Column: the first
        // line is the rightmost 50px; flex-start is its right edge.
        title.Should().Be("a=0,170 b=100,150 c=200,170 d=0,95"
            + " e=260,0 g=250,50 h=200,0 sc=80,0,-30,0");
    }

    [SpecFact]
    [Spec("css-flexbox-1", "https://drafts.csswg.org/css-flexbox-1/#baseline-participation", "8.3")]
    [Spec("css-align-3", "https://drafts.csswg.org/css-align-3/#positional-values", "4.3")]
    public async Task Wrap_reverse_keeps_baselines_shared_and_start_end_on_physical_sides()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0;font:20px/20px sans-serif} .f{display:flex;flex-wrap:wrap-reverse;width:300px;height:100px} .f>div{flex:none;width:50px}</style>
            <div id=base class=f style="align-items:baseline">
              <div><span id=t1>x</span></div><div style="padding-top:20px"><span id=t2>x</span></div>
            </div>
            <div id=se class=f style="align-items:start;align-content:end">
              <div id=s style="height:30px"></div><div id=e style="height:10px;align-self:end"></div>
            </div>
            <div id=sc class=f style="flex-direction:column;overflow:auto;width:50px;height:40px">
              <div style="height:40px"></div><div id=c2 style="height:40px"></div>
            </div>
            <script>
            function yOf(id, base) { return $(id).getBoundingClientRect().top - $(base).getBoundingClientRect().top; }
            var sc = $('sc');
            var range = sc.scrollWidth + ',' + sc.scrollLeft;
            sc.scrollLeft = -1000;
            document.title = ['t1=' + yOf('t1', 'base'), 't2=' + yOf('t2', 'base'), 's=' + yOf('s', 'se'), 'e=' + yOf('e', 'se'),
              'sc=' + range + ',' + sc.scrollLeft + ',' + Math.round($('c2').getBoundingClientRect().left - sc.getBoundingClientRect().left)].join(' ');
            </script>
            """, width: 800, height: 600);

        // Baseline items stay on one baseline and sit flush with the line's
        // bottom, its cross-start. start and end keep their physical sides:
        // the single 100px line is the whole container, s is at its top and e
        // at its bottom.
        title.Should().Be("t1=78 t2=78 s=0 e=90 sc=100,0,-50,0");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://drafts.csswg.org/css-overflow-3/#scrollable", "2.2")]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-scrollleft", "7")]
    public async Task Reverse_flex_scrollers_reach_start_side_overflow_with_negative_offsets()
    {
        using var files = new Pages();
        var url = files.Write("reverse.html", """
            <style>body{margin:0} .i{flex:none;width:100px;height:20px}</style>
            <div id=row style="display:flex;flex-direction:row-reverse;overflow:auto;width:100px;height:50px">
              <div id=r1 class=i></div><div id=r2 class=i></div><div id=r3 class=i></div>
            </div>
            <div id=col style="display:flex;flex-direction:column-reverse;overflow:auto;width:50px;height:100px">
              <div style="flex:none;height:300px"></div>
            </div>
            <script>
            function $(id) { return document.getElementById(id); }
            var row = $('row'), col = $('col'), events = 0;
            row.addEventListener('scroll', function () { events++; });
            function left(id) { return Math.round($(id).getBoundingClientRect().left); }
            var out = ['row=' + row.scrollWidth + ',' + row.scrollLeft + ',' + left('r3')];
            row.scrollLeft = -1000;
            out.push('min=' + row.scrollLeft + ',' + left('r3') + ',' + document.elementFromPoint(50, 10).id);
            row.scrollLeft = 50;
            out.push('max=' + row.scrollLeft);
            row.scrollBy(-30, 0);
            out.push('by=' + row.scrollLeft);
            $('r2').scrollIntoView({ inline: 'start' });
            out.push('into=' + row.scrollLeft);
            col.scrollTop = -1000;
            out.push('col=' + col.scrollHeight + ',' + col.scrollTop);
            document.title = out.join(' ');
            document.addEventListener('click', function () { document.title = 'events=' + events; });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(800, 600), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 100);

        (await session.GetStateAsync()).Title.Should().Be(
            "row=300,0,-200 min=-200,0,r3 max=0 by=-30 into=-100 col=300,-200");

        var clicked = await session.ClickAsync(10, 10);
        clicked.Value.Title.Should().Be("events=1");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#scroll-a-target-into-view", "5")]
    public async Task ScrollIntoView_measures_in_a_scaled_scrollers_own_units()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0}</style>
            <div id=sc style="position:absolute;left:0;top:0;width:100px;height:100px;overflow:auto;border:4px solid;transform:scale(2);transform-origin:0 0">
              <div style="height:300px"></div>
              <div id=t style="height:20px"></div>
              <div style="height:500px"></div>
            </div>
            <script>
            $('t').scrollIntoView();
            var first = $('sc').scrollTop;
            $('t').scrollIntoView(false);
            document.title = 'start=' + first + ' end=' + $('sc').scrollTop;
            </script>
            """, width: 800, height: 600);

        title.Should().Be("start=300 end=220");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#the-geometryutils-interface", "12")]
    public async Task Convert_methods_map_between_node_boxes_through_transforms()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0}</style>
            <div id=a style="position:absolute;left:10px;top:20px;width:100px;height:50px;padding:5px"></div>
            <div id=b style="position:absolute;left:200px;top:0;width:50px;height:50px;transform:scale(2);transform-origin:0 0"></div>
            <div style="display:none"><span id=hidden>x</span></div>
            <script>
            function p(pt) { return f(pt.x) + ',' + f(pt.y); }
            function q(quad) { return [p(quad.p1), p(quad.p2), p(quad.p3), p(quad.p4)].join(' '); }
            var point = $('b').convertPointFromNode({ x: 10, y: 10 }, $('a'));
            var content = $('b').convertPointFromNode({ x: 0, y: 0 }, $('a'), { fromBox: 'content' });
            var doc = $('b').convertPointFromNode({ x: 200, y: 0 }, document);
            var rect = $('b').convertRectFromNode(new DOMRect(0, 0, 10, 10), $('a'));
            var quad = $('a').convertQuadFromNode({ p1: { x: 0, y: 0 }, p2: { x: 5, y: 0 }, p3: { x: 5, y: 5 }, p4: { x: 0, y: 5 } }, $('b'), { toBox: 'content' });
            var missing;
            try { $('b').convertPointFromNode({ x: 0, y: 0 }, $('hidden')); missing = 'none'; } catch (e) { missing = e.name; }
            document.title = 'point=' + p(point) + ' content=' + p(content) + ' doc=' + p(doc) + ' rect=' + q(rect)
                + ' quad=' + q(quad) + ' missing=' + missing;
            </script>
            """, width: 800, height: 600);

        // b's border box starts at viewport (200, 0) and doubles, so a
        // viewport point (x, y) is ((x - 200) / 2, y / 2) in b.
        title.Should().Be("point=-90,15 content=-92.5,12.5 doc=0,0 rect=-95,10 -90,10 -90,15 -95,15"
            + " quad=185,-25 195,-25 195,-15 185,-15 missing=NotFoundError");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-mouseevent-offsetx", "10")]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-document-elementfrompoint", "5")]
    public async Task Pointer_geometry_inverts_transforms()
    {
        var title = await TitleAfterLoadAsync("""
            <style>body{margin:0}</style>
            <div id=bg style="position:absolute;left:0;top:0;width:400px;height:400px">
              <div id=t style="position:absolute;left:100px;top:100px;width:100px;height:100px;border:2px solid;transform:rotate(45deg) scale(2);transform-origin:0 0"></div>
            </div>
            <script>
            var seen = '';
            $('t').addEventListener('click', function (e) { seen = f(e.offsetX) + ',' + f(e.offsetY); });
            // Local (12, 22) maps to (100, 100) + rot45 * 2 * (12, 22).
            var c = Math.SQRT1_2 * 2;
            $('t').dispatchEvent(new MouseEvent('click', { clientX: 100 + c * (12 - 22), clientY: 100 + c * (12 + 22) }));
            document.title = 'offset=' + seen + ' at=' + document.elementFromPoint(100 + c * 20, 100 + c * 100).id
                + ' outside=' + document.elementFromPoint(250, 120).id;
            </script>
            """, width: 800, height: 600);

        // offsetX/Y measure from the padding edge, 2px inside the border edge.
        title.Should().Be("offset=10,20 at=t outside=bg");
    }

    [SpecFact]
    [Spec("intersection-observer", "https://w3c.github.io/IntersectionObserver/#calculate-intersection-rect-algo", "3.2.8")]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-scrollintoview", "7")]
    public async Task Observer_scrollIntoView_and_scroll_size_follow_transformed_boxes()
    {
        using var files = new Pages();
        var url = files.Write("io.html", """
            <style>body{margin:0;height:3000px}</style>
            <div id=away style="width:50px;height:50px;transform:translateY(1000px)"></div>
            <div id=sc style="overflow:auto;width:100px;height:100px">
              <div id=wide style="width:50px;height:50px;transform:translateX(300px)"></div>
            </div>
            <div id=far style="width:50px;height:50px;transform:translateY(1500px)"></div>
            <script>
            var log = [];
            var io = new IntersectionObserver(function (entries) {
              entries.forEach(function (e) { log.push(e.target.id + ':' + e.isIntersecting + ':' + Math.round(e.boundingClientRect.top)); });
              document.title = log.join(' ') + ' sw=' + document.getElementById('sc').scrollWidth;
            });
            io.observe(document.getElementById('away'));
            document.addEventListener('click', function () {
              document.getElementById('far').scrollIntoView({ block: 'start' });
              document.title = 'far=' + Math.round(document.getElementById('far').getBoundingClientRect().top) + ' y=' + window.scrollY;
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(300, 300), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 16);
        (await session.GetStateAsync()).Title.Should().Be("away:false:1000 sw=350");

        var clicked = await session.ClickAsync(250, 250);
        clicked.Value.Title.Should().Be("far=0 y=1650");
    }

    [SpecFact]
    [Spec("css-masking-1", "https://drafts.fxtf.org/css-masking-1/#the-clip-path", "5.1")]
    [Spec("css-backgrounds-3", "https://drafts.csswg.org/css-backgrounds-3/#corner-clipping", "5.3")]
    [Spec("intersection-observer", "https://w3c.github.io/IntersectionObserver/#calculate-intersection-rect-algo", "3.2.8")]
    public async Task Clip_paths_and_rounded_corners_clip_hit_testing_pointer_events_and_observers()
    {
        using var files = new Pages();
        var url = files.Write("clip.html", """
            <style>html,body{margin:0;height:100%} div{position:absolute;box-sizing:border-box}</style>
            <div id=circle style="left:0;top:0;width:100px;height:100px;clip-path:circle(50px)"><div id=inner style="left:0;top:0;width:100px;height:100px"></div></div>
            <div id=scaled style="left:200px;top:0;width:100px;height:100px;transform:scale(2);transform-origin:0 0;clip-path:inset(0 50% 0 0)"></div>
            <div id=pad style="left:0;top:150px;width:100px;height:100px;border:20px solid;clip-path:padding-box"></div>
            <div id=round style="left:0;top:300px;width:100px;height:100px;border-radius:50px"></div>
            <div id=hidden style="left:150px;top:300px;width:100px;height:100px;overflow:hidden;border-radius:50px"><div id=child style="left:0;top:0;width:100px;height:100px"></div></div>
            <div style="left:300px;top:300px;width:100px;height:100px;clip-path:inset(0 0 60px 0)"><div id=watched style="left:0;top:60px;width:100px;height:40px"></div></div>
            <script>
            function at(x, y) { var e = document.elementFromPoint(x, y); return e ? e.id || e.tagName : 'null'; }
            var seen = 'none';
            new IntersectionObserver(function (entries) { seen = String(entries[0].isIntersecting); })
              .observe(document.getElementById('watched'));
            document.addEventListener('click', function (e) {
              document.title = 'down=' + (e.target.id || e.target.tagName) + ' io=' + seen;
            });
            document.title = [at(5, 5), at(50, 50), at(250, 50), at(350, 50), at(10, 200), at(30, 200),
              at(3, 303), at(50, 350), at(153, 303), at(200, 350)].join(' ');
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(800, 600), 16));
        var loaded = await session.NavigateLoadedAsync(url);
        loaded.IsOk.Should().BeTrue();
        loaded.Value.Title.Should().Be("BODY inner scaled BODY BODY pad BODY round BODY child");

        await session.AdvanceAsync(clock, 16);
        var clicked = await session.ClickAsync(5, 5);
        clicked.Value.Title.Should().Be("down=BODY io=false");
    }

    [SpecFact]
    [Spec("intersection-observer", "https://w3c.github.io/IntersectionObserver/#dom-intersectionobserverinit-scrollmargin", "2.2")]
    public async Task Scroll_margin_grows_each_scrollport_in_the_chain()
    {
        using var files = new Pages();
        var url = files.Write("scroll-margin.html", """
            <style>body{margin:0}</style>
            <div id=sc style="overflow:auto;width:100px;height:100px">
              <div style="height:130px"></div>
              <div id=t style="height:20px"></div>
              <div style="height:300px"></div>
            </div>
            <script>
            var log = {};
            function observer(name, options) {
              var io = new IntersectionObserver(function (entries) {
                log[name] = entries[0].isIntersecting + ' ' + Math.round(entries[0].intersectionRect.height);
                document.title = ['none', 'px', 'pct'].map(function (k) { return k + '=' + log[k]; }).join(' ')
                  + ' attr=' + io.scrollMargin + ' bad=' + bad;
              }, options);
              io.observe(document.getElementById('t'));
              return io;
            }
            var bad = 'none';
            try { new IntersectionObserver(function () {}, { scrollMargin: '1em' }); } catch (e) { bad = e.name; }
            observer('none', {});
            observer('pct', { scrollMargin: '40%' });
            var io = observer('px', { scrollMargin: '0px 0px 40px' });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(300, 300), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 16);

        // The target starts 30px below the 100px scrollport. A 40px bottom
        // margin, or 40% of the port height, reaches 10px into it.
        (await session.GetStateAsync()).Title.Should().Be("none=false 0 px=true 10 pct=true 10 attr=0px 0px 40px 0px bad=SyntaxError");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-getboundingclientrect", "7")]
    [Spec("web-animations-1", "https://drafts.csswg.org/web-animations-1/#the-current-time-of-an-animation", "4.4.4")]
    public async Task Client_rects_follow_the_animated_transform_that_paint_shows()
    {
        using var files = new Pages();
        var url = files.Write("anim.html", """
            <style>html{background:#ffffff}body{margin:0;height:100px}#t{width:20px;height:20px;background:#ff0000}</style>
            <div id=t></div>
            <script>
            var t = document.getElementById('t'), a = null;
            function frame() { document.title = 'raf=' + t.getBoundingClientRect().left; requestAnimationFrame(frame); }
            document.addEventListener('click', function () {
              if (!a) {
                a = t.animate([{ transform: 'translateX(0)' }, { transform: 'translateX(200px)' }], { duration: 1000 });
                requestAnimationFrame(frame);
                return;
              }
              a.pause();
              a.currentTime = 250;
              document.title = 'click=' + t.getBoundingClientRect().left;
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(300, 100), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ClickAsync(250, 80);
        await session.AdvanceAsync(clock, 16);
        await session.AdvanceAsync(clock, 400);

        var title = (await session.GetStateAsync()).Title!;
        var left = double.Parse(title["raf=".Length..], System.Globalization.CultureInfo.InvariantCulture);
        left.Should().BeGreaterThan(0);
        (await RedLeftEdgeAsync(session)).Should().BeApproximately(left, 1, "the rect read in the frame matches that frame's pixels");

        (await session.ClickAsync(250, 80)).Value.Title.Should().Be("click=50");
        await session.AdvanceAsync(clock, 416);
        (await RedLeftEdgeAsync(session)).Should().BeApproximately(50, 1);
    }

    private static async Task<double> RedLeftEdgeAsync(PageSession session)
    {
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        for (var x = 0; x < frame.Width; x++)
        {
            if (frame.GetPixel(x, 10) == ((byte)255, (byte)0, (byte)0, (byte)255))
            {
                return x;
            }
        }

        return -1;
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/rendering.html#images-3", "15.4.2")]
    public async Task An_image_that_fails_after_load_has_the_rect_of_its_alt_text_in_its_error_handler()
    {
        using var files = new Pages();
        var url = files.Write("page.html", "<script>" + Script + "</script>" + """
            <style>body{margin:0;font:16px/20px sans-serif}</style>
            <div id=box style="width:400px"></div>
            <div><span id=s>alt text</span></div>
            <script>
            addEventListener('load', () => setTimeout(() => {
                const e = new Image(1280, 900);
                e.alt = 'alt text';
                e.style.cssText = 'max-width:100%;height:auto';
                e.onerror = () => {
                    const b = e.getBoundingClientRect(), t = $('s').getBoundingClientRect();
                    document.title = f(b.width) + 'x' + f(b.height) + ' ' + f(t.width) + 'x' + f(t.height);
                };
                $('box').append(e);
                // Lays the page out while the image is still loading, so the error must lay it out again.
                e.getBoundingClientRect();
                e.src = 'missing.png';
            }));
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(800, 600), 16));
        (await session.NavigateAsync(url)).IsOk.Should().BeTrue();

        var state = await session.AdvanceAsync();
        for (var deadline = DateTime.UtcNow.AddSeconds(10); string.IsNullOrEmpty(state.Title) && DateTime.UtcNow < deadline;)
        {
            await Task.Delay(5);
            state = await session.AdvanceAsync();
        }

        var sizes = state.Title!.Split(' ');
        sizes[0].Should().Be(sizes[1]);
    }

    private static async Task<string?> TitleAfterLoadAsync(string body, int width, int height)
    {
        using var files = new Pages();
        var url = files.Write("page.html", "<script>" + Script + "</script>" + body);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(width, height), 16));
        var loaded = await session.NavigateLoadedAsync(url);
        loaded.IsOk.Should().BeTrue();
        return loaded.Value.Title;
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-client-rects-" + Guid.NewGuid());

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
