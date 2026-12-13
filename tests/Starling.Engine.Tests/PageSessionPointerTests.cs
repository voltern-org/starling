// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>The events and default actions of host pointer, mouse and wheel input.</summary>
[TestClass]
public sealed class PageSessionPointerTests
{
    [TestMethod]
    [DataRow(MouseButton.Primary, true, "click:0:true")]
    [DataRow(MouseButton.Auxiliary, false, "auxclick:1:false")]
    [Spec("uievents", "https://www.w3.org/TR/uievents/#event-type-auxclick", "auxclick")]
    public async Task Modified_link_clicks_open_a_fresh_background_tab_unless_canceled(MouseButton button, bool ctrl, string expected)
    {
        using var server = RoutedHttpServer.Start();
        var url = server.Page("/source", """
            <style>body{margin:0}span{display:block;height:40px}</style>
            <a target=existing href=/destination><span>Read</span></a>
            <script>
            for (const type of ['click','auxclick']) document.addEventListener(type, e => {
              document.title = `${e.type}:${e.button}:${e.ctrlKey}`;
              if (e.clientX > 40) e.preventDefault();
            });
            </script>
            """);
        List<TabNavigation> tabs = [];
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 120)) { OpenTab = tabs.Add });
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.MouseDownAsync(60, 10, button, ctrl: ctrl);
        (await session.MouseUpAsync(60, 10, button, ctrl: ctrl)).Value.Url.Should().Be(url);
        tabs.Should().BeEmpty();

        await session.MouseDownAsync(10, 10, button, ctrl: ctrl);
        var page = (await session.MouseUpAsync(10, 10, button, ctrl: ctrl)).Value;

        page.Title.Should().Be(expected);
        page.History.Should().Equal(url);
        var tab = tabs.Should().ContainSingle().Which;
        tab.Name.Should().BeNull();
        tab.Url.Should().Be(server.Url("/destination"));
        tab.Background.Should().BeTrue();
    }

    [SpecFact]
    [Spec("pointerevents3", "https://www.w3.org/TR/pointerevents3/#suppressing-a-pointer-event-stream", "4.1.3.3")]
    public async Task Cancelling_a_captured_press_releases_it_without_clicking()
    {
        using var files = new Pages();
        var url = files.Write("cancel.html", """
            <style>body{margin:0}button{width:100px;height:40px}</style><button id=b>press</button>
            <script>
            const b = document.getElementById('b'), log = [];
            b.onpointerdown = e => b.setPointerCapture(e.pointerId);
            for (const type of ['pointercancel','pointerout','pointerleave','lostpointercapture','click']) {
              b.addEventListener(type, () => log.push(type));
            }
            document.onpointermove = e => document.title = log.join(' ') + ' buttons=' + e.buttons;
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 120), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.MouseDownAsync(10, 10, MouseButton.Primary);
        await session.CancelPointerAsync();
        await session.CancelPointerAsync();

        var state = await session.MoveAsync(15, 10);
        state.Title.Should().Be("pointercancel pointerout pointerleave lostpointercapture buttons=0");
    }

    [TestMethod]
    public async Task Non_finite_wheel_delta_names_the_delta()
    {
        await using var session = new PageSession();

        Func<Task> scroll = () => session.ScrollAsync(10, 10, double.NaN, 0);

        (await scroll.Should().ThrowAsync<ArgumentOutOfRangeException>()).Which.ParamName.Should().Be("deltaX");
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#interface-document", "4.5 get the parent")]
    public async Task Host_input_events_reach_window_listeners_in_capture_and_bubble()
    {
        using var files = new Pages();
        var url = files.Write("window.html", """
            <style>html,body{margin:0}input{display:block;width:100px;height:30px;margin:0;border:0;padding:0}</style>
            <input id=a><div id=box style="width:100px;height:100px"></div>
            <script>
            var seen = {};
            ['pointerdown', 'mousedown', 'pointerup', 'mouseup', 'click', 'pointermove', 'mousemove',
             'keydown', 'keyup', 'beforeinput', 'input', 'focusin', 'focusout'].forEach(function (type) {
              window.addEventListener(type, function () { seen[type] = (seen[type] || '') + 'c'; report(); }, true);
              window.addEventListener(type, function () { seen[type] = (seen[type] || '') + 'b'; report(); });
            });
            function report() {
              document.title = Object.keys(seen).sort().map(function (k) { return k + ':' + seen[k].slice(0, 2); }).join(' ');
            }
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync(5, 5);
        await session.TypeTextAsync("x");
        await session.MoveAsync(5, 60);
        var state = (await session.ClickAsync(5, 60)).Value;

        state.Title.Should().Be(string.Join(' ',
            "beforeinput:cb", "click:cb", "focusin:cb", "focusout:cb", "input:cb", "keydown:cb", "keyup:cb",
            "mousedown:cb", "mousemove:cb", "mouseup:cb", "pointerdown:cb", "pointermove:cb", "pointerup:cb"));
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#dom-uievent-detail")]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-dblclick")]
    public async Task Quick_clicks_count_up_in_detail_and_the_second_fires_dblclick()
    {
        using var files = new Pages();
        var url = files.Write("count.html", """
            <style>html,body{margin:0}div{width:100px;height:100px}</style>
            <div id=a></div>
            <p id=log></p>
            <script>
            var log = [];
            ['mousedown', 'mouseup', 'click', 'dblclick', 'auxclick'].forEach(function (type) {
              document.addEventListener(type, function (e) {
                log.push(type + ':' + e.detail + (e.composed ? '' : ':uncomposed') + (e.view === window ? '' : ':noview'));
                document.getElementById('log').textContent = log.join(' ');
              });
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync(10, 10);
        await session.ClickAsync(12, 11);
        await session.ClickAsync(12, 11);
        await session.AdvanceAsync(clock, 1000);
        await session.ClickAsync(12, 11);
        await session.ClickAsync(40, 40);
        await session.MouseDownAsync(40, 40, MouseButton.Auxiliary);
        await session.MouseUpAsync(40, 40, MouseButton.Auxiliary);

        (await session.QueryAsync("#log")).Single().Text.Should().Be(string.Join(' ',
            "mousedown:1 mouseup:1 click:1",
            "mousedown:2 mouseup:2 click:2 dblclick:2",
            "mousedown:3 mouseup:3 click:3",
            "mousedown:1 mouseup:1 click:1",
            "mousedown:1 mouseup:1 click:1",
            "mousedown:1 mouseup:1 auxclick:1"));
    }

    [SpecFact]
    [Spec("pointerlock", "https://w3c.github.io/pointerlock/#dom-mouseevent-movementx", "5")]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-mouseevent-screenx", "12")]
    public async Task Moves_report_movement_and_viewport_coordinates()
    {
        using var files = new Pages();
        var url = files.Write("move.html", """
            <style>html,body{margin:0}div{width:400px;height:400px}</style>
            <div id=a></div>
            <p id=log></p>
            <script>
            var log = [];
            ['pointermove', 'mousemove', 'click'].forEach(function (type) {
              document.addEventListener(type, function (e) {
                log.push(type + ':' + [e.clientX, e.clientY, e.screenX, e.screenY, e.pageX, e.pageY, e.movementX, e.movementY].join(','));
                document.getElementById('log').textContent = log.join(' ');
              });
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ScrollToAsync(0, 50);

        await session.MoveAsync(10, 20);
        await session.MoveAsync(15, 12);
        await session.ClickAsync(15, 12);

        (await session.QueryAsync("#log")).Single().Text.Should().Be(string.Join(' ',
            "pointermove:10,20,10,20,10,70,0,0",
            "mousemove:10,20,10,20,10,70,0,0",
            "pointermove:15,12,15,12,15,62,5,-8",
            "mousemove:15,12,15,12,15,62,5,-8",
            "click:15,12,15,12,15,62,0,0"));
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#events-mouseevent-event-order")]
    public async Task A_press_at_a_new_point_moves_the_pointer_there_first()
    {
        using var files = new Pages();
        var url = files.Write("jump.html", """
            <style>html,body{margin:0}div{width:100px;height:50px}</style>
            <div id=a></div><div id=b></div>
            <p id=log></p>
            <script>
            var log = [];
            ['mouseover', 'mousemove', 'mousedown', 'mouseup', 'click'].forEach(function (type) {
              document.addEventListener(type, function (e) {
                log.push(type + '@' + e.target.id);
                document.getElementById('log').textContent = log.join(' ');
              });
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MoveAsync(10, 10);
        await session.ClickAsync(10, 60);

        (await session.QueryAsync("#log")).Single().Text.Should().Be(
            "mouseover@a mousemove@a mouseover@b mousemove@b mousedown@b mouseup@b click@b");
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-click")]
    public async Task A_click_whose_press_and_release_differ_goes_to_their_common_ancestor()
    {
        using var files = new Pages();
        var url = files.Write("common.html", """
            <style>html,body{margin:0}span{display:block;width:100px;height:50px}</style>
            <section id=s><span id=a></span><span id=b></span></section>
            <script>document.addEventListener('click', function (e) { document.title = e.target.id; });</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MouseDownAsync(10, 10, MouseButton.Primary);
        var state = await session.MouseUpAsync(10, 60, MouseButton.Primary);

        state.Value.Title.Should().Be("s");
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#retarget", "4.2.2")]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-mouseenter")]
    public async Task Pointer_events_from_a_closed_shadow_tree_reach_the_host_retargeted_and_enter_crosses_into_it()
    {
        using var files = new Pages();
        var url = files.Write("shadow.html", """
            <style>html,body{margin:0}</style>
            <div id=host><template shadowrootmode=closed><style>span{display:block;width:100px;height:50px}</style><span id=in></span><slot></slot></template><b id=light style="display:block;width:100px;height:50px">x</b></div>
            <div id=out style="width:100px;height:50px"></div>
            <script>
            var host = document.getElementById('host'), hostLog = [], docLog = [];
            ['mouseover', 'mouseenter', 'click'].forEach(function (type) {
              host.addEventListener(type, function (e) {
                hostLog.push(type + ':' + e.target.id + (type === 'click' ? ':' + e.composedPath().length : ''));
                report();
              });
            });
            document.addEventListener('click', function (e) { docLog.push(e.target.id + ':' + e.composedPath().length); report(); });
            function report() { document.title = hostLog.join(' ') + ' | ' + docLog.join(' '); }
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MoveAsync(10, 125);
        await session.MoveAsync(10, 25);
        await session.ClickAsync(10, 25);
        var state = await session.ClickAsync(10, 75);

        state.Value.Title.Should().Be("mouseover:host mouseenter:host click:host:5 mouseover:light click:light:6 | host:5 light:6");
    }

    [SpecFact]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-active-pseudo", "6.2")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics-other.html#selector-active", "4.16.3")]
    public async Task Active_matches_the_pressed_element_and_its_ancestors_until_release()
    {
        using var files = new Pages();
        var url = files.Write("active.html", """
            <style>html,body{margin:0}span{display:block;width:100px;height:50px}#wrap:active{color:rgb(255, 0, 0)}</style>
            <div id=wrap><span id=a>x</span></div><span id=b>y</span>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MouseDownAsync(10, 10, MouseButton.Primary);
        var pressed = await session.GetComputedStyleAsync("#wrap", Starling.Css.Properties.PropertyId.Color);
        await session.MoveAsync(10, 60);
        var away = await session.GetComputedStyleAsync("#wrap", Starling.Css.Properties.PropertyId.Color);
        await session.MouseUpAsync(10, 60, MouseButton.Primary);
        var released = await session.GetComputedStyleAsync("#wrap", Starling.Css.Properties.PropertyId.Color);

        pressed.Should().Be("rgb(255, 0, 0)");
        away.Should().Be("rgb(255, 0, 0)");
        released.Should().NotBe("rgb(255, 0, 0)");
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-wheel")]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#scrolling-events", "13")]
    public async Task Wheel_fires_before_scrolling_and_a_cancelled_wheel_does_not_scroll()
    {
        using var files = new Pages();
        var url = files.Write("wheel.html", """
            <style>html,body{margin:0}#box{width:100px;height:100px;overflow:auto}#tall{height:1000px}#page{height:2000px}</style>
            <div id=box><div id=tall></div></div><div id=page></div>
            <p id=log></p>
            <script>
            var log = [], cancel = true;
            document.getElementById('tall').addEventListener('wheel', function (e) {
              log.push('wheel@' + e.target.id + ':' + e.deltaX + ',' + e.deltaY + ',' + e.deltaMode + ',' + e.clientX + ',' + e.cancelable + ',' + e.composed + ':' + document.getElementById('box').scrollTop);
              if (cancel) { e.preventDefault(); cancel = false; }
              document.getElementById('log').textContent = log.join(' ');
            });
            document.getElementById('box').addEventListener('scroll', function () {
              log.push('scroll:' + document.getElementById('box').scrollTop);
              document.getElementById('log').textContent = log.join(' ');
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ScrollAsync(10, 10, 0, 40);
        await session.AdvanceAsync(clock, 50);
        await session.ScrollAsync(10, 10, 0, 40);
        await session.AdvanceAsync(clock, 100);
        var state = await session.ScrollAsync(10, 10, 0, -100);

        (await session.QueryAsync("#log")).Single().Text.Should().Be(
            "wheel@tall:0,40,0,10,true,true:0 wheel@tall:0,40,0,10,true,true:0 scroll:40 wheel@tall:0,-100,0,10,true,true:40");
        state.ScrollY.Should().Be(0);
    }

    [TestMethod]
    [Spec("css-overscroll-1", "https://drafts.csswg.org/css-overscroll/#overscroll-behavior-properties")]
    [DataRow("auto", "contain", 0, 30)]
    [DataRow("hidden", "none", 0, 30)]
    [DataRow("clip", "contain", 25, 30)]
    public async Task Wheel_chains_only_the_allowed_axes_to_the_viewport(
        string overflow, string behaviorX, int expectedX, int expectedY)
    {
        using var files = new Pages();
        var url = files.Write("wheel-boundary.html", $$"""
            <style>
            body { margin: 0; width: 600px; height: 600px }
            section { width: 100px; height: 100px; overflow: {{overflow}}; overscroll-behavior: {{behaviorX}} auto }
            </style><section></section>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var state = await session.ScrollAsync(10, 10, 25, 30);

        state.ScrollX.Should().Be(expectedX);
        state.ScrollY.Should().Be(expectedY);
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-propagation", "3.3")]
    [DataRow("body{margin:0;overflow:hidden}", DisplayName = "body hidden")]
    [DataRow("body{margin:0;overflow-y:hidden}", DisplayName = "body hidden on the y axis")]
    [DataRow("html{overflow:hidden}body{margin:0}", DisplayName = "root hidden")]
    [DataRow("html{overflow:clip}body{margin:0}", DisplayName = "root clip")]
    [DataRow("html,body{height:100%;margin:0}body{overflow:hidden}", DisplayName = "full-height body hidden")]
    public async Task Wheel_does_not_scroll_a_viewport_whose_overflow_is_hidden(string style)
    {
        using var files = new Pages();
        var url = files.Write("hidden-wheel.html", "<style>" + style + "</style><div style=\"height:600px\"></div>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var state = await session.ScrollAsync(10, 10, 0, 100);

        state.ScrollY.Should().Be(0);
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-propagation", "3.3")]
    [DataRow("document.body.style.overflow", DisplayName = "inline style on body")]
    [DataRow("document.body.className", DisplayName = "class on body")]
    [DataRow("document.documentElement.className", DisplayName = "class on the root")]
    public async Task Wheel_follows_an_overflow_that_script_changes_after_load(string target)
    {
        using var files = new Pages();
        var url = files.Write("toggle-wheel.html", "<style>body{margin:0}.hidden{overflow:hidden}</style><div style=\"height:600px\"></div>"
            + "<script>addEventListener('click', () => { " + target + " = " + target + " ? '' : 'hidden'; });</script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync(10, 10);
        var locked = await session.ScrollAsync(10, 10, 0, 100);
        await session.ClickAsync(10, 10);
        var unlocked = await session.ScrollAsync(10, 10, 0, 100);

        locked.ScrollY.Should().Be(0, "the viewport takes the hidden overflow the script set");
        unlocked.ScrollY.Should().Be(100, "the viewport takes the visible overflow again");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-hidden", "3.1")]
    [DataRow("body{margin:0;overflow:hidden}", DisplayName = "body hidden")]
    [DataRow("html{overflow:hidden;height:100%}body{margin:0}", DisplayName = "full-height root hidden")]
    public async Task Script_scrolls_a_viewport_whose_overflow_is_hidden(string style)
    {
        using var files = new Pages();
        var url = files.Write("hidden-script.html", "<style>" + style + "</style><div style=\"height:600px\"></div>"
            + "<script>window.scrollTo(0, 100); document.title = document.documentElement.scrollTop + ',' + document.body.scrollTop"
            + " + ',' + getComputedStyle(document.body).overflowY;</script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(url);

        var bodyOverflow = style.StartsWith("body", StringComparison.Ordinal) ? "hidden" : "visible";
        loaded.Value.Title.Should().Be("100,0," + bodyOverflow,
            "the root reads the viewport offset, the body is not a scroll container, and its computed overflow does not change");
        loaded.Value.ScrollY.Should().Be(100);
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-scrolltop", "6")]
    public async Task Quirks_body_whose_overflow_propagates_scrolls_the_viewport()
    {
        using var files = new Pages();
        var path = Path.Combine(files.Directory, "quirks.html");
        File.WriteAllText(path, """
            <html><body style="margin:0;overflow:hidden"><div style="height:600px"></div>
            <script>document.body.scrollTop = 100;
            document.title = scrollY + ',' + document.body.scrollTop + ',' + (document.scrollingElement === document.body);</script>
            </body></html>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri);

        loaded.Value.Title.Should().Be("100,100,true", "the body is not potentially scrollable, so it reads and scrolls the viewport");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-scrolltop", "6")]
    public async Task Quirks_root_element_neither_reads_nor_scrolls_the_viewport()
    {
        using var files = new Pages();
        var path = Path.Combine(files.Directory, "quirks-root.html");
        File.WriteAllText(path, """
            <html><body style="margin:0"><div style="height:600px"></div>
            <script>const root = document.documentElement;
            window.scrollTo(0, 50); const read = root.scrollTop + ',' + root.scrollLeft;
            root.scrollTop = 100; root.scrollLeft = 10; const written = scrollY;
            root.scrollTo(0, 150); root.scrollBy(0, 10); root.scroll(0, 20);
            document.title = read + ',' + written + ',' + scrollY;</script>
            </body></html>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri);

        loaded.Value.Title.Should().Be("0,0,50,50");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-scrollheight", "6")]
    [DataRow("", "100,200", DisplayName = "quirks mode")]
    [DataRow("<!doctype html>", "200,200", DisplayName = "no-quirks mode")]
    public async Task Root_scroll_height_reads_the_viewport_outside_quirks_mode(string doctype, string expected)
    {
        using var files = new Pages();
        var path = Path.Combine(files.Directory, "root-size.html");
        File.WriteAllText(path, doctype + """
            <html><body style="margin:0"><div style="height:100px"></div>
            <script>document.title = document.documentElement.scrollHeight + ',' + innerHeight;</script>
            </body></html>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri);

        loaded.Value.Title.Should().Be(expected);
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#potentially-scrollable", "2")]
    public async Task Quirks_body_under_a_clipping_root_reads_the_viewport()
    {
        using var files = new Pages();
        var path = Path.Combine(files.Directory, "quirks-clip.html");
        File.WriteAllText(path, """
            <html style="overflow:clip;height:1000px"><body style="margin:0;height:100px;overflow:auto"><div style="height:600px"></div>
            <script>window.scrollTo(0, 50);
            document.title = document.body.scrollTop + ',' + (document.scrollingElement === null);</script>
            </body></html>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri);

        loaded.Value.Title.Should().Be("50,true",
            "clip on the parent keeps the body from being potentially scrollable, but scrollingElement reads that clip as hidden");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#overflow-propagation", "3.3")]
    public async Task Body_scrolls_itself_when_the_root_overflow_propagates()
    {
        using var files = new Pages();
        var url = files.Write("root-hidden.html", """
            <style>html{overflow:hidden;height:600px}body{margin:0;height:100px;overflow:auto}</style>
            <div style="height:300px"></div>
            <script>document.body.addEventListener('scroll', () => document.title = String(document.body.scrollTop));</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ScrollAsync(10, 10, 0, 500);
        await session.ScrollAsync(10, 10, 0, 100);
        var state = await session.AdvanceAsync(clock, 16);

        state.Title.Should().Be("200", "the body scrolls to the end of its own range");
        state.ScrollY.Should().Be(0, "the root's hidden reaches the viewport");
    }

    [SpecFact]
    [Spec("css-flexbox-1", "https://drafts.csswg.org/css-flexbox-1/#flex-direction-property", "5.1")]
    public async Task Wheel_scrolls_a_reverse_flex_scroller_into_its_negative_range()
    {
        using var files = new Pages();
        var url = files.Write("wheel-reverse.html", """
            <style>html,body{margin:0}#box{display:flex;flex-direction:column-reverse;width:100px;height:100px;overflow:auto}#tall{flex:none;height:300px}#page{height:2000px}</style>
            <div id=box><div id=tall></div></div><div id=page></div>
            <p id=log></p>
            <script>
            var log = [];
            document.getElementById('box').addEventListener('scroll', function () {
              log.push(document.getElementById('box').scrollTop);
              document.getElementById('log').textContent = log.join(' ');
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ScrollAsync(10, 10, 0, -40);
        await session.AdvanceAsync(clock, 50);
        await session.ScrollAsync(10, 10, 0, -500);
        await session.AdvanceAsync(clock, 50);
        await session.ScrollAsync(10, 10, 0, 30);
        await session.AdvanceAsync(clock, 50);

        (await session.QueryAsync("#log")).Single().Text.Should().Be("-40 -200 -170");
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#scroll-an-element-into-view", "6")]
    public async Task A_selector_click_scrolls_the_element_into_view_and_clicks_its_centre()
    {
        using var files = new Pages();
        var url = files.Write("far.html", """
            <style>html,body{margin:0}#box{width:150px;height:100px;overflow:auto}#gap{height:400px}
            button{display:block;width:80px;height:20px;margin:0;border:0;padding:0}</style>
            <div id=box><div id=gap></div><button id=inner>in</button></div>
            <div style="height:1500px"></div><button id=far>far</button>
            <script>
            var log = [];
            document.addEventListener('click', function (e) {
              log.push(e.target.id + '@' + e.offsetX + ',' + e.offsetY + ':' + document.getElementById('box').scrollTop);
              document.title = log.join(' ');
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var inner = await session.ClickAsync("#inner");
        var far = await session.ClickAsync("#far");

        inner.IsOk.Should().BeTrue();
        far.IsOk.Should().BeTrue();
        far.Value.Title.Should().Be("inner@40,10:320 far@40,10:320");
        far.Value.ScrollY.Should().Be(1420);
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-click")]
    public async Task A_selector_click_on_a_covered_element_reports_what_covers_it()
    {
        using var files = new Pages();
        var url = files.Write("covered.html", """
            <style>html,body{margin:0}#target{width:100px;height:40px}
            #cover{position:fixed;left:0;top:0;width:200px;height:200px}</style>
            <div id=target></div><div id=cover></div><div id=hidden style="display:none"></div>
            <script>document.addEventListener('click', function (e) { document.title = e.target.id; });</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var covered = await session.ClickAsync("#target");
        var hidden = await session.ClickAsync("#hidden");

        covered.IsErr.Should().BeTrue();
        covered.Error.Message.Should().Be("The click at (50, 20) for the element matching '#target' reached <div#cover>, which covers it.");
        hidden.IsErr.Should().BeTrue();
        hidden.Error.Message.Should().Be("The element matching '#hidden' has no visible box to click.");
        (await session.AdvanceAsync()).Title.Should().Be("cover");
    }

    [SpecFact]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-hover-pseudo", "9.1")]
    public async Task Moving_the_hover_between_items_restyles_only_the_items_it_left_and_entered()
    {
        using var files = new Pages();
        var items = string.Concat(Enumerable.Range(0, 300).Select(i => $"<li><span>{i}</span></li>"));
        var url = files.Write("list.html", $$"""
            <style>html,body,ul{margin:0;padding:0}li{display:block;height:10px;color:rgb(1,2,3)}
            li:hover{background-color:rgb(0,0,255)}li:hover span{color:rgb(255,0,0)}</style>
            <ul>{{items}}</ul>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.MoveAsync(5, 5);
        var before = await session.StyleWorkCountsAsync();

        await session.MoveAsync(5, 15);

        var after = await session.StyleWorkCountsAsync();
        var restyled = after.Cascaded + after.Shared - before.Cascaded - before.Shared;
        restyled.Should().BeLessThanOrEqualTo(4, "only the two items and their spans change");
    }

    [TestMethod]
    [DataRow(10, PageCursor.Pointer)]
    [DataRow(30, PageCursor.Text)]
    [DataRow(50, PageCursor.Default)]
    [DataRow(70, PageCursor.Crosshair)]
    [DataRow(90, PageCursor.NotAllowed)]
    [DataRow(110, PageCursor.Pointer)]
    [DataRow(130, PageCursor.Default)]
    [Spec("css-ui-4", "https://www.w3.org/TR/css-ui-4/#cursor", section: "5.1.1")]
    public async Task A_move_reports_the_cursor_under_the_pointer(double y, PageCursor expected)
    {
        using var files = new Pages();
        var url = files.Write("cursor.html", """
            <style>body{margin:0;font:16px sans-serif}div{height:20px}</style>
            <div><a href="next.html">link</a></div>
            <div>plain</div>
            <div></div>
            <div style="cursor:crosshair"></div>
            <div style="cursor:not-allowed"><span>child</span></div>
            <div style="cursor:url(x.cur) 2 2, pointer"></div>
            <div><button style="margin:0;border:0;padding:0;font:16px sans-serif">label</button></div>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var state = await session.MoveAsync(5, y);

        state.Cursor.Should().Be(expected);
    }

    [SpecFact]
    [Spec("css-ui-4", "https://www.w3.org/TR/css-ui-4/#cursor", section: "5.1.1")]
    public async Task A_restyle_under_a_still_pointer_changes_the_cursor_on_the_next_advance()
    {
        using var files = new Pages();
        var url = files.Write("inspect.html", """
            <style>body{margin:0;font:16px sans-serif}html.inspecting main *{cursor:crosshair}</style>
            <main><section><p>Inspect me</p></section></main>
            <script>
            document.addEventListener('keydown', function (e) {
              if (e.key === 'i') { document.documentElement.classList.toggle('inspecting'); }
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        var before = await session.MoveAsync(5, 25);

        await session.PressKeyAsync("i");
        var inspecting = await session.AdvanceAsync();
        await session.PressKeyAsync("i");
        var after = await session.AdvanceAsync();

        before.Cursor.Should().Be(PageCursor.Text);
        inspecting.Cursor.Should().Be(PageCursor.Crosshair);
        after.Cursor.Should().Be(PageCursor.Text);
    }

    [TestMethod]
    public async Task The_cursor_is_default_without_a_page_after_a_load_and_after_a_pointer_cancel()
    {
        using var files = new Pages();
        var first = files.Write("first.html", """<style>body{margin:0}div{height:50px;cursor:wait}</style><div></div>""");
        var second = files.Write("second.html", """<style>body{margin:0}div{height:50px;cursor:help}</style><div></div>""");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        var empty = await session.GetStateAsync();
        (await session.NavigateLoadedAsync(first)).IsOk.Should().BeTrue();
        var moved = await session.MoveAsync(5, 10);

        var loaded = (await session.NavigateLoadedAsync(second)).Value;
        var settled = await session.AdvanceAsync();
        await session.MoveAsync(5, 10);
        var cancelled = await session.CancelPointerAsync();

        empty.Cursor.Should().Be(PageCursor.Default);
        moved.Cursor.Should().Be(PageCursor.Wait);
        loaded.Cursor.Should().Be(PageCursor.Default);
        settled.Cursor.Should().Be(PageCursor.Default);
        cancelled.Cursor.Should().Be(PageCursor.Default);
    }

    [TestMethod]
    public async Task Click_on_a_scrollbar_thumb_does_not_reach_the_content_under_it()
    {
        using var files = new Pages();
        var url = files.Write("thumb.html", """
            <style>body{margin:0}#sc{overflow:auto;width:60px;height:60px}#inner{height:300px}</style>
            <div id=sc><div id=inner></div></div>
            <script>
            document.title = 'none';
            document.addEventListener('click', e => { document.title = e.target.id; });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        using var frame = await session.ExportFrameAsync(CancellationToken.None);
        frame.GetPixel(55, 10).Should().NotBe(((byte)255, (byte)255, (byte)255, (byte)255), "the thumb paints at the point");

        var state = await session.ClickAsync(55, 10);

        state.Value.Title.Should().Be("none");
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-page-pointer-" + Guid.NewGuid());

        public Pages() => System.IO.Directory.CreateDirectory(Directory);

        public string Write(string name, string html)
        {
            var path = Path.Combine(Directory, name);
            File.WriteAllText(path, "<!doctype html><html><body>" + html + "</body></html>");
            return new Uri(path).AbsoluteUri;
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
