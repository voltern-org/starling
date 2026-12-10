// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

// The UI Events specification leaves the default action of these keys to the user agent. The amounts follow
// desktop browsers: 40 CSS px a line and 87.5% of the scrollport a page, in a 200 by 200 viewport here.
[TestClass]
public sealed class PageSessionKeyboardScrollTests
{
    private const string TallPage = "<style>html,body{margin:0}body{width:600px;height:2000px}</style>";

    [TestMethod]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-keydown")]
    [DataRow("PageDown", 0, 175)]
    [DataRow("PageDown PageDown PageUp", 0, 175)]
    [DataRow("Space", 0, 175)]
    [DataRow("Space Space Shift+Space", 0, 175)]
    [DataRow("End", 0, 1800)]
    [DataRow("End Home", 0, 0)]
    [DataRow("ArrowDown", 0, 40)]
    [DataRow("ArrowDown ArrowDown ArrowUp", 0, 40)]
    [DataRow("ArrowRight", 40, 0)]
    [DataRow("ArrowRight ArrowRight ArrowLeft", 40, 0)]
    [DataRow("Shift+PageDown", 0, 175)]
    public async Task Navigation_keys_scroll_the_document_with_no_focused_element(string keys, int expectedX, int expectedY)
    {
        using var files = new Pages();
        var url = files.Write("tall.html", TallPage);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var state = await PressAsync(session, keys);

        state.ScrollX.Should().Be(expectedX);
        state.ScrollY.Should().Be(expectedY);
    }

