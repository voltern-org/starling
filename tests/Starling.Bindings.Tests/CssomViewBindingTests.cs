using AwesomeAssertions;
using Starling.Dom;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Spec;

namespace Starling.Bindings.Tests;

/// <summary>
/// JS-binding conformance for CSSOM View geometry on the Starling JS engine:
/// <c>getBoundingClientRect</c> returns a spec-shaped <c>DOMRect</c> (eight
/// numeric members + <c>toJSON</c>), <c>getClientRects</c> returns a list, the
/// box-metric accessors are exposed and numeric, and <c>matchMedia</c> returns
/// a MediaQueryList. With no layout host these read the spec-permitted zeros of
/// a never-laid-out document; the interface shape is the conformance surface.
/// </summary>
[TestClass]
public sealed class CssomViewBindingTests
{
    private static JsRuntime NewSession()
    {
        var doc = new Document();
        var html = doc.CreateElement("html");
        var body = doc.CreateElement("body");
        var div = doc.CreateElement("div");
        div.SetAttribute("id", "d");
        div.AppendChild(doc.CreateTextNode("x"));
        doc.AppendChild(html);
        html.AppendChild(body);
        body.AppendChild(div);
        var runtime = new JsRuntime();
        WindowBinding.Install(runtime, doc, Js.Hosting.WindowState.Create("about:blank"));
        return runtime;
    }

