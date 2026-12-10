// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Properties;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Focus moves from host input and script, and the focus fixup when the focused element goes away.</summary>
[TestClass]
public sealed class PageSessionFocusTests
{
    private static async Task<string> Text(PageSession session, string selector)
        => (await session.QueryAsync(selector)).Single().Text;

    private static async Task<string> Ids(PageSession session, string selector)
        => string.Join(',', (await session.QueryAsync(selector)).Select(static e => e.Id));

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#dom-focus", "6.6.5")]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-focus-pseudo", "9.2")]
    public async Task Script_focus_restyles_focus_rules_for_script_reads_and_the_next_frame()
    {
        using var files = new Pages();
        var url = files.Write("restyle.html", """
            <style>#a:focus { color: rgb(0, 128, 0); } #box:focus-within { color: rgb(0, 0, 255); }</style>
            <div id=box><input id=a></div><p id=log></p>
            <script>
            setTimeout(function () {
              var a = document.getElementById('a');
              a.focus();
              document.getElementById('log').textContent = getComputedStyle(a).color;
            }, 10);
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.AdvanceAsync(clock, 50);

        (await Text(session, "#log")).Should().Be("rgb(0, 128, 0)");
        (await session.GetComputedStyleAsync("#a", PropertyId.Color)).Should().Be("rgb(0, 128, 0)");
        (await session.GetComputedStyleAsync("#box", PropertyId.Color)).Should().Be("rgb(0, 0, 255)");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics-other.html#selector-focus", "4.16.3")]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-focus-within-pseudo", "9.4")]
    public async Task Focus_into_a_shadow_tree_restyles_the_host_and_the_flat_tree_ancestors_of_a_slotted_element()
    {
        using var files = new Pages();
        var url = files.Write("shadow-focus.html", """
            <title>start</title>
            <style>#host:focus { color: rgb(0, 128, 0); }</style>
            <div id=host><input id=light></div>
            <script>
            var root = host.attachShadow({ mode: 'closed', delegatesFocus: true });
            root.innerHTML = '<style>p:focus-within { color: rgb(0, 0, 255); }</style><input id=inner><p><slot></slot></p>';
            var p = root.querySelector('p');
            document.title = getComputedStyle(p).color;
            document.addEventListener('keydown', function () { document.title = getComputedStyle(p).color; });
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        var unfocused = await session.GetComputedStyleAsync("#host", PropertyId.Color);

        await session.FocusAsync("#host");
        var hostFocused = await session.GetComputedStyleAsync("#host", PropertyId.Color);
        await session.FocusAsync("#light");
        var slotted = await session.PressKeyAsync("Shift");

        unfocused.Should().NotBe("rgb(0, 128, 0)");
        hostFocused.Should().Be("rgb(0, 128, 0)");
        (await session.GetComputedStyleAsync("#host", PropertyId.Color)).Should().Be(unfocused);
        slotted.Title.Should().Be("rgb(0, 0, 255)");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#unfocusing-steps", "6.6.4")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#event-input-change", "4.10.5.5")]
    public async Task Script_blur_commits_a_typed_change_before_blur()
    {
        using var files = new Pages();
        var url = files.Write("blur.html", """
            <input id=a><p id=log></p>
            <script>
            var a = document.getElementById('a');
            var log = [];
            ['change', 'blur'].forEach(function (type) {
              a.addEventListener(type, function () { log.push(type); document.getElementById('log').textContent = log.join(' '); });
            });
            a.addEventListener('input', function () { setTimeout(function () { a.blur(); }, 0); });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#a");

        await session.TypeTextAsync("x");
        await session.AdvanceAsync(clock, 20);

        (await Text(session, "#log")).Should().Be("change blur");
        (await Ids(session, ":focus")).Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#dom-focus", "6.6.5")]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#scroll-a-target-into-view")]
    public async Task Script_focus_scrolls_the_element_into_view_unless_prevent_scroll_is_set()
    {
        using var files = new Pages();
        var url = files.Write("scroll.html", """
            <div style="height: 3000px"></div><button id=far>far</button><div style="height: 3000px"></div>
            <script>
            var far = document.getElementById('far');
            setTimeout(function () { far.focus({ preventScroll: true }); }, 10);
            document.addEventListener('keydown', function () { far.blur(); far.focus(); });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var prevented = await session.AdvanceAsync(clock, 20);
        var scrolled = await session.PressKeyAsync("Shift", shift: true);

        prevented.ScrollY.Should().Be(0);
        scrolled.ScrollY.Should().BeGreaterThan(2000);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#flush-autofocus-candidates", "6.6.6")]
    public async Task Autofocus_focuses_the_first_autofocus_element_when_the_page_loads()
    {
        using var files = new Pages();
        var url = files.Write("autofocus.html", """
            <input id=x><input id=y autofocus><input id=z autofocus><p id=log></p>
            <script>
            document.getElementById('y').addEventListener('focus', function () { document.getElementById('log').textContent = 'focus'; });
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        (await Ids(session, ":focus")).Should().Be("y");
        (await Text(session, "#log")).Should().Be("focus");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#flush-autofocus-candidates", "6.6.6")]
    public async Task Autofocus_focuses_a_control_on_a_page_without_script()
    {
        using var files = new Pages();
        var url = files.Write("autofocus-plain.html", "<input id=x><input id=y autofocus>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.TypeTextAsync("abc");

        (await Ids(session, ":focus")).Should().Be("y");
        (await session.QueryAsync("#y"))[0].Value.Should().Be("abc");
    }

    [SpecFact]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-focus-visible-pseudo", "9.3")]
    public async Task Focus_visible_follows_keyboard_modality_and_text_entry()
    {
        using var files = new Pages();
        var url = files.Write("visible.html", """
            <button id=b style="position: absolute; left: 0; top: 0; width: 100px; height: 40px">b</button>
            <input id=t style="position: absolute; left: 0; top: 100px; width: 100px; height: 20px">
            <button id=other style="position: absolute; left: 0; top: 200px">o</button>
            <script>
            window.focusOther = function () { document.getElementById('other').focus(); };
            document.addEventListener('keydown', function (e) { if (e.key === 'o') focusOther(); });
            document.getElementById('b').addEventListener('click', function () { setTimeout(focusOther, 0); });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync(10, 10);
        var pointer = await Ids(session, ":focus-visible");
        await session.AdvanceAsync(clock, 10);
        var scriptAfterPointer = await Ids(session, ":focus-visible");
        await session.ClickAsync(10, 110);
        var textEntry = await Ids(session, ":focus-visible");
        await session.PressKeyAsync("Tab");
        var keyboard = await Ids(session, ":focus-visible");
        await session.ClickAsync(10, 10);
        await session.PressKeyAsync("o");
        var scriptAfterKey = await Ids(session, ":focus-visible");

        pointer.Should().BeEmpty();
        scriptAfterPointer.Should().BeEmpty();
        textEntry.Should().Be("t");
        keyboard.Should().Be("other");
        scriptAfterKey.Should().Be("other");
        (await Ids(session, ":focus")).Should().Be("other");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#the-accesskey-attribute", "6.7.2")]
    public async Task An_access_key_gives_keyboard_focus_and_a_trusted_click()
    {
        using var files = new Pages();
        var url = files.Write("accesskey.html", """
            <button id=k accesskey=k>k</button><p id=log></p>
            <script>
            document.getElementById('k').addEventListener('click', function (e) {
              document.getElementById('log').textContent = e.isTrusted + ' ' + document.activeElement.id;
            });
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.PressKeyAsync("K", shift: true, alt: true);

        (await Text(session, "#log")).Should().Be("true k");
        (await Ids(session, ":focus-visible")).Should().Be("k");
    }

    private const string FocusLog = """
        <p id=log></p>
        <script>
        var log = [];
        function name(n) { return n ? (n.id || n.localName) : 'null'; }
        ['focus', 'blur', 'focusin', 'focusout'].forEach(function (type) {
          document.addEventListener(type, function (e) {
            log.push(type + '@' + name(e.target) + '>' + name(e.relatedTarget) + ':' + name(document.activeElement)
              + (e.composed ? '' : ':uncomposed') + (e.isTrusted ? '' : ':untrusted'));
            document.getElementById('log').textContent = log.join(' ');
          }, true);
        });
        </script>
        """;

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#focus-update-steps", "6.6.4")]
    [Spec("ui-events", "https://w3c.github.io/uievents/#events-focusevent-event-order")]
    public async Task A_press_focuses_the_nearest_focusable_ancestor_and_blurs_on_a_plain_area()
    {
        using var files = new Pages();
        var url = files.Write("focus.html", """
            <style>html,body{margin:0}button,input,div{display:block;width:100px;height:30px;margin:0;padding:0;border:0}</style>
            <button id=b><span id=s>go</span></button><input id=i><div id=plain>x</div>
            """ + FocusLog);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync(5, 5);
        await session.ClickAsync(5, 45);
        await session.ClickAsync(5, 75);

        (await session.QueryAsync("#log")).Single().Text.Should().Be(string.Join(' ',
            "focus@b>null:b",
            "focusin@b>null:b",
            "blur@b>i:body",
            "focusout@b>i:body",
            "focus@i>b:i",
            "focusin@i>b:i",
            "blur@i>null:body",
            "focusout@i>null:body"));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/forms.html#the-label-element", "4.10.4")]
    public async Task Clicking_a_label_focuses_its_control_and_forwards_a_trusted_click()
    {
        using var files = new Pages();
        var url = files.Write("label.html", """
            <style>html,body{margin:0}label{display:block;height:30px}</style>
            <label id=l for=i>Name</label><input id=i>
            <script>
            document.getElementById('i').addEventListener('click', function (e) { document.title = 'click:' + e.isTrusted; });
            </script>
            """ + FocusLog);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        var state = await session.ClickAsync(5, 5);

        state.Value.Title.Should().Be("click:true");
        (await session.QueryAsync("#log")).Single().Text.Should().Be("focus@i>null:i focusin@i>null:i");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/infrastructure.html#dom-trees", "2.1.6")]
    public async Task Removing_the_focused_element_returns_focus_to_the_body_without_blur()
    {
        using var files = new Pages();
        var url = files.Write("remove.html", """
            <input id=i>
            <script>
            document.getElementById('i').addEventListener('focus', function () {
              setTimeout(function () { document.getElementById('i').remove(); }, 10);
            });
            </script>
            """ + FocusLog);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#i");
        await session.AdvanceAsync(clock, 100);

        var type = () => session.TypeTextAsync("x");

        await type.Should().ThrowExactlyAsync<NoTextControlFocusedException>();
        (await session.QueryAsync("#log")).Single().Text.Should().Be("focus@i>null:i focusin@i>null:i");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#update-the-rendering", "8.1.7.3")]
    [DataRow("disabled", "")]
    [DataRow("hidden", "")]
    public async Task A_focused_control_that_stops_being_focusable_is_blurred_at_the_next_frame(string attribute, string value)
    {
        using var files = new Pages();
        var url = files.Write("fixup.html", $$"""
            <input id=i>
            <script>
            document.getElementById('i').addEventListener('focus', function () {
              setTimeout(function () { document.getElementById('i').setAttribute('{{attribute}}', '{{value}}'); }, 10);
            });
            </script>
            """ + FocusLog);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#i");

        await session.AdvanceAsync(clock, 100);
        await session.AdvanceAsync(clock, 116);

        (await session.QueryAsync("#log")).Single().Text.Should().Be(
            "focus@i>null:i focusin@i>null:i blur@i>null:body focusout@i>null:body");
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-focus-" + Guid.NewGuid());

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