    [TestMethod]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-keydown")]
    [DataRow("Ctrl+PageDown")]
    [DataRow("Alt+ArrowDown")]
    [DataRow("Meta+Space")]
    [DataRow("Ctrl+End")]
    public async Task Keys_with_control_alt_or_meta_do_not_scroll(string keys)
    {
        using var files = new Pages();
        var url = files.Write("tall.html", TallPage);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var state = await PressAsync(session, keys);

        state.ScrollY.Should().Be(0);
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://www.w3.org/TR/css-overflow-3/#valdef-overflow-hidden", "3.1")]
    [DataRow("PageDown")]
    [DataRow("Space")]
    [DataRow("End")]
    [DataRow("ArrowDown")]
    public async Task Keys_do_not_scroll_a_viewport_whose_overflow_is_hidden(string keys)
    {
        using var files = new Pages();
        var url = files.Write("hidden.html", TallPage + "<style>body{overflow:hidden}</style>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var state = await PressAsync(session, keys);

        state.ScrollY.Should().Be(0);
    }

    [TestMethod]
    [Spec("dom", "https://dom.spec.whatwg.org/#dom-event-preventdefault")]
    public async Task A_cancelled_keydown_does_not_scroll()
    {
        using var files = new Pages();
        var url = files.Write("cancel.html", TallPage + """
            <script>document.addEventListener('keydown', function (e) { e.preventDefault(); });</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var state = await PressAsync(session, "PageDown Space End ArrowDown");

        state.ScrollY.Should().Be(0);
    }

    [TestMethod]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-keydown")]
    [DataRow("#text", "PageDown")]
    [DataRow("#text", "Space")]
    [DataRow("#text", "End")]
    [DataRow("#area", "PageDown")]
    [DataRow("#area", "ArrowDown")]
    [DataRow("#area", "Space")]
    [DataRow("#editable", "PageDown")]
    [DataRow("#editable", "Space")]
    [DataRow("#editable", "End")]
    [DataRow("#choice", "ArrowDown")]
    [DataRow("#choice", "End")]
    [DataRow("#choice", "PageDown")]
    [DataRow("#list", "ArrowDown")]
    [DataRow("#list", "PageDown")]
    [DataRow("#range", "PageDown")]
    [DataRow("#check", "Space")]
    public async Task A_key_that_a_focused_control_uses_does_not_scroll_the_page(string selector, string keys)
    {
        using var files = new Pages();
        var url = files.Write("controls.html", TallPage + """
            <input id=text value="some text"><textarea id=area>one
            two</textarea><div id=editable contenteditable>edit me</div>
            <select id=choice><option>a<option>b<option>c</select>
            <input id=range type=range><input id=check type=checkbox>
            <select id=list multiple><option>a<option>b<option>c</select>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync(selector);

        var state = await PressAsync(session, keys);

        state.ScrollY.Should().Be(0);
    }

    [TestMethod]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-keydown")]
    [DataRow("<input id=target type=date>", "ArrowUp ArrowDown ArrowLeft ArrowRight PageUp PageDown Home End Space")]
    [DataRow("<input id=target type=time>", "ArrowUp ArrowDown ArrowLeft ArrowRight PageUp PageDown Home End Space")]
    [DataRow("<input id=target type=month>", "ArrowUp ArrowDown ArrowLeft ArrowRight PageUp PageDown Home End Space")]
    [DataRow("<input id=target type=week>", "ArrowUp ArrowDown ArrowLeft ArrowRight PageUp PageDown Home End Space")]
    [DataRow("<input id=target type=datetime-local>", "ArrowUp ArrowDown ArrowLeft ArrowRight PageUp PageDown Home End Space")]
    [DataRow("<input id=target type=file>", "Space")]
    [DataRow("<input id=target type=color>", "Space")]
    [DataRow("<video id=target controls width=50 height=50></video>", "Space ArrowUp ArrowDown ArrowLeft ArrowRight")]
    [DataRow("<audio id=target controls></audio>", "Space ArrowUp ArrowDown ArrowLeft ArrowRight")]
    public async Task A_focused_control_keeps_each_navigation_key_from_the_page(string control, string keys)
    {
        using var files = new Pages();
        var url = files.Write("keeps.html", TallPage + control);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        // Focus scrolls a control wider than the viewport into view.
        var before = await session.FocusAsync("#target");

        var scrolled = new List<string>();
        foreach (var key in keys.Split(' '))
        {
            var state = await PressAsync(session, key);
            if (state.ScrollX != before.ScrollX || state.ScrollY != before.ScrollY)
            {
                scrolled.Add(key);
                before = state;
            }
        }

        scrolled.Should().BeEmpty();
    }

    [TestMethod]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-keydown")]
    public async Task PageDown_on_a_focused_iframe_scrolls_the_page()
    {
        using var files = new Pages();
        var url = files.Write("frame.html", TallPage + "<iframe id=target srcdoc=\"<p style='height:2000px'>x</p>\"></iframe>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        var before = await session.FocusAsync("#target");

        var state = await PressAsync(session, "PageDown");

        state.ScrollY.Should().BeGreaterThan(before.ScrollY);
    }

    [TestMethod]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#activation", "6.4")]
    public async Task Space_on_a_focused_button_clicks_it_and_does_not_scroll()
    {
        using var files = new Pages();
        var url = files.Write("button.html", TallPage + """
            <button id=go>go</button>
            <script>document.getElementById('go').addEventListener('click', function () { document.title = 'clicked'; });</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#go");

        var state = await PressAsync(session, "Space");

        state.Title.Should().Be("clicked");
        state.ScrollY.Should().Be(0);
    }

    [TestMethod]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-keydown")]
    public async Task Space_on_a_focused_link_scrolls_the_page()
    {
        using var files = new Pages();
        var url = files.Write("link.html", TallPage + "<a id=link href=\"#elsewhere\">link</a>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#link");

        var state = await PressAsync(session, "Space");

        state.ScrollY.Should().Be(175);
    }

    [TestMethod]
    [Spec("css-overscroll-1", "https://drafts.csswg.org/css-overscroll/#overscroll-behavior-properties")]
    [DataRow("auto", "auto", 175)]
    [DataRow("auto", "contain", 0)]
    [DataRow("hidden", "none", 0)]
    [DataRow("hidden", "auto", 175)]
    public async Task Keys_chain_to_the_document_only_where_the_wheel_does(string overflow, string behavior, int expectedY)
    {
        using var files = new Pages();
        var url = files.Write("boundary.html", TallPage + $$"""
            <style>#box{width:100px;height:100px;overflow:{{overflow}};overscroll-behavior:{{behavior}}}</style>
            <div id=box><span id=target tabindex=0>x</span></div>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#target");

        var wheel = await session.ScrollAsync(10, 10, 0, 175);
        await session.ScrollToAsync(0, 0);
        var key = await PressAsync(session, "PageDown");

        wheel.ScrollY.Should().Be(expectedY);
        key.ScrollY.Should().Be(expectedY);
    }

    [TestMethod]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-keydown")]
    public async Task A_key_with_an_open_select_picker_does_not_scroll_the_page()
    {
        using var files = new Pages();
        var url = files.Write("picker.html", TallPage + "<select id=choice><option>a<option>b<option>c</select>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#choice");
        await session.PressKeyAsync(" ");

        var state = await PressAsync(session, "PageDown End");

        state.ScrollY.Should().Be(0);
    }

    [TestMethod]
    [Spec("css-overflow-3", "https://drafts.csswg.org/css-overflow-3/#scroll-container")]
    public async Task Focus_in_a_scroll_container_scrolls_it_first_then_chains_to_the_document()
    {
        using var files = new Pages();
        var url = files.Write("box.html", TallPage + """
            <style>#box{width:100px;height:100px;overflow:auto}#inner{height:300px}</style>
            <div id=box><div id=inner><span id=target tabindex=0>x</span></div></div>
            <script>
            var log = [];
            document.getElementById('box').addEventListener('scroll', function () {
              log.push(document.getElementById('box').scrollTop);
              document.title = log.join(' ');
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#target");

        var steps = new List<string>();
        foreach (var key in new[] { "PageDown", "PageDown", "PageDown", "PageDown" })
        {
            await session.PressKeyAsync(key);
            var state = await session.AdvanceAsync(clock, 50);
            steps.Add(state.ScrollY.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        steps.Should().Equal("0", "0", "0", "175");
        (await session.AdvanceAsync(clock, 50)).Title.Should().Be("87.5 175 200");
    }

    [TestMethod]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#scrolling-events")]
    public async Task A_key_scroll_fires_a_scroll_event_at_the_document()
    {
        using var files = new Pages();
        var url = files.Write("event.html", TallPage + """
            <script>
            document.addEventListener('scroll', function (e) {
              document.title = 'scroll@' + (e.target === document) + ':' + window.scrollY;
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.PressKeyAsync("PageDown");
        var state = await session.AdvanceAsync(clock, 50);

        state.Title.Should().Be("scroll@true:175");
    }

    // Presses each space-separated key in turn. "Space" stands for " ", and a "Shift+", "Ctrl+", "Alt+" or "Meta+"
    // prefix holds that modifier.
    private static async Task<PageState> PressAsync(PageSession session, string keys)
    {
        PageState? state = null;
        foreach (var token in keys.Split(' '))
        {
            var parts = token.Split('+');
            var key = parts[^1] == "Space" ? " " : parts[^1];
            var held = parts[..^1];
            state = await session.PressKeyAsync(key, shift: held.Contains("Shift"), ctrl: held.Contains("Ctrl"),
                alt: held.Contains("Alt"), meta: held.Contains("Meta"));
        }

        return state!;
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-keyscroll-" + Guid.NewGuid());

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