    private static JsValue Eval(JsRuntime runtime, string source)
    {
        var program = new JsParser(source).ParseProgram();
        var chunk = JsCompiler.Compile(program);
        new JsVm(runtime).Run(chunk);
        return runtime.GetGlobal("result");
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-getboundingclientrect", section: "6")]
    [SpecFact]
    public void GetBoundingClientRect_returns_a_DOMRect_shape()
    {
        var rt = NewSession();
        Eval(rt, "result = (function(){var r=document.getElementById('d').getBoundingClientRect();" +
            "return ['x','y','width','height','top','right','bottom','left']" +
            ".every(function(k){return typeof r[k]==='number';});})();")
            .AsBool.Should().BeTrue();
        Eval(rt, "result = typeof document.getElementById('d').getBoundingClientRect().toJSON().width;")
            .AsString.Should().Be("number");
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-getclientrects", section: "6")]
    [SpecFact]
    public void GetClientRects_returns_a_list()
    {
        var rt = NewSession();
        Eval(rt, "result = typeof document.getElementById('d').getClientRects().length;")
            .AsString.Should().Be("number");
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-clientwidth", section: "7")]
    [SpecFact]
    public void Box_metric_accessors_are_exposed_and_numeric()
    {
        var rt = NewSession();
        Eval(rt, "result = (function(){var d=document.getElementById('d');" +
            "return ['clientWidth','clientHeight','offsetWidth','offsetHeight'," +
            "'scrollWidth','scrollHeight','scrollTop','scrollLeft']" +
            ".every(function(k){return typeof d[k]==='number';});})();")
            .AsBool.Should().BeTrue();
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-window-matchmedia", section: "4.2")]
    [SpecFact]
    public void MatchMedia_returns_a_MediaQueryList()
    {
        var rt = NewSession();
        Eval(rt, "result = typeof matchMedia('(min-width: 100px)').matches;").AsString.Should().Be("boolean");
        Eval(rt, "result = matchMedia('(min-width: 100px)').media;").AsString.Should().Be("(min-width: 100px)");
    }

    [Spec("cssom", "https://drafts.csswg.org/cssom/#dom-cssstyledeclaration-getpropertyvalue")]
    [SpecFact]
    public void Computed_getPropertyValue_requires_a_property_and_propagates_string_conversion_errors()
    {
        Eval(NewSession(), """
            var cs = getComputedStyle(document.body), read = cs.getPropertyValue;
            var missing = false, converted = false, sentinel = {};
            try { read.call(cs); } catch (e) { missing = e instanceof TypeError; }
            try { read.call(cs, { toString() { throw sentinel; } }); } catch (e) { converted = e === sentinel; }
            result = [missing, converted].join(':');
            """).AsString.Should().Be("true:true");
    }

    // ---- The scroll surface over a host with real scroll state -------------
    //
    // Geometry (document space at scroll zero, all CSS px):
    //   root scroller: 800x600 viewport over an 800x2000 page
    //   #outer at (0,0):   100x100 port, 100x1000 scrollable overflow
    //   #inner at (0,300): 100x100 port, 300x1000 scrollable overflow
    //   #t     at (0,550): 80x10 — i.e. 250px below #inner's content origin
    private static (JsRuntime Runtime, FakeScrollHost Host) NewScrollSession()
    {
        var doc = new Document();
        var html = doc.CreateElement("html");
        var body = doc.CreateElement("body");
        var outer = doc.CreateElement("div");
        outer.SetAttribute("id", "outer");
        var inner = doc.CreateElement("div");
        inner.SetAttribute("id", "inner");
        var target = doc.CreateElement("p");
        target.SetAttribute("id", "t");
        doc.AppendChild(html);
        html.AppendChild(body);
        body.AppendChild(outer);
        outer.AppendChild(inner);
        inner.AppendChild(target);

        var host = new FakeScrollHost();
        host.Rects[outer] = new ViewportRect(0, 0, 100, 100);
        host.Rects[inner] = new ViewportRect(0, 300, 100, 100);
        host.Rects[target] = new ViewportRect(0, 550, 80, 10);
        host.Scrollers[outer] = new FakeScrollHost.Scroller { PortW = 100, PortH = 100, OverW = 100, OverH = 1000 };
        host.Scrollers[inner] = new FakeScrollHost.Scroller { PortW = 100, PortH = 100, OverW = 300, OverH = 1000 };
        host.Root = new FakeScrollHost.Scroller { PortW = 800, PortH = 600, OverW = 800, OverH = 2000 };

        var runtime = new JsRuntime();
        WindowBinding.Install(runtime, doc, Js.Hosting.WindowState.Create("about:blank"),
            new WindowInstallOptions(InnerWidth: 800, InnerHeight: 600, LayoutHost: host));
        return (runtime, host);
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-document-elementfrompoint", section: "5")]
    [SpecFact]
    public void ElementFromPoint_returns_the_hit_element_the_root_when_nothing_is_hit_and_null_outside_the_viewport()
    {
        var (rt, _) = NewScrollSession();
        Eval(rt, """
            function at(x, y) { var e = document.elementFromPoint(x, y); return e === null ? 'null' : (e.id || e.localName); }
            function thrown(call) { try { call(); return 'no-throw'; } catch (e) { return e.constructor.name; } }
            var before = [at(10, 10), at(90, 350), at(10, 555), at(500, 500), at(-1, 10), at(10, -1), at(801, 10), at(10, 601)];
            window.scrollTo(0, 300);
            var after = [at(10, 10), at(10, 255)];
            result = before.concat(after, [
                document.implementation.createHTMLDocument('t').elementFromPoint(10, 10),
                document.elementFromPoint.length,
                thrown(function () { document.elementFromPoint(1); }),
                thrown(function () { document.elementFromPoint(NaN, 1); })
            ]).join('|');
        """).AsString.Should().Be("outer|inner|t|html|null|null|null|null|inner|t||2|TypeError|TypeError");
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-checkvisibility", section: "7")]
    [SpecFact]
    public void CheckVisibility_is_false_without_a_box_and_applies_the_requested_property_checks()
    {
        var (rt, host) = NewScrollSession();
        var doc = WindowBinding.AssociatedDocument(rt.Realm);
        var outer = doc.GetElementById("outer")!;
        var target = doc.GetElementById("t")!;
        host.Computed[(outer, "opacity")] = "0";
        host.Computed[(target, "opacity")] = "1";
        host.Computed[(target, "visibility")] = "hidden";

        Eval(rt, """
            var t = document.getElementById('t');
            var outer = document.getElementById('outer');
            var unboxed = document.body.appendChild(document.createElement('span'));
            result = [
                t.checkVisibility(), outer.checkVisibility(), unboxed.checkVisibility(),
                document.createElement('div').checkVisibility(),
                t.checkVisibility({ opacityProperty: true }), t.checkVisibility({ checkOpacity: true }),
                outer.checkVisibility({ opacityProperty: true }),
                t.checkVisibility({ visibilityProperty: true }), t.checkVisibility({ checkVisibilityCSS: true }),
                outer.checkVisibility({ visibilityProperty: true }),
                t.checkVisibility({ contentVisibilityAuto: true }), t.checkVisibility(undefined),
                Element.prototype.checkVisibility.length
            ].join('|');
        """).AsString.Should().Be("true|true|false|false|false|false|false|false|false|true|true|true|0");
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-document-scrollingelement", section: "5")]
    [SpecFact]
    public void ScrollingElement_is_null_in_quirks_mode_when_the_body_is_potentially_scrollable()
    {
        var doc = Starling.Html.HtmlParser.Parse("<html><body><p>x</p></body></html>");
        var host = new FakeScrollHost();
        host.Rects[doc.Body!] = new ViewportRect(0, 0, 800, 600);
        host.Computed[(doc.DocumentElement!, "overflow-y")] = "clip";
        var runtime = new JsRuntime();
        WindowBinding.Install(runtime, doc, Js.Hosting.WindowState.Create("about:blank"), new WindowInstallOptions(LayoutHost: host));

        Eval(runtime, "result = document.scrollingElement === document.body;").AsBool.Should().BeTrue();
        host.Computed[(doc.Body!, "overflow-y")] = "auto";
        Eval(runtime, "result = document.scrollingElement;").IsNull.Should().BeTrue();
        host.Computed[(doc.Body!, "overflow-y")] = "clip";
        Eval(runtime, "result = document.scrollingElement === document.body;").AsBool.Should().BeTrue();
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-scrolltop", section: "7")]
    [SpecFact]
    public void ScrollTop_write_clamps_to_max_and_reads_back()
    {
        var (rt, _) = NewScrollSession();
        // max scrollTop = overflow 1000 - port 100 = 900.
        Eval(rt, "var d=document.getElementById('inner'); d.scrollTop = 9999; result = d.scrollTop;")
            .AsNumber.Should().Be(900);
        Eval(rt, "d.scrollTop = -5; result = d.scrollTop;").AsNumber.Should().Be(0);
        // CSSOM: non-finite values normalize to 0.
        Eval(rt, "d.scrollTop = 50; d.scrollTop = NaN; result = d.scrollTop;").AsNumber.Should().Be(0);
        // max scrollLeft = overflow 300 - port 100 = 200; the other axis holds.
        Eval(rt, "d.scrollTop = 40; d.scrollLeft = 9999; result = '' + d.scrollLeft + ',' + d.scrollTop;")
            .AsString.Should().Be("200,40");
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-scrolltop", section: "7")]
    [SpecFact]
    public void ScrollTop_write_on_a_non_scroller_is_a_no_op()
    {
        var (rt, _) = NewScrollSession();
        Eval(rt, "var t=document.getElementById('t'); t.scrollTop = 50; result = t.scrollTop;")
            .AsNumber.Should().Be(0);
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-scrollwidth", section: "7")]
    [SpecFact]
    public void ScrollWidth_and_scrollHeight_report_scrollable_overflow_not_offset_size()
    {
        var (rt, _) = NewScrollSession();
        // #inner's border box is 100x100, but its scrolling area is 300x1000.
        Eval(rt, "var d=document.getElementById('inner'); result = '' + d.scrollWidth + ',' + d.scrollHeight;")
            .AsString.Should().Be("300,1000");
        // clientWidth/clientHeight stay the scrollport (padding box).
        Eval(rt, "result = '' + d.clientWidth + ',' + d.clientHeight;").AsString.Should().Be("100,100");
        // A non-scroller falls back to its own box size (nothing overflows).
        Eval(rt, "var t=document.getElementById('t'); result = '' + t.scrollWidth + ',' + t.scrollHeight;")
            .AsString.Should().Be("80,10");
        // The root element reports the document scrolling area.
        Eval(rt, "var r=document.documentElement; result = '' + r.scrollWidth + ',' + r.scrollHeight;")
            .AsString.Should().Be("800,2000");
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-scrollto", section: "7")]
    [SpecFact]
    public void ScrollTo_and_scrollBy_move_the_element_and_smooth_is_instant()
    {
        var (rt, _) = NewScrollSession();
        // Options form with behavior:'smooth' — accepted, applied instantly.
        Eval(rt, "var d=document.getElementById('inner');" +
            "d.scrollTo({top: 150, behavior: 'smooth'}); result = d.scrollTop;")
            .AsNumber.Should().Be(150);
        // Two-arg form; omitted options members keep the current offset.
        Eval(rt, "d.scrollTo(30, 60); result = '' + d.scrollLeft + ',' + d.scrollTop;")
            .AsString.Should().Be("30,60");
        Eval(rt, "d.scrollTo({left: 10}); result = '' + d.scrollLeft + ',' + d.scrollTop;")
            .AsString.Should().Be("10,60");
        // scrollBy accumulates (and clamps).
        Eval(rt, "d.scrollBy(0, 50); d.scrollBy({top: 25, behavior: 'smooth'});" +
            "result = '' + d.scrollLeft + ',' + d.scrollTop;")
            .AsString.Should().Be("10,135");
        Eval(rt, "d.scrollBy(0, 99999); result = d.scrollTop;").AsNumber.Should().Be(900);
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-scrollintoview", section: "7")]
    [SpecFact]
    public void ScrollIntoView_walks_two_nested_scrollers_and_the_viewport()
    {
        var (rt, _) = NewScrollSession();
        // block:'start' (default): #inner scrolls #t's 250px content offset to
        // its top; #outer scrolls #t's adjusted position (550-250=300) to its
        // top; the viewport needs nothing (550-250-300=0 is already visible).
        Eval(rt, "document.getElementById('t').scrollIntoView();" +
            "result = '' + document.getElementById('inner').scrollTop" +
            " + ',' + document.getElementById('outer').scrollTop" +
            " + ',' + window.scrollY;")
            .AsString.Should().Be("250,300,0");
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-scrollintoview", section: "7")]
    [SpecFact]
    public void ScrollIntoView_honors_block_end_and_the_boolean_form()
    {
        var (rt, _) = NewScrollSession();
        // block:'end': #inner aligns #t's bottom to the scrollport bottom
        // (250+10-100=160); #outer then sees #t at 550-160=390 and aligns its
        // bottom too (390+10-100=300).
        Eval(rt, "document.getElementById('t').scrollIntoView({block: 'end', behavior: 'smooth'});" +
            "result = '' + document.getElementById('inner').scrollTop" +
            " + ',' + document.getElementById('outer').scrollTop;")
            .AsString.Should().Be("160,300");
        // scrollIntoView(false) is the legacy spelling of block:'end'.
        var (rt2, _) = NewScrollSession();
        Eval(rt2, "document.getElementById('t').scrollIntoView(false);" +
            "result = document.getElementById('inner').scrollTop;")
            .AsNumber.Should().Be(160);
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-window-scroll", section: "4")]
    [SpecFact]
    public void Window_scrollTo_scrollBy_write_and_scrollX_scrollY_read_the_root_entry()
    {
        var (rt, _) = NewScrollSession();
        Eval(rt, "window.scrollTo(0, 500); result = '' + window.scrollY + ',' + window.pageYOffset;")
            .AsString.Should().Be("500,500");
        // Clamps to the page extent: 2000 - 600 viewport = 1400.
        Eval(rt, "window.scrollBy(0, 5000); result = window.scrollY;").AsNumber.Should().Be(1400);
        // Options form, smooth treated as instant.
        Eval(rt, "window.scrollTo({top: 10, behavior: 'smooth'}); result = window.scrollY;")
            .AsNumber.Should().Be(10);
        Eval(rt, "result = '' + window.scrollX + ',' + window.pageXOffset;").AsString.Should().Be("0,0");
        // The root element's scrollTop is the viewport scroll (standards mode).
        Eval(rt, "document.documentElement.scrollTop = 300; result = window.scrollY;")
            .AsNumber.Should().Be(300);
        Eval(rt, "result = document.documentElement.scrollTop;").AsNumber.Should().Be(300);
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-mouseevent-pagex", section: "12")]
    [SpecFact]
    public void Mouse_event_page_coordinates_add_the_window_scroll_offset()
    {
        var (rt, _) = NewScrollSession();
        Eval(rt, """
            window.scrollTo(0, 250);
            var m = new MouseEvent('click', { clientX: 5, clientY: 40 });
            var p = new PointerEvent('pointerdown', { clientX: 1, clientY: 2 });
            var w = new WheelEvent('wheel', { clientX: 3, clientY: 4 });
            result = [m.pageX, m.pageY, m.x, m.y, m.offsetX, m.offsetY, p.pageY, w.pageY].join();
            """).AsString.Should().Be("5,290,5,40,5,290,252,254");
        Eval(rt, "window.scrollTo(0, 0); result = '' + m.pageY + ',' + m.offsetY;").AsString.Should().Be("40,40");
    }

    // Document-space rects (CSS px) for the Range geometry tests. #d is the
    // range's container, so it is never selected; #e's parent #s is selected,
    // so #e contributes nothing of its own; #sep lies past the range's end.
    private static (JsRuntime Runtime, FakeScrollHost Host) NewRangeGeometrySession()
    {
        var doc = Starling.Html.HtmlParser.Parse(
            "<html><body><div id='d'>ab<span id='s'><em id='e'>cd</em></span><b id='sep'>/</b></div>" +
            "<i id='z1'></i><i id='z2'></i><i id='n'></i></body></html>");
        Element Id(string id) => doc.GetElementById(id)!;
        var host = new FakeScrollHost();
        host.Rects[Id("d")] = new ViewportRect(0, 0, 500, 100);
        host.Rects[Id("s")] = new ViewportRect(50, 20, 40, 18);
        host.Rects[Id("e")] = new ViewportRect(52, 21, 30, 16);
        host.Rects[Id("sep")] = new ViewportRect(95, 20, 8, 18);
        host.Rects[Id("z1")] = new ViewportRect(5, 6, 0, 10);
        host.Rects[Id("z2")] = new ViewportRect(100, 200, 0, 0);
        host.Rects[Id("n")] = new ViewportRect(50, 60, 10, 10);
        host.TextRects[(Text)Id("d").FirstChild!] = [new ViewportRect(10, 20, 30, 18), new ViewportRect(10, 38, 25, 18)];
        host.TextRects[(Text)Id("e").FirstChild!] = [new ViewportRect(53, 22, 28, 15)];
        host.TextRects[(Text)Id("sep").FirstChild!] = [new ViewportRect(95, 20, 8, 18)];

        var runtime = new JsRuntime();
        WindowBinding.Install(runtime, doc, Js.Hosting.WindowState.Create("about:blank"),
            new WindowInstallOptions(InnerWidth: 800, InnerHeight: 600, LayoutHost: host));
        return (runtime, host);
    }

    private const string RectText = """
        function rect(r) { return [r.x, r.y, r.width, r.height].join(','); }
        function rects(list) { return Array.prototype.map.call(list, rect).join(';'); }
        function byId(id) { return document.getElementById(id); }
        """;

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-getclientrects", section: "6")]
    [SpecFact]
    public void Element_and_Range_geometry_returns_DOMRect_and_DOMRectList_objects()
    {
        var (rt, _) = NewRangeGeometrySession();
        Eval(rt, RectText + """
            var n = byId('n');
            var box = n.getBoundingClientRect(), list = n.getClientRects();
            var r = document.createRange();
            r.selectNode(n);
            var rangeList = r.getClientRects(), rangeBox = r.getBoundingClientRect();
            result = [box instanceof DOMRect, rect(box), list instanceof DOMRectList, list.length, list[0] === list.item(0),
                list[0] instanceof DOMRect, rect(list[0]), list.item(1), rangeList instanceof DOMRectList, rects(rangeList),
                rangeBox instanceof DOMRect, rect(rangeBox), box !== n.getBoundingClientRect()].join('|');
            """).AsString.Should().Be("true|50,60,10,10|true|1|true|true|50,60,10,10||true|50,60,10,10|true|50,60,10,10|true");
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-range-getclientrects", section: "9")]
    [SpecFact]
    public void Range_getClientRects_lists_selected_elements_without_selected_parents_and_selected_text_in_order()
    {
        var (rt, _) = NewRangeGeometrySession();
        Eval(rt, RectText + """
            var r = document.createRange();
            r.selectNodeContents(byId('d'));
            r.setEndBefore(byId('sep'));
            result = rects(r.getClientRects());
            """).AsString.Should().Be("10,20,30,18;10,38,25,18;50,20,40,18;53,22,28,15");
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-range-getboundingclientrect", section: "9")]
    [SpecFact]
    public void Range_getBoundingClientRect_unites_the_client_rects()
    {
        var (rt, _) = NewRangeGeometrySession();
        Eval(rt, RectText + """
            var r = document.createRange();
            r.selectNodeContents(byId('d'));
            r.setEndBefore(byId('sep'));
            var b = r.getBoundingClientRect();
            result = rect(b) + '|' + [b.top, b.right, b.bottom, b.left].join(',');
            """).AsString.Should().Be("10,20,80,36|20,90,56,10");
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-range-getboundingclientrect", section: "9")]
    [SpecFact]
    public void Range_getBoundingClientRect_skips_empty_rects_unless_every_rect_is_empty()
    {
        var (rt, _) = NewRangeGeometrySession();
        Eval(rt, RectText + """
            var allEmpty = document.createRange();
            allEmpty.setStartBefore(byId('z1'));
            allEmpty.setEndAfter(byId('z2'));
            var mixed = document.createRange();
            mixed.setStartBefore(byId('z1'));
            mixed.setEndAfter(byId('n'));
            result = [rects(allEmpty.getClientRects()), rect(allEmpty.getBoundingClientRect()),
                rect(mixed.getBoundingClientRect())].join('|');
            """).AsString.Should().Be("5,6,0,10;100,200,0,0|5,6,0,10|50,60,10,10");
    }

    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-range-getclientrects", section: "9")]
    [SpecFact]
    public void Range_geometry_is_empty_for_a_range_outside_the_document_or_without_selected_nodes()
    {
        var (rt, _) = NewRangeGeometrySession();
        Eval(rt, RectText + """
            var detached = document.createElement('div');
            detached.appendChild(document.createTextNode('xy'));
            var outside = document.createRange();
            outside.selectNodeContents(detached);
            var collapsed = document.createRange();
            collapsed.setStart(byId('d'), 1);
            result = [outside.getClientRects().length, rect(outside.getBoundingClientRect()),
                collapsed.getClientRects().length, rect(collapsed.getBoundingClientRect())].join('|');
            """).AsString.Should().Be("0|0,0,0,0|0|0,0,0,0");
    }

    /// <summary>ILayoutHost fake with real scroll-state semantics: per-element
    /// scrollers with clamp-on-write offsets, plus a root entry — the same
    /// contract BoxLayoutHost implements over the engine's ScrollStateStore.
    /// <see cref="Rects"/> holds unscrolled positions; client rects subtract the
    /// offsets of the scrollers around the element and of the root, as the real
    /// host's do.</summary>
    private sealed class FakeScrollHost : ILayoutHost
    {
        public GeometryVersion GeometryVersion => default;

        public sealed class Scroller
        {
            public double X, Y, PortW, PortH, OverW, OverH;
        }

        public readonly Dictionary<Element, ViewportRect> Rects = new();
        public readonly Dictionary<Text, ViewportRect[]> TextRects = new();
        public readonly Dictionary<Element, Scroller> Scrollers = new();
        public Scroller Root = new();

        public bool TryGetBoundingClientRect(Element element, out ViewportRect rect)
        {
            if (!Rects.TryGetValue(element, out var layout))
            {
                rect = default;
                return false;
            }

            var x = layout.X - Root.X;
            var y = layout.Y - Root.Y;
            for (var p = element.ParentElement; p is not null; p = p.ParentElement)
            {
                if (Scrollers.TryGetValue(p, out var s))
                {
                    x -= s.X;
                    y -= s.Y;
                }
            }

            rect = new ViewportRect(x, y, layout.Width, layout.Height);
            return true;
        }

        public void GetTextClientRects(Text text, int start, int end, List<ViewportRect> rects)
            => rects.AddRange(TextRects.GetValueOrDefault(text, []));

        public bool TryGetOffsetMetrics(Element element, out OffsetMetrics metrics)
        {
            if (Rects.TryGetValue(element, out var r))
            {
                metrics = new OffsetMetrics(r.Width, r.Height, r.Y, r.X, r.Width, r.Height, null);
                return true;
            }
            metrics = default;
            return false;
        }

        public readonly Dictionary<(Element Element, string Property), string> Computed = new();

        public string GetComputedProperty(Element element, string propertyName)
            => Computed.GetValueOrDefault((element, propertyName), string.Empty);

        public bool MatchMedia(string query) => false;

        /// <summary>The innermost element whose rect, moved by the root scroll
        /// offset, holds the viewport point.</summary>
        public Element? HitTest(double x, double y)
        {
            Element? hit = null;
            foreach (var (element, rect) in Rects)
            {
                if (x + Root.X >= rect.Left && x + Root.X < rect.Right && y + Root.Y >= rect.Top && y + Root.Y < rect.Bottom
                    && (hit is null || hit.Contains(element)))
                {
                    hit = element;
                }
            }

            return hit;
        }

        public bool TryGetScrollMetrics(Element element, out ScrollMetrics metrics)
        {
            if (Scrollers.TryGetValue(element, out var s))
            {
                metrics = new ScrollMetrics(s.X, s.Y, s.OverW, s.OverH, s.PortW, s.PortH);
                return true;
            }
            metrics = default;
            return false;
        }

        public ScrollMetrics GetRootScrollMetrics()
            => new(Root.X, Root.Y, Root.OverW, Root.OverH, Root.PortW, Root.PortH);

        public void SetScrollOffset(Element element, double x, double y)
        {
            if (Scrollers.TryGetValue(element, out var s))
            {
                Clamp(s, x, y);
            }
        }

        public void SetRootScrollOffset(double x, double y) => Clamp(Root, x, y);

        private static void Clamp(Scroller s, double x, double y)
        {
            s.X = Math.Clamp(x, 0, Math.Max(0, s.OverW - s.PortW));
            s.Y = Math.Clamp(y, 0, Math.Max(0, s.OverH - s.PortH));
        }
    }
}
