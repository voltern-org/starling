// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Dragging overlay scrollbar thumbs and clicking their tracks with the primary button.</summary>
[TestClass]
public sealed class PageSessionScrollbarPointerTests
{
    // A 200 by 200 viewport over a 1000px page: the vertical track runs from y 2 to 198 (196px), the thumb is
    // 196 * 200 / 1000 = 39.2px long and the bar is 6px wide at x 192 to 198.
    private const string TallPage = "<style>html,body{margin:0}body{height:1000px}</style>";
    private const double ViewportThumbTravel = 196 - 39.2;

    // A 100 by 100 scroller over 500px of content: the track is 96px long, the thumb 96 * 100 / 500 = 19.2px.
    private const double BoxThumbTravel = 96 - 19.2;
    private const double BoxRange = 400;

    private const string BoxLog = """
        <script>
        var box = document.getElementById('sc');
        box.addEventListener('scroll', function () { document.title = box.scrollTop + ',' + box.scrollLeft; });
        </script>
        """;

    [TestMethod]
    public async Task Dragging_the_viewport_thumb_scrolls_the_page_by_its_share_of_the_range()
    {
        using var files = new Pages();
        var url = files.Write("page.html", TallPage);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MouseDownAsync(195, 20, MouseButton.Primary);
        var state = await session.MoveAsync(195, 120);

        state.ScrollY.Should().BeApproximately(100 * 800 / ViewportThumbTravel, 0.01);
        (await session.MouseUpAsync(195, 120, MouseButton.Primary)).Value.ScrollY.Should().BeApproximately(100 * 800 / ViewportThumbTravel, 0.01);
    }

    [TestMethod]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#scrolling-events")]
    public async Task Dragging_the_viewport_thumb_fires_a_scroll_event_at_the_document()
    {
        using var files = new Pages();
        var url = files.Write("event.html", TallPage + """
            <script>
            document.addEventListener('scroll', function (e) { document.title = 'scroll@' + (e.target === document) + ':' + Math.round(window.scrollY); });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MouseDownAsync(195, 20, MouseButton.Primary);
        await session.MoveAsync(195, 120);
        await session.MouseUpAsync(195, 120, MouseButton.Primary);
        var state = await session.AdvanceAsync(clock, 50);

        state.Title.Should().Be("scroll@true:" + Math.Round(100 * 800 / ViewportThumbTravel).ToString(CultureInfo.InvariantCulture));
    }

    [TestMethod]
    public async Task Dragging_a_box_thumb_scrolls_the_box_and_not_the_page()
    {
        using var files = new Pages();
        var url = files.Write("box.html", """
            <style>html,body{margin:0}#sc{overflow:auto;width:100px;height:100px}#inner{height:500px}</style>
            <div id=sc><div id=inner></div></div>
            """ + BoxLog);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MouseDownAsync(95, 10, MouseButton.Primary);
        await session.MoveAsync(95, 60);
        await session.MouseUpAsync(95, 60, MouseButton.Primary);
        var state = await session.AdvanceAsync(clock, 50);

        ScrollTop(state).Should().BeApproximately(50 * BoxRange / BoxThumbTravel, 0.01);
        state.ScrollY.Should().Be(0);
    }

    [TestMethod]
    public async Task A_thumb_drag_keeps_scrolling_outside_the_bar_and_clamps_at_the_end()
    {
        using var files = new Pages();
        var url = files.Write("leave.html", """
            <style>html,body{margin:0}#sc{overflow:auto;width:100px;height:100px}#inner{height:500px}</style>
            <div id=sc><div id=inner></div></div>
            """ + BoxLog);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MouseDownAsync(95, 10, MouseButton.Primary);
        await session.MoveAsync(150, 40);
        var outside = await session.AdvanceAsync(clock, 50);
        await session.MoveAsync(-50, 1000);
        await session.MouseUpAsync(-50, 1000, MouseButton.Primary);
        var end = await session.AdvanceAsync(clock, 50);

        ScrollTop(outside).Should().BeApproximately(30 * BoxRange / BoxThumbTravel, 0.01);
        ScrollTop(end).Should().Be(BoxRange);
    }

    [TestMethod]
    public async Task Dragging_a_horizontal_thumb_scrolls_the_box_sideways()
    {
        using var files = new Pages();
        var url = files.Write("wide.html", """
            <style>html,body{margin:0}#sc{overflow:auto;width:100px;height:100px}#inner{width:500px;height:10px}</style>
            <div id=sc><div id=inner></div></div>
            """ + BoxLog);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MouseDownAsync(10, 95, MouseButton.Primary);
        await session.MoveAsync(60, 95);
        await session.MouseUpAsync(60, 95, MouseButton.Primary);
        var state = await session.AdvanceAsync(clock, 50);

        ScrollLeft(state).Should().BeApproximately(50 * BoxRange / BoxThumbTravel, 0.01);
    }

    [TestMethod]
    public async Task Dragging_the_left_bar_of_an_rtl_box_scrolls_it()
    {
        using var files = new Pages();
        var url = files.Write("rtl.html", """
            <style>html,body{margin:0}#sc{direction:rtl;overflow:auto;width:100px;height:100px}#inner{height:500px}</style>
            <div id=sc><div id=inner></div></div>
            """ + BoxLog);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MouseDownAsync(5, 10, MouseButton.Primary);
        await session.MoveAsync(5, 60);
        await session.MouseUpAsync(5, 60, MouseButton.Primary);
        var state = await session.AdvanceAsync(clock, 50);

        ScrollTop(state).Should().BeApproximately(50 * BoxRange / BoxThumbTravel, 0.01);
    }

    [TestMethod]
    public async Task Dragging_the_thumb_of_a_scaled_box_follows_the_pointer_in_its_plane()
    {
        using var files = new Pages();
        var url = files.Write("scaled.html", """
            <style>html,body{margin:0}#sc{overflow:auto;width:50px;height:50px;transform:scale(2);transform-origin:0 0}
            #inner{height:250px}</style>
            <div id=sc><div id=inner></div></div>
            """ + BoxLog);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        // In the box's plane the track is 46px long and the thumb takes the 16px minimum; the page shows both doubled.
        await session.MouseDownAsync(90, 10, MouseButton.Primary);
        await session.MoveAsync(90, 60);
        await session.MouseUpAsync(90, 60, MouseButton.Primary);
        var state = await session.AdvanceAsync(clock, 50);

        ScrollTop(state).Should().BeApproximately(25.0 * 200 / (46 - 16), 0.01);
    }

    [TestMethod]
    public async Task A_track_click_pages_once_toward_the_pointer()
    {
        using var files = new Pages();
        var url = files.Write("track.html", """
            <style>html,body{margin:0}#sc{overflow:auto;scrollbar-color:gray silver;width:100px;height:100px}#inner{height:500px}</style>
            <div id=sc><div id=inner></div></div>
            """ + BoxLog);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync(95, 80);
        var below = await session.AdvanceAsync(clock, 50);
        await session.ClickAsync(95, 80);
        var twice = await session.AdvanceAsync(clock, 50);
        await session.ClickAsync(95, 10);
        var above = await session.AdvanceAsync(clock, 50);

        ScrollTop(below).Should().Be(87.5);
        ScrollTop(twice).Should().Be(175);
        ScrollTop(above).Should().Be(87.5);
    }

    [TestMethod]
    [DataRow("", "inner,0")]
    [DataRow("scrollbar-color:gray silver;", "sc,87.5")]
    public async Task A_press_beside_the_thumb_pages_only_where_the_track_paints(string colors, string title)
    {
        using var files = new Pages();
        var url = files.Write("unpainted.html", $$"""
            <style>html,body{margin:0}#sc{overflow:auto;{{colors}}width:100px;height:100px}#inner{height:500px}</style>
            <div id=sc><div id=inner></div></div>
            <script>
            var target = 'none';
            document.addEventListener('mousedown', e => { target = e.target.id; });
            document.getElementById('sc').addEventListener('scroll', () => { target = 'sc'; });
            setInterval(() => { document.title = target + ',' + document.getElementById('sc').scrollTop; }, 10);
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync(95, 80);
        var state = await session.AdvanceAsync(clock, 50);

        state.Title.Should().Be(title);
    }

    [TestMethod]
    public async Task A_thumb_press_fires_no_mouse_events_and_keeps_focus_and_selection()
    {
        using var files = new Pages();
        var url = files.Write("quiet.html", """
            <style>html,body{margin:0}#sc{overflow:auto;width:100px;height:100px}#f{position:absolute;left:120px;top:0}</style>
            <button id=f>f</button>
            <div id=sc draggable=true>text text text text text text text text text text text text text text text
            text text text text text text text text text text text text text text text text text text text text text
            text text text text text text text text text text text text text text text text text text text text</div>
            <script>
            var log = [];
            for (const type of ['pointerdown', 'mousedown', 'pointermove', 'mousemove', 'pointerup', 'mouseup', 'click', 'dragstart']) {
              document.addEventListener(type, function () { log.push(type); });
            }
            document.getElementById('sc').addEventListener('scroll', function () {
              document.title = log.join(' ') + '|' + document.activeElement.id + '|' + getSelection().toString().length;
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#f");
        await session.MoveAsync(95, 10);
        await session.AdvanceAsync(clock, 50);
        await session.MoveAsync(110, 50);
        await session.MoveAsync(95, 10);
        await session.AdvanceAsync(clock, 50);

        await session.MouseDownAsync(95, 10, MouseButton.Primary);
        await session.MoveAsync(20, 60);
        await session.MouseUpAsync(20, 60, MouseButton.Primary);
        var state = await session.AdvanceAsync(clock, 50);

        state.Title.Should().Be("pointermove mousemove pointermove mousemove pointermove mousemove|f|0");
    }

    [TestMethod]
    public async Task Content_that_scrolls_under_a_dragging_pointer_gets_no_boundary_events()
    {
        using var files = new Pages();
        var url = files.Write("hover.html", """
            <style>html,body{margin:0}#sc{overflow:auto;width:100px;height:100px}.row{height:20px}</style>
            <div id=sc><div class=row id=a></div><div class=row id=b></div><div class=row id=c></div><div class=row id=d></div>
            <div class=row id=e></div><div class=row id=f></div><div class=row id=g></div><div class=row id=h></div></div>
            <script>
            var log = [];
            for (const type of ['pointerover', 'pointerout', 'mouseover', 'mouseout']) {
              document.addEventListener(type, function (e) { log.push(type + '@' + e.target.id); document.title = log.join(' ') + '|'; });
            }
            document.getElementById('sc').addEventListener('scroll', function () { document.title = log.join(' ') + '|'; });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MouseDownAsync(95, 10, MouseButton.Primary);
        await session.AdvanceAsync(clock, 50);
        await session.MoveAsync(50, 60);
        await session.AdvanceAsync(clock, 50);
        await session.MoveAsync(50, 90);
        var state = await session.AdvanceAsync(clock, 50);

        state.Title.Should().Be("pointerover@a mouseover@a|");
    }

    [TestMethod]
    public async Task A_selector_click_whose_point_lies_on_a_thumb_fails_without_pressing()
    {
        using var files = new Pages();
        var url = files.Write("covered.html", """
            <style>html,body{margin:0}</style>
            <div id=sc style="overflow:auto;width:200px;height:100px"><div style="height:400px">
            <span id=t style="float:right;width:6px;height:20px"></span><div id=other style="height:50px"></div></div></div>
            <script>
            var log = [];
            for (const type of ['mousedown', 'click']) {
              document.addEventListener(type, e => { log.push(type + '@' + e.target.id); document.title = log.join(' '); });
            }
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(300, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var result = await session.ClickAsync("#t");
        var after = await session.ClickAsync(50, 30);

        result.IsErr.Should().BeTrue();
        result.Error.Message.Should().Be("A scrollbar covers the point (197, 10) to click for the element matching '#t'.");
        after.Value.Title.Should().Be("mousedown@other click@other");
    }

    [TestMethod]
    public async Task Releasing_a_thumb_hovers_the_content_under_the_pointer()
    {
        using var files = new Pages();
        var url = files.Write("rehover.html", """
            <style>html,body{margin:0}#sc{overflow:auto;width:100px;height:100px}.row{height:20px}</style>
            <div id=sc><div class=row id=a></div><div class=row id=b></div><div class=row id=c></div><div class=row id=d></div>
            <div class=row id=e></div><div class=row id=f></div><div class=row id=g></div><div class=row id=h></div></div>
            <script>
            var log = [];
            for (const type of ['mouseover', 'mouseleave']) {
              document.addEventListener(type, e => { log.push(type + '@' + e.target.id); document.title = log.join(' '); }, true);
            }
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MoveAsync(95, 10);
        await session.MouseDownAsync(95, 10, MouseButton.Primary);
        await session.MoveAsync(95, 60);
        var state = await session.MouseUpAsync(95, 60, MouseButton.Primary);

        state.Value.Title.Should().Be("mouseover@a mouseleave@a mouseover@g");
    }

    [TestMethod]
    public async Task A_new_press_after_a_lost_release_ends_the_drag_and_reaches_the_content()
    {
        using var files = new Pages();
        var url = files.Write("lost.html", """
            <style>html,body{margin:0}#sc{overflow:auto;width:100px;height:100px}#inner{height:500px}</style>
            <div id=sc><div id=inner></div></div>
            <script>
            var box = document.getElementById('sc');
            document.addEventListener('click', e => { document.title = e.target.id + ',' + box.scrollTop; });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MouseDownAsync(95, 10, MouseButton.Primary);
        await session.MoveAsync(95, 60);
        var clicked = await session.ClickAsync(50, 50);
        await session.MoveAsync(95, 90);
        var moved = await session.ClickAsync(50, 50);

        var dragged = (50 * BoxRange / BoxThumbTravel).ToString(CultureInfo.InvariantCulture);
        clicked.Value.Title.Should().Be("inner," + dragged);
        moved.Value.Title.Should().Be("inner," + dragged);
    }

    [TestMethod]
    public async Task A_press_beside_the_bar_reaches_the_content()
    {
        using var files = new Pages();
        var url = files.Write("beside.html", """
            <style>html,body{margin:0}#sc{overflow:auto;width:100px;height:100px}#inner{height:500px}</style>
            <div id=sc><div id=inner></div></div>
            <script>document.addEventListener('click', e => { document.title = e.target.id; });</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var state = await session.ClickAsync(85, 10);

        state.Value.Title.Should().Be("inner");
    }

    [TestMethod]
    public async Task An_element_over_a_box_bar_takes_the_press()
    {
        using var files = new Pages();
        var url = files.Write("cover.html", """
            <style>html,body{margin:0}#sc{overflow:auto;width:100px;height:100px}#inner{height:500px}
            #cover{position:absolute;left:80px;top:0;width:30px;height:100px;z-index:1}</style>
            <div id=sc><div id=inner></div></div><div id=cover></div>
            <script>
            document.addEventListener('click', e => { document.title = e.target.id + ',' + document.getElementById('sc').scrollTop; });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var state = await session.ClickAsync(95, 80);

        state.Value.Title.Should().Be("cover,0");
    }

    [TestMethod]
    public async Task A_box_without_a_scrollbar_keeps_its_edge_clickable()
    {
        using var files = new Pages();
        var url = files.Write("none.html", """
            <style>html,body{margin:0}#sc{overflow:auto;scrollbar-width:none;width:100px;height:100px}#inner{height:500px}</style>
            <div id=sc><div id=inner></div></div>
            <script>document.addEventListener('click', e => { document.title = e.target.id; });</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var state = await session.ClickAsync(95, 10);

        state.Value.Title.Should().Be("inner");
    }

    [TestMethod]
    public async Task A_secondary_press_on_a_thumb_reaches_the_content()
    {
        using var files = new Pages();
        var url = files.Write("secondary.html", """
            <style>html,body{margin:0}#sc{overflow:auto;width:100px;height:100px}#inner{height:500px}</style>
            <div id=sc><div id=inner></div></div>
            <script>document.addEventListener('mousedown', e => { document.title = e.target.id + ',' + e.button; });</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var state = await session.MouseDownAsync(95, 10, MouseButton.Secondary);

        state.Title.Should().Be("inner,2");
    }

    private static double ScrollTop(PageState state) => double.Parse((state.Title ?? "NaN,NaN").Split(',')[0], CultureInfo.InvariantCulture);

    private static double ScrollLeft(PageState state) => double.Parse((state.Title ?? "NaN,NaN").Split(',')[1], CultureInfo.InvariantCulture);

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-scrollbar-pointer-" + Guid.NewGuid());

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
