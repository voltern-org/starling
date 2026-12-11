// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

[TestClass]
public sealed class PageSessionTests
{
    [TestMethod]
    [DataRow("localStorage", false, "null")]
    [DataRow("sessionStorage", true, "written")]
    [DataRow("sessionStorage", false, "null")]
    [DataRow("localStorage", true, "written")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webstorage.html#webstorage", "12")]
    public async Task Host_storage_respects_page_session_lifetime(string store, bool sameSession, string expected)
    {
        using var files = new Pages();
        files.Write("write.html", $"<script>{store}.setItem('key', 'written')</script>");
        files.Write("read.html", $"<title></title><script>document.querySelector('title').textContent = String({store}.getItem('key'))</script>");
        using var server = await SnapshotHttpServer.StartAsync(files.Directory);
        var origin = $"http://127.0.0.1:{server.Port}";
        await using var first = new PageSession();
        await using var second = new PageSession();
        (await first.NavigateLoadedAsync(origin + "/write.html")).IsOk.Should().BeTrue();
        var read = await (sameSession ? first : second).NavigateLoadedAsync(origin + "/read.html");
        read.Value.Title.Should().Be(expected);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#dom-history-length", "7.2.3")]
    public async Task Host_history_length_includes_previous_documents_and_script_entries()
    {
        using var files = new Pages();
        var one = files.Write("one.html", """
            <title></title><script>
            if (!history.state) { history.pushState(null, '', '#one'); history.pushState({tag:'saved'}, '', '#two'); }
            document.querySelector('title').textContent = history.state.tag;
            </script>
            """);
        var two = files.Write("two.html", "<title></title><script>document.querySelector('title').textContent = String(history.length)</script>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(one)).IsOk.Should().BeTrue();
        var loaded = (await session.NavigateLoadedAsync(two)).Value;
        loaded.Title.Should().Be("4");
        loaded.Url.Should().Be(two);
        var restored = (await session.BackLoadedAsync()).Value;
        restored.Url.Should().Be(one + "#two");
        restored.Title.Should().Be("saved");
        restored.History.Should().HaveCount(4);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#dom-history-length", "7.2.3")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#dom-navigation-entries", "7.2.6.3")]
    public async Task A_capped_history_drops_its_oldest_entries_and_cannot_traverse_to_them()
    {
        using var files = new Pages();
        files.Write("page.html", """
            <p></p><button id=far onclick="history.go(-3)">far</button><button id=back onclick="history.go(-2)">back</button>
            <script>
            if (location.search === '?4' && !location.hash) { history.pushState(null, '', '#pushed'); }
            document.querySelector('p').textContent = history.length + ':' + navigation.entries().length + ':' + navigation.currentEntry.index;
            </script>
            """);
        using var server = await SnapshotHttpServer.StartAsync(files.Directory);
        var page = $"http://127.0.0.1:{server.Port}/page.html";
        await using var session = new PageSession { MaxHistoryEntries = 3 };
        for (var i = 1; i <= 4; i++)
        {
            (await session.NavigateLoadedAsync($"{page}?{i}")).IsOk.Should().BeTrue();
        }

        var last = await session.ClickAsync("#far");
        last.Value.History.Should().Equal($"{page}?3", $"{page}?4", $"{page}?4#pushed");
        last.Value.Url.Should().Be($"{page}?4#pushed");
        (await session.QueryAsync("p")).Single().Text.Should().Be("3:3:2");

        var oldest = await session.ClickAsync("#back");
        oldest.Value.Url.Should().Be($"{page}?3");
        (await session.QueryAsync("p")).Single().Text.Should().Be("3:3:0");
        (await session.BackLoadedAsync()).IsOk.Should().BeFalse();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#shared-history-push/replace-state-steps", "7.2.3")]
    public async Task Host_history_traverses_script_entries()
    {
        using var files = new Pages();
        var one = files.Write("one.html", """
            <p>initial</p><script>
            history.pushState({n:2}, '', '#two'); history.replaceState({n:3}, '', '#three');
            window.addEventListener('popstate', function(e){document.querySelector('p').textContent = e.state ? String(e.state.n) : 'back';});
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(one)).Value.History.Should().Equal(one, one + "#three");
        (await session.BackLoadedAsync()).Value.Url.Should().Be(one);
        (await session.QueryAsync("p")).Single().Text.Should().Be("back");
        (await session.ForwardLoadedAsync()).Value.Url.Should().Be(one + "#three");
        (await session.QueryAsync("p")).Single().Text.Should().Be("3");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/dom.html#dom-document-cookie", "3.1.5")]
    [Spec("rfc6265bis", "https://httpwg.org/http-extensions/draft-ietf-httpbis-rfc6265bis.html#name-non-http-apis", "5.8.2")]
    public async Task Script_and_http_share_the_session_cookie_jar()
    {
        string? secondPageCookies = null;
        using var server = await StubHttpServer.StartAsync(request =>
        {
            var lines = request.Split("\r\n");
            var path = lines[0].Split(' ')[1];
            var (headers, body) = path switch
            {
                "/one" => ("Set-Cookie: from_doc=1; Path=/\r\nSet-Cookie: hidden=2; Path=/; HttpOnly\r\n",
                    "<title></title><script src=/sub.js></script><script>document.cookie = 'from_script=3; Path=/'; document.querySelector('title').textContent = document.cookie;</script>"),
                "/sub.js" => ("Set-Cookie: from_sub=4; Path=/\r\n", ";"),
                _ => ("", "<title>two</title>"),
            };
            if (path == "/two")
            {
                secondPageCookies = lines.FirstOrDefault(l => l.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))?["Cookie:".Length..].Trim() ?? "";
            }
            var type = path.EndsWith(".js", StringComparison.Ordinal) ? "text/javascript" : "text/html";
            return System.Text.Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\n{headers}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
        });
        var origin = $"http://127.0.0.1:{server.Port}";
        await using var session = new PageSession();

        var first = await session.NavigateLoadedAsync(origin + "/one");
        (await session.NavigateLoadedAsync(origin + "/two")).IsOk.Should().BeTrue();

        (first.Value.Title ?? "").Split("; ").Should().BeEquivalentTo("from_doc=1", "from_sub=4", "from_script=3");
        (secondPageCookies ?? "").Split("; ").Should().BeEquivalentTo("from_doc=1", "hidden=2", "from_sub=4", "from_script=3");
    }

    [TestMethod]
    public async Task History_commits_only_successful_loads_and_new_navigation_truncates_forward_entries()
    {
        using var files = new Pages();
        var first = files.Write("one.html", """
            <title>One</title><p>one</p><div id=old style="width:80px"></div>
            <script>window.addEventListener('unload', function(){
              var old = document.getElementById('old'); old.setAttribute('class','leaving');
              console.log('old width ' + old.offsetWidth);
            });</script>
            """);
        var second = files.Write("two.html", "<title>Two</title><p>two</p>");
        var third = files.Write("three.html", "<p>three</p>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(first)).IsOk.Should().BeTrue();
        (await session.NavigateLoadedAsync(second)).IsOk.Should().BeTrue();
        (await session.GetConsoleAsync()).Should().Contain(e => e.Message.Contains("old width 80"));
        (await session.BackLoadedAsync()).Value.Url.Should().Be(first);
        File.Delete(new Uri(second).LocalPath);
        (await session.ForwardLoadedAsync()).IsErr.Should().BeTrue();
        var state = await session.GetStateAsync();
        state.Url.Should().Be(first);
        state.HistoryIndex.Should().Be(0);
        state.CanGoForward.Should().BeTrue();
        (await session.QueryAsync("p")).Single().Text.Should().Be("one");
        (await session.NavigateLoadedAsync(third)).IsOk.Should().BeTrue();
        (await session.GetStateAsync()).History.Should().Equal(first, third);
        (await session.ReloadLoadedAsync()).IsOk.Should().BeTrue();
        (await session.GetStateAsync()).History.Should().HaveCount(2);
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-htmlelement-offsetwidth", "7")]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-keydown", "3.7.4.1")]
    public async Task Input_runs_scripts_and_honors_cancellation_without_a_window()
    {
        using var files = new Pages();
        var url = files.Write("input.html", """
            <input id=q value=ab><button id=button>Go</button><p id=out>none</p><div id=width style="width:50vw"></div>
            <script>
            var q = document.getElementById('q');
            q.addEventListener('input', function () { document.getElementById('out').textContent = q.value; });
            q.addEventListener('keydown', function (e) { if (e.key === 'Backspace') e.preventDefault(); });
            q.addEventListener('beforeinput', function (e) { if (e.data === '!') e.preventDefault(); });
            window.addEventListener('resize', function () {
              q.setAttribute('data-viewport', innerWidth + ':' + innerHeight);
              q.setAttribute('data-width', document.getElementById('width').offsetWidth);
            });
            document.getElementById('button').addEventListener('click', function () {
              document.getElementById('out').textContent = 'clicked'; console.log('button clicked');
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(240, 120), 16));
        using var navigation = new CancellationTokenSource();
        (await session.NavigateLoadedAsync(url, navigation.Token)).IsOk.Should().BeTrue();
        navigation.Cancel();
        await session.FocusAsync("#q");
        await session.TypeTextAsync("cd");
        await session.PressKeyAsync("Backspace");
        await session.TypeTextAsync("!");
        (await session.QueryAsync("#q")).Single().Value.Should().Be("abcd");
        (await session.QueryAsync("#out")).Single().Text.Should().Be("abcd");
        await session.ResizeAsync(new ViewportSize(320, 160));
        (await session.QueryAsync("#q[data-viewport='320:160']")).Should().HaveCount(1);
        (await session.QueryAsync("#q[data-width='160']")).Should().HaveCount(1);
        await session.ClickAsync("#button");
        (await session.QueryAsync("#out")).Single().Text.Should().Be("clicked");
        (await session.GetConsoleAsync()).Should().Contain(e => e.Message.Contains("button clicked"));
    }

    private const string KeyLogScript = """
        <p id=log></p>
        <script>
        var log = [];
        ['keydown', 'keyup', 'beforeinput', 'input'].forEach(function (type) {
          document.addEventListener(type, function (e) {
            log.push(type + ':' + (e.key || e.data) + '@' + (e.target.id || e.target.localName));
            document.getElementById('log').textContent = log.join(' ');
          });
        });
        </script>
        """;

    // Blazor's EventDelegator (blazor.web.js) listens on document, bails unless
    // event.target instanceof Element, then walks event.composedPath() looking
    // for an own `_blazorEvents_*` expando. @oninput / @onclick never fire unless
    // host TypeTextAsync / ClickAsync events pass those checks.
    private const string EventDelegatorScript = """
        <p id=log></p>
        <script>
        var key = '_blazorEvents_1';
        function installDelegator(eventName) {
          document.addEventListener(eventName, function (e) {
            if (!(e.target instanceof Element)) {
              document.getElementById('log').textContent = eventName + ':not-element';
              return;
            }
            var path = e.composedPath();
            var hit = false;
            for (var i = 0; i < path.length; i++) {
              if (Object.prototype.hasOwnProperty.call(path[i], key)
                  && path[i][key][eventName]) {
                hit = true;
                break;
              }
            }
            document.getElementById('log').textContent = [
              eventName,
              'targetEl=' + (e.target instanceof Element),
              'targetInput=' + (e.target instanceof HTMLInputElement),
              'ctor=' + Object.getPrototypeOf(e).constructor.name,
              'composed=' + e.composed,
              'path=' + path.length,
              'path0=' + (path[0] === e.target),
              'pathDoc=' + (path.indexOf(document) >= 0),
              'hasOwn=' + Object.prototype.hasOwnProperty.call(e.target, key),
              'hit=' + hit,
              'value=' + (e.target.value || '')
            ].join(' ');
          });
        }
        </script>
        """;

    // EventDelegator.createEventArgs for @oninput is parseChangeEvent, then
    // DotNet.invokeMethodAsync JSON.stringifies { value: element['value'] }.
    // For @onclick it is parseMouseEvent / parsePointerEvent, which reads
    // offsetX, pageX, movementX, … — a throwing getter aborts DispatchEvent.
    private const string CreateEventArgsScript = """
        <p id=args></p>
        <script>
        function parseChangeEvent(event) {
          var element = event.target;
          return { value: element['value'] };
        }
        function parseMouseEvent(event) {
          return {
            detail: event.detail,
            screenX: event.screenX, screenY: event.screenY,
            clientX: event.clientX, clientY: event.clientY,
            offsetX: event.offsetX, offsetY: event.offsetY,
            pageX: event.pageX, pageY: event.pageY,
            movementX: event.movementX, movementY: event.movementY,
            button: event.button, buttons: event.buttons,
            ctrlKey: event.ctrlKey, shiftKey: event.shiftKey,
            altKey: event.altKey, metaKey: event.metaKey,
            type: event.type
          };
        }
        function stringifyArgs(eventName, event) {
          try {
            var args = eventName === 'input' ? parseChangeEvent(event)
              : parseMouseEvent(event);
            return JSON.stringify(args);
          } catch (ex) {
            return 'THROW:' + (ex && ex.message ? ex.message : ex);
          }
        }
        </script>
        """;

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#the-accesskey-attribute", "6.7.2")]
    public async Task Alt_shift_and_an_access_key_focuses_and_clicks_its_element()
    {
        using var files = new Pages();
        var url = files.Write("accesskey.html", """
            <p id=out>?</p><button id=first accesskey="x">a</button><button id=b accesskey="? b">b</button>
            <script>
            document.getElementById('b').addEventListener('click', function () {
              document.getElementById('out').textContent = 'clicked ' + (document.activeElement && document.activeElement.id);
            });
            document.getElementById('b').setAttribute('data-label', document.getElementById('b').accessKeyLabel);
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.PressKeyAsync("b");
        (await session.QueryAsync("#out")).Single().Text.Should().Be("?");
        await session.PressKeyAsync("B", shift: true, alt: true);

        (await session.QueryAsync("#out")).Single().Text.Should().Be("clicked b");
        (await session.QueryAsync("#b[data-label='Alt+Shift+B']")).Should().HaveCount(1);
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#events-keyboard-event-order")]
    [Spec("ui-events", "https://w3c.github.io/uievents/#events-inputevents")]
    public async Task Typed_text_fires_keydown_input_and_keyup_for_each_character()
    {
        using var files = new Pages();
        var url = files.Write("typed.html", "<input id=q>" + KeyLogScript);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#q");

        await session.TypeTextAsync("ab");
        await session.PressKeyAsync("c");

        (await session.QueryAsync("#log")).Single().Text.Should().Be(
            "keydown:a@q beforeinput:a@q input:a@q keyup:a@q keydown:b@q beforeinput:b@q input:b@q keyup:b@q "
            + "keydown:c@q beforeinput:c@q input:c@q keyup:c@q");
        (await session.QueryAsync("#q")).Single().Value.Should().Be("abc");
    }

    [TestMethod]
    public async Task Typed_text_reaches_a_document_event_delegator()
    {
        using var files = new Pages();
        var url = files.Write("delegator-input.html", """
            <input id=q>
            """ + EventDelegatorScript + """
            <script>
            var q = document.getElementById('q');
            q[key] = { input: true };
            installDelegator('input');
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#q");

        await session.TypeTextAsync("ap");

        var log = (await session.QueryAsync("#log")).Single().Text;
        log.Should().Contain("hit=true", because: log);
        log.Should().Contain("value=ap", because: log);
        log.Should().Contain("targetEl=true", because: log);
        log.Should().Contain("path0=true", because: log);
        (await session.QueryAsync("#q")).Single().Value.Should().Be("ap");
    }

    [TestMethod]
    public async Task Selector_click_reaches_a_document_event_delegator()
    {
        using var files = new Pages();
        var url = files.Write("delegator-click.html", """
            <button type=button id=opt data-option=Apple>Apple</button>
            """ + EventDelegatorScript + """
            <script>
            var opt = document.getElementById('opt');
            opt[key] = { click: true };
            installDelegator('click');
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync("[data-option='Apple']");

        var log = (await session.QueryAsync("#log")).Single().Text;
        log.Should().Contain("hit=true", because: log);
        log.Should().Contain("targetEl=true", because: log);
        log.Should().Contain("path0=true", because: log);
    }

    [TestMethod]
    public async Task Typed_text_createEventArgs_json_includes_the_input_value()
    {
        using var files = new Pages();
        var url = files.Write("delegator-input-args.html", """
            <input id=q>
            """ + EventDelegatorScript + CreateEventArgsScript + """
            <script>
            var q = document.getElementById('q');
            q[key] = { input: true };
            document.addEventListener('input', function (e) {
              document.getElementById('args').textContent = stringifyArgs('input', e);
            });
            installDelegator('input');
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#q");

        await session.TypeTextAsync("ap");

        var args = (await session.QueryAsync("#args")).Single().Text;
        args.Should().NotContain("THROW:", because: args);
        args.Should().Contain("\"value\":\"ap\"", because: args);
    }

    [TestMethod]
    public async Task Selector_click_createEventArgs_json_serializes_mouse_fields()
    {
        using var files = new Pages();
        var url = files.Write("delegator-click-args.html", """
            <button type=button id=opt data-option=Apple>Apple</button>
            """ + EventDelegatorScript + CreateEventArgsScript + """
            <script>
            var opt = document.getElementById('opt');
            opt[key] = { click: true };
            document.addEventListener('click', function (e) {
              document.getElementById('args').textContent = stringifyArgs('click', e);
            });
            installDelegator('click');
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync("[data-option='Apple']");

        var args = (await session.QueryAsync("#args")).Single().Text;
        args.Should().NotContain("THROW:", because: args);
        args.Should().Contain("\"type\":\"click\"", because: args);
        args.Should().Contain("\"button\":", because: args);
    }

    // Blazor setListener runs from a render batch on an already-open WebSocket.
    // Load does not wait for that. A timer past the two-second load clock budget
    // stands in: TypeTextAsync before AdvanceAsync misses the delegator.
    [TestMethod]
    public async Task Typed_text_reaches_a_delegator_armed_after_the_load_pump()
    {
        using var files = new Pages();
        var url = files.Write("delayed-delegator.html", """
            <input id=q>
            """ + EventDelegatorScript + """
            <script>
            setTimeout(function () {
              var q = document.getElementById('q');
              q[key] = { input: true };
              installDelegator('input');
            }, 2500);
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#q");
        await session.TypeTextAsync("x");
        (await session.QueryAsync("#log")).Single().Text.Should().BeEmpty();

        await session.AdvanceAsync(elapsedMs: 3000);
        await session.TypeTextAsync("ap");

        var log = (await session.QueryAsync("#log")).Single().Text;
        log.Should().Contain("hit=true", because: log);
        log.Should().Contain("value=xap", because: log);
        (await session.QueryAsync("#q")).Single().Value.Should().Be("xap");
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-keydown")]
    public async Task Preventing_keydown_blocks_that_typed_character()
    {
        using var files = new Pages();
        var url = files.Write("blocked.html", """
            <input id=q>
            <script>
            document.getElementById('q').addEventListener('keydown', function (e) { if (e.key === 'b') e.preventDefault(); });
            </script>
            """ + KeyLogScript);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#q");

        await session.TypeTextAsync("abc");

        (await session.QueryAsync("#q")).Single().Value.Should().Be("ac");
        (await session.QueryAsync("#log")).Single().Text.Should().Be(
            "keydown:a@q beforeinput:a@q input:a@q keyup:a@q keydown:b@q keyup:b@q "
            + "keydown:c@q beforeinput:c@q input:c@q keyup:c@q");
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#dom-keyboardevent-key")]
    public async Task A_typed_or_pressed_character_outside_ascii_is_one_key()
    {
        using var files = new Pages();
        var url = files.Write("composed.html", "<input id=q>" + KeyLogScript);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#q");

        await session.TypeTextAsync("å\U0001F600");
        await session.PressKeyAsync("\U0001F601");

        (await session.QueryAsync("#log")).Single().Text.Should().Be(
            "keydown:å@q beforeinput:å@q input:å@q keyup:å@q "
            + "keydown:\U0001F600@q beforeinput:\U0001F600@q input:\U0001F600@q keyup:\U0001F600@q "
            + "keydown:\U0001F601@q beforeinput:\U0001F601@q input:\U0001F601@q keyup:\U0001F601@q");
        (await session.QueryAsync("#q")).Single().Value.Should().Be("å\U0001F600\U0001F601");
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#dom-keyboardevent-shiftkey")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#sequential-focus-navigation")]
    public async Task Key_presses_carry_modifiers_and_tab_moves_focus_in_sequential_order()
    {
        using var files = new Pages();
        var url = files.Write("tab.html", """
            <input id=a><input id=hidden type=hidden><button id=b disabled>B</button><a id=c href=next.html>C</a>
            <div id=skip tabindex=-1>skip</div><textarea id=d></textarea><span id=first tabindex=2>F</span><p id=log></p><p id=focus></p>
            <script>
            var log = [];
            document.addEventListener('keydown', function (e) {
              log.push(e.key + ':' + [e.shiftKey, e.ctrlKey, e.altKey, e.metaKey].map(Number).join(''));
              document.getElementById('log').textContent = log.join(' ');
              if (e.key === 'Tab' && e.ctrlKey) { e.preventDefault(); }
            });
            document.addEventListener('keyup', function () {
              document.getElementById('focus').textContent = document.activeElement.id;
            });
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        async Task<string> FocusedAfter(bool shift)
        {
            await session.PressKeyAsync("Tab", shift: shift);
            return (await session.QueryAsync("#focus")).Single().Text;
        }

        (await FocusedAfter(shift: false)).Should().Be("first");
        (await FocusedAfter(shift: false)).Should().Be("a");
        (await FocusedAfter(shift: false)).Should().Be("c");
        (await FocusedAfter(shift: false)).Should().Be("d");
        (await FocusedAfter(shift: true)).Should().Be("c");
        (await FocusedAfter(shift: true)).Should().Be("a");
        (await FocusedAfter(shift: true)).Should().Be("first");
        (await FocusedAfter(shift: true)).Should().Be("d");
        await session.PressKeyAsync("a", ctrl: true, alt: true, meta: true);
        (await session.QueryAsync("#d")).Single().Value.Should().BeEmpty();
        await session.PressKeyAsync("Tab", ctrl: true);
        (await session.QueryAsync("#focus")).Single().Text.Should().Be("d");
        (await session.QueryAsync("#log")).Single().Text.Should().Be(
            "Tab:0000 Tab:0000 Tab:0000 Tab:0000 Tab:1000 Tab:1000 Tab:1000 Tab:1000 a:0111 Tab:0100");
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#events-mouseevent-event-order")]
    [Spec("ui-events", "https://w3c.github.io/uievents/#dom-mouseevent-buttons")]
    public async Task Mouse_down_move_and_up_over_one_element_report_held_buttons_and_click_once()
    {
        using var files = new Pages();
        var url = files.Write("drag.html", """
            <style>html,body{margin:0}div{width:100px;height:50px}</style>
            <div id=one></div><div id=two></div><p id=log></p>
            <script>
            var log = [];
            ['mousedown', 'mousemove', 'mouseup', 'click'].forEach(function (type) {
              document.addEventListener(type, function (e) {
                log.push(type + '@' + e.target.id + ':' + e.button + '/' + e.buttons + '/'
                  + [e.shiftKey, e.ctrlKey, e.altKey, e.metaKey].map(Number).join(''));
                document.getElementById('log').textContent = log.join(' ');
              });
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MoveAsync(10, 10);
        await session.MouseDownAsync(10, 10, MouseButton.Primary, shift: true);
        await session.MoveAsync(60, 20);
        await session.MoveAsync(10, 60);
        await session.MouseDownAsync(10, 60, MouseButton.Secondary);
        await session.MoveAsync(70, 30);
        await session.MouseUpAsync(70, 30, MouseButton.Secondary);
        await session.MoveAsync(80, 40);
        (await session.MouseUpAsync(80, 40, MouseButton.Primary, ctrl: true)).IsOk.Should().BeTrue();
        await session.MoveAsync(10, 10);
        await session.MouseDownAsync(10, 10, MouseButton.Primary);
        await session.MoveAsync(10, 60);
        await session.MouseUpAsync(10, 60, MouseButton.Primary);
        await session.MouseDownAsync(10, 60, MouseButton.Auxiliary, alt: true, meta: true);
        await session.MouseUpAsync(10, 60, MouseButton.Auxiliary);

        (await session.QueryAsync("#log")).Single().Text.Should().Be(string.Join(' ',
            "mousemove@one:0/0/0000",
            "mousedown@one:0/1/1000",
            "mousemove@one:0/1/0000",
            "mousemove@two:0/1/0000",
            "mousedown@two:2/3/0000",
            "mousemove@one:0/3/0000",
            "mouseup@one:2/1/0000",
            "mousemove@one:0/1/0000",
            "mouseup@one:0/0/0100",
            "click@one:0/0/0100",
            "mousemove@one:0/0/0000",
            "mousedown@one:0/1/0000",
            "mousemove@two:0/1/0000",
            "mouseup@two:0/0/0000",
            "click@:0/0/0000",
            "mousedown@two:1/4/0011",
            "mouseup@two:1/0/0000"));
    }

    [SpecFact]
    [Spec("pointerevents", "https://w3c.github.io/pointerevents/#the-pointerdown-event")]
    [Spec("pointerevents", "https://w3c.github.io/pointerevents/#chorded-button-interactions")]
    public async Task Mouse_input_fires_pointer_events_before_the_compatibility_mouse_events()
    {
        using var files = new Pages();
        var url = files.Write("pointer.html", """
            <style>html,body{margin:0}div{width:100px;height:50px}</style>
            <div id=one></div><div id=two></div><p id=log></p>
            <script>
            var log = [];
            ['pointerdown', 'pointermove', 'pointerup', 'mousedown', 'mousemove', 'mouseup', 'click', 'auxclick',
              'contextmenu'].forEach(function (type) {
              document.addEventListener(type, function (e) {
                var entry = type + '@' + e.target.id + ':' + e.button + '/' + e.buttons;
                if (e instanceof PointerEvent) {
                  entry += '/' + [e.pointerId, e.pointerType, e.isPrimary, e.pressure, e.isTrusted].join(',');
                }
                if (type === 'pointermove') {
                  entry += '/c' + e.getCoalescedEvents().length;
                }
                log.push(entry);
                document.getElementById('log').textContent = log.join(' ');
              });
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MoveAsync(10, 10);
        await session.MouseDownAsync(10, 10, MouseButton.Primary);
        await session.MouseDownAsync(10, 10, MouseButton.Secondary);
        await session.MouseUpAsync(10, 10, MouseButton.Secondary);
        await session.MouseUpAsync(10, 10, MouseButton.Primary);
        await session.MouseDownAsync(10, 10, MouseButton.Auxiliary);
        await session.MouseUpAsync(10, 10, MouseButton.Auxiliary);

        (await session.QueryAsync("#log")).Single().Text.Should().Be(string.Join(' ',
            "pointermove@one:-1/0/1,mouse,true,0,true/c1",
            "mousemove@one:0/0",
            "pointerdown@one:0/1/1,mouse,true,0.5,true",
            "mousedown@one:0/1",
            "pointermove@one:2/3/1,mouse,true,0.5,true/c1",
            "mousedown@one:2/3",
            "contextmenu@one:2/3/1,mouse,true,0.5,true",
            "pointermove@one:2/1/1,mouse,true,0.5,true/c1",
            "mouseup@one:2/1",
            "auxclick@one:2/1/1,mouse,true,0.5,true",
            "pointerup@one:0/0/1,mouse,true,0,true",
            "mouseup@one:0/0",
            "click@one:0/0/1,mouse,true,0,true",
            "pointerdown@one:1/4/1,mouse,true,0.5,true",
            "mousedown@one:1/4",
            "pointerup@one:1/0/1,mouse,true,0,true",
            "mouseup@one:1/0",
            "auxclick@one:1/0/1,mouse,true,0,true"));
    }

    [SpecFact]
    [Spec("pointerevents", "https://w3c.github.io/pointerevents/#the-pointerover-event")]
    [Spec("ui-events", "https://w3c.github.io/uievents/#events-mouseevent-event-order")]
    public async Task Moving_between_elements_fires_boundary_events_in_pointer_then_mouse_order()
    {
        using var files = new Pages();
        var url = files.Write("boundary.html", """
            <style>html,body{margin:0}div{width:100px;height:50px}</style>
            <section id=outer><div id=a></div></section><div id=b></div><p id=log></p>
            <script>
            var log = [];
            ['pointerover', 'pointerout', 'pointerenter', 'pointerleave', 'mouseover', 'mouseout', 'mouseenter',
              'mouseleave'].forEach(function (type) {
              document.addEventListener(type, function (e) {
                if (e.target.id) {
                  log.push(type + '@' + e.target.id + (e.relatedTarget ? '>' + e.relatedTarget.id : ''));
                }
                document.getElementById('log').textContent = log.join(' ');
              }, true);
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MoveAsync(10, 10);
        await session.MoveAsync(10, 60);

        (await session.QueryAsync("#log")).Single().Text.Should().EndWith(string.Join(' ',
            "pointerout@a>b",
            "pointerleave@a>b",
            "pointerleave@outer>b",
            "mouseout@a>b",
            "mouseleave@a>b",
            "mouseleave@outer>b",
            "pointerover@b>a",
            "pointerenter@b>a",
            "mouseover@b>a",
            "mouseenter@b>a"));
    }

    [SpecFact]
    [Spec("pointerevents", "https://w3c.github.io/pointerevents/#setting-pointer-capture")]
    [Spec("pointerevents", "https://w3c.github.io/pointerevents/#implicit-release-of-pointer-capture")]
    public async Task Pointer_capture_retargets_events_until_the_button_is_released()
    {
        using var files = new Pages();
        var url = files.Write("capture.html", """
            <style>html,body{margin:0}div{width:100px;height:50px}</style>
            <div id=one></div><div id=two></div><p id=log></p>
            <script>
            var log = [];
            var one = document.getElementById('one');
            one.addEventListener('pointerdown', function (e) { one.setPointerCapture(e.pointerId); });
            ['gotpointercapture', 'lostpointercapture', 'pointermove', 'pointerup', 'mousemove', 'click'].forEach(function (type) {
              document.addEventListener(type, function (e) {
                log.push(type + '@' + e.target.id + (type === 'pointerup' ? ':' + one.hasPointerCapture(1) : ''));
                document.getElementById('log').textContent = log.join(' ');
              });
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MoveAsync(10, 10);
        await session.MouseDownAsync(10, 10, MouseButton.Primary);
        await session.MoveAsync(10, 60);
        await session.MouseUpAsync(10, 60, MouseButton.Primary);
        await session.MoveAsync(10, 61);

        (await session.QueryAsync("#log")).Single().Text.Should().Be(string.Join(' ',
            "pointermove@one",
            "mousemove@one",
            "gotpointercapture@one",
            "pointermove@one",
            "mousemove@one",
            "pointerup@one:true",
            "lostpointercapture@one",
            "click@one",
            "pointermove@two",
            "mousemove@two"));
    }

    [SpecFact]
    [Spec("pointerevents", "https://w3c.github.io/pointerevents/#compatibility-mapping-with-mouse-events")]
    public async Task Cancelling_pointerdown_suppresses_compatibility_mouse_events_but_not_click()
    {
        using var files = new Pages();
        var url = files.Write("prevent.html", """
            <style>html,body{margin:0}div{width:100px;height:50px}</style>
            <div id=one></div><p id=log></p>
            <script>
            var log = [];
            document.addEventListener('pointerdown', function (e) { e.preventDefault(); });
            ['pointerdown', 'pointerup', 'mousedown', 'mousemove', 'mouseup', 'click'].forEach(function (type) {
              document.addEventListener(type, function () {
                log.push(type);
                document.getElementById('log').textContent = log.join(' ');
              });
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.MoveAsync(10, 10);
        await session.MouseDownAsync(10, 10, MouseButton.Primary);
        await session.MoveAsync(12, 12);
        await session.MouseUpAsync(12, 12, MouseButton.Primary);
        await session.MoveAsync(14, 14);

        (await session.QueryAsync("#log")).Single().Text.Should().Be("mousemove pointerdown pointerup click mousemove");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/dom.html#current-document-readiness", "3.1.4")]
    public async Task Navigation_reports_document_readiness_to_scripts_in_order()
    {
        using var files = new Pages();
        var url = files.Write("ready.html", """
            <p id=log></p>
            <script>
            var seen = [];
            function note(tag) { seen.push(tag + ':' + document.readyState); document.getElementById('log').textContent = seen.join(' '); }
            note('inline');
            document.addEventListener('readystatechange', function () { note('change'); });
            document.addEventListener('DOMContentLoaded', function () { note('dcl'); });
            window.addEventListener('load', function () { note('load'); });
            </script>
            <script type=module>note('module');</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(240, 120), 16));

        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        (await session.QueryAsync("#log")).Single().Text.Should().Be(
            "inline:loading change:interactive module:interactive dcl:interactive change:complete load:complete");
    }

    [TestMethod]
    public async Task Cpu_frame_and_hit_testing_use_the_same_scrolled_viewport()
    {
        using var files = new Pages();
        var url = files.Write("scroll.html", """
            <style>html,body{margin:0}div{height:100px}#red{background:#ff0000}#blue{background:#0000ff}</style>
            <div id=red></div><div id=blue></div>
            <script>document.getElementById('blue').addEventListener('click', function(){this.setAttribute('data-hit','yes');});</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        (await session.GetStateAsync()).Viewport.Should().Be(new ViewportSize(80, 60));
        using var before = await session.RenderAsync();
        before.GetPixel(20, 20).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
        await session.ScrollToAsync(0, 100);
        using var after = await session.RenderAsync();
        after.Width.Should().Be(80);
        after.Height.Should().Be(60);
        after.GetPixel(20, 20).Should().Be(((byte)0, (byte)0, (byte)255, (byte)255));
        await session.ClickAsync(20, 20);
        (await session.QueryAsync("#blue[data-hit=yes]")).Should().HaveCount(1);
        (await session.ResizeAsync(new ViewportSize(110, 70))).Viewport.Should().Be(new ViewportSize(110, 70));
        (await session.GetStateAsync()).Viewport.Should().Be(new ViewportSize(110, 70));
        using var resized = await session.RenderAsync();
        resized.Width.Should().Be(110);
        resized.Height.Should().Be(70);
    }

    [TestMethod]
    public async Task Cancelled_navigation_keeps_the_current_page_and_disposal_rejects_new_calls()
    {
        using var files = new Pages();
        var url = files.Write("page.html", "<p>keep me</p>");
        var session = new PageSession();
        try
        {
            (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Func<Task> navigate = () => session.NavigateLoadedAsync(url, cancelled.Token);
            await navigate.Should().ThrowAsync<OperationCanceledException>();
            (await session.QueryAsync("p")).Single().Text.Should().Be("keep me");
        }
        finally
        {
            await session.DisposeAsync();
        }
        await session.DisposeAsync();
        Func<Task> query = () => session.QueryAsync("p");
        await query.Should().ThrowAsync<ObjectDisposedException>();
    }

    [TestMethod]
    public async Task Console_and_network_logs_are_isolated_between_sessions()
    {
        using var files = new Pages();
        files.Write("one.html", "<script>console.warn('only one')</script>");
        files.Write("two.html", "<script>console.log('only two')</script>");
        using var server = await SnapshotHttpServer.StartAsync(files.Directory);
        await using var first = new PageSession();
        await using var second = new PageSession();
        var one = $"http://127.0.0.1:{server.Port}/one.html";
        var two = $"http://127.0.0.1:{server.Port}/two.html";
        var results = await Task.WhenAll(first.NavigateLoadedAsync(one), second.NavigateLoadedAsync(two));
        results.Should().OnlyContain(r => r.IsOk);
        (await first.GetConsoleAsync()).Should().Contain(e => e.Message.Contains("only one"))
            .And.NotContain(e => e.Message.Contains("only two"));
        (await second.GetConsoleAsync()).Should().Contain(e => e.Message.Contains("only two"))
            .And.NotContain(e => e.Message.Contains("only one"));
        (await first.GetNetworkAsync()).Should().Contain(e => e.Url == one && e.StatusCode == 200)
            .And.NotContain(e => e.Url == two);
        (await second.GetNetworkAsync()).Should().Contain(e => e.Url == two && e.StatusCode == 200)
            .And.NotContain(e => e.Url == one);
    }

    [SpecFact]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-hover-pseudo", "9.1")]
    public async Task Hover_reflows_the_page_and_the_frame_clock_runs_timers_and_css_animations()
    {
        using var files = new Pages();
        var url = files.Write("frames.html", """
            <style>
            html,body{margin:0}#hover{width:20px;height:20px;background:red}
            #hover:hover{width:60px;background:blue}
            @keyframes color{from{background-color:rgb(255,0,0)}to{background-color:rgb(0,0,255)}}
            #animated{width:80px;height:40px;animation:color 1000ms linear forwards}
            </style>
            <div id=hover></div><div id=animated></div><p id=timer>waiting</p>
            <script>
            document.getElementById('hover').addEventListener('click',function(){
              setTimeout(function(){document.getElementById('timer').textContent='fired';},50);
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(120, 100), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.MoveAsync(10, 10);
        (await session.GetComputedStyleAsync("#hover", Starling.Css.Properties.PropertyId.Width)).Should().Be("60px");
        using var hover = await session.RenderAsync();
        hover.GetPixel(50, 10).Should().Be(((byte)0, (byte)0, (byte)255, (byte)255));
        await session.ClickAsync("#hover");
        (await session.QueryAsync("#timer")).Single().Text.Should().Be("waiting");
        await session.AdvanceAsync(clock, 100);
        (await session.QueryAsync("#timer")).Single().Text.Should().Be("fired");
        using var early = await session.RenderAsync();
        await session.AdvanceAsync(clock, 900);
        using var late = await session.RenderAsync();
        early.GetPixel(30, 40).R.Should().BeGreaterThan(early.GetPixel(30, 40).B);
        late.GetPixel(30, 40).B.Should().BeGreaterThan(late.GetPixel(30, 40).R);
    }

    private const string ElapsedClockScript = """
        <p id=clock>0.000</p><p id=entrance>waiting</p>
        <script>
        var start = performance.now();
        setInterval(function(){
          document.getElementById('clock').textContent = ((performance.now() - start) / 1000).toFixed(3);
        }, 100);
        setTimeout(function(){document.getElementById('entrance').textContent='shown';}, 300);
        </script>
        """;

    private static async Task<double> PageSecondsAsync(PageSession session) =>
        double.Parse((await session.QueryAsync("#clock")).Single().Text, System.Globalization.CultureInfo.InvariantCulture);

    [TestMethod]
    public async Task Repeating_timer_page_settles_with_a_small_page_clock_and_keeps_ticking_live()
    {
        using var files = new Pages();
        var url = files.Write("interval.html", ElapsedClockScript);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);

        var wall = System.Diagnostics.Stopwatch.StartNew();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        wall.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));

        (await session.QueryAsync("#entrance")).Single().Text.Should().Be("shown");
        var loaded = await PageSecondsAsync(session);
        loaded.Should().BeInRange(0.1, 2.5);

        await session.AdvanceAsync(clock, 300);
        (await PageSecondsAsync(session)).Should().BeApproximately(loaded + 0.3, 0.15);
    }

    [SpecFact]
    [Spec("hr-time", "https://w3c.github.io/hr-time/#clocks", "2.1 Clocks")]
    public async Task Animation_ticker_on_Date_now_reveals_content_during_load_settle()
    {
        using var files = new Pages();
        var url = files.Write("ticker.html", """
            <div id=intro style="opacity:0">intro</div>
            <script>
            var start = Date.now();
            requestAnimationFrame(function tick() {
              if (Date.now() - start >= 1000) {
                document.getElementById('intro').style.removeProperty('opacity');
                return;
              }
              requestAnimationFrame(tick);
            });
            </script>
            """);
        await using var session = new PageSession(new ManualPageClock());

        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        (await session.GetComputedStyleAsync("#intro", Starling.Css.Properties.PropertyId.Opacity)).Should().Be("1");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/timers-and-user-prompts.html#timer-initialisation-steps", "8.6")]
    public async Task A_timer_set_by_a_load_listener_waits_for_the_session_clock()
    {
        using var files = new Pages();
        var url = files.Write("intro.html", """
            <style>
            body{margin:0;background:#0000ff}#box{width:20px;height:20px;background:#ff0000;opacity:0}
            .intro #box{animation:reveal 400ms linear forwards}
            @keyframes reveal{from{opacity:0}to{opacity:1}}
            </style>
            <div id=layer><div id=box></div></div>
            <script>
            addEventListener('load', () => {
              const layer = document.getElementById('layer');
              layer.classList.add('intro');
              setTimeout(() => layer.classList.remove('intro'), 900);
            }, { once: true });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(80, 60), 16));

        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        var introAfterLoad = (await session.QueryAsync("#layer.intro")).Count;
        await session.AdvanceAsync(clock, 0);
        await session.AdvanceAsync(clock, 600);
        var introAfterAnimation = (await session.QueryAsync("#layer.intro")).Count;
        using var afterAnimation = await session.RenderAsync();
        await session.AdvanceAsync(clock, 1000);
        var introAfterTimer = (await session.QueryAsync("#layer.intro")).Count;

        introAfterLoad.Should().Be(1);
        introAfterAnimation.Should().Be(1);
        afterAnimation.GetPixel(10, 10).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
        introAfterTimer.Should().Be(0);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/timers-and-user-prompts.html#timers", "8.6")]
    public async Task A_repeating_timer_follows_the_session_clock_whether_or_not_a_fetch_is_in_flight()
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/data", () => ImageRouteServer.Response(200, "text/plain", "loaded"u8.ToArray()));
        server.Hold("/data");
        server.Page("/page", """
            <!doctype html><p id=ticks>0</p><p id=data>pending</p>
            <script>
            var ticks = 0;
            setInterval(() => document.getElementById('ticks').textContent = ++ticks, 100);
            fetch('/data').then(r => r.text()).then(t => document.getElementById('data').textContent = t);
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await server.Requested("/data");
        // Far past the session's real clock, so each advance below moves the page clock by exactly its step.
        const long Base = 10_000_000;
        await session.AdvanceAsync(clock, Base);

        var whileHeld = await TicksOverAsync(session, clock, Base, 10);
        server.Release("/data");
        var data = await ReadBodyAsync(session, clock, Base + 1000);
        var afterResponse = await TicksOverAsync(session, clock, Base + 1000, 10);

        whileHeld.Should().Be(10);
        data.Should().Be("loaded");
        afterResponse.Should().Be(10);
    }

    // Each read of the response body starts when the page takes up the previous one, so each round waits for the reads
    // in flight and then runs a frame at nowMs, which does not move the clock. The rounds end when the text is in.
    private static async Task<string> ReadBodyAsync(PageSession session, ManualPageClock clock, long nowMs)
    {
        var text = "";
        for (var round = 0; round < 10 && text != "loaded"; round++)
        {
            await session.WaitForResourceFetchesAsync();
            await session.AdvanceAsync(clock, nowMs);
            text = (await session.QueryAsync("#data")).Single().Text;
        }

        return text;
    }

    // The interval ticks over steps 100 ms advances of the session clock from fromMs.
    private static async Task<int> TicksOverAsync(PageSession session, ManualPageClock clock, long fromMs, int steps)
    {
        var before = int.Parse((await session.QueryAsync("#ticks")).Single().Text, System.Globalization.CultureInfo.InvariantCulture);
        for (var i = 1; i <= steps; i++)
        {
            await session.AdvanceAsync(clock, fromMs + i * 100);
        }

        return int.Parse((await session.QueryAsync("#ticks")).Single().Text, System.Globalization.CultureInfo.InvariantCulture) - before;
    }

    [SpecFact]
    [Spec("hr-time", "https://w3c.github.io/hr-time/#dom-performance-now", "3")]
    public async Task Performance_now_advances_while_a_script_runs()
    {
        using var files = new Pages();
        var url = files.Write("busy.html", """
            <title></title><script>
            const start = performance.now();
            let sum = 0;
            for (let i = 0; i < 2000000; i++) { sum += i; }
            document.title = String(performance.now() > start);
            </script>
            """);
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(url)).Value.Title.Should().Be("true");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#event-loop-processing-model", "8.1.7.3")]
    public async Task Frames_run_posted_messages_until_their_budget_and_leave_the_rest()
    {
        // As React's scheduler: each message works for 1 ms of performance.now() time, then posts the next.
        using var files = new Pages();
        var url = files.Write("chain.html", """
            <title>0</title><button id=go onclick="post()">go</button><script>
            const channel = new MessageChannel();
            let ran = 0;
            channel.port1.onmessage = () => {
              const start = performance.now();
              for (let i = 0; i < 1000000 && performance.now() - start < 1; i++) { }
              document.title = String(++ran);
              if (ran < 1000) { channel.port2.postMessage(0); }
            };
            function post() { channel.port2.postMessage(0); }
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ClickAsync("#go");

        PageState state = null!;
        for (var frame = 1; frame <= 5; frame++)
        {
            state = await session.AdvanceAsync(clock, frame * 16);
        }

        // One message per frame would be 5; all of them would be 1000.
        int.Parse(state.Title!, System.Globalization.CultureInfo.InvariantCulture).Should().BeInRange(10, 500);
    }

    [TestMethod]
    public async Task Cancelling_an_in_flight_load_releases_waiters_and_keeps_the_previous_document()
    {
        using var files = new Pages();
        var original = files.Write("original.html", "<p>original</p>");
        using var server = new ConcurrencyTrackingServer(new Dictionary<string, Route>
        {
            ["/slow"] = new("text/html", "<p>must not commit</p><script src='/wait.js'></script>", 0),
            ["/wait.js"] = new("text/javascript", "document.body.textContent = 'too late';", 10_000),
        });
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(original)).IsOk.Should().BeTrue();
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = session.NavigateAsync($"http://127.0.0.1:{server.Port}/slow", cancellation.Token);
        while (server.RequestsServed < 2)
        {
            await Task.Delay(10, deadline.Token);
        }
        var query = session.QueryAsync("p");
        query.IsCompleted.Should().BeFalse("page access waits for navigation to release the session");
        cancellation.Cancel();
        Func<Task> navigate = () => pending;
        await navigate.Should().ThrowAsync<OperationCanceledException>();
        (await query).Single().Text.Should().Be("original");
        (await session.GetStateAsync()).History.Should().Equal(original);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/links.html#following-hyperlinks", "4.6.4")]
    public async Task Links_resolve_relative_urls_unless_the_click_is_cancelled()
    {
        using var files = new Pages();
        var first = files.Write("links.html", """
            <a id=blocked href=next.html>Stay</a><a id=go href=next.html><span id=label>Go</span></a>
            <script>document.getElementById('blocked').addEventListener('click', function(e){e.preventDefault();});</script>
            """);
        var next = files.Write("next.html", "<p>destination</p>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(first)).IsOk.Should().BeTrue();
        (await session.ClickAsync("#blocked")).Value.Url.Should().Be(first);
        (await session.GetStateAsync()).History.Should().Equal(first);
        (await session.ClickAsync("#label")).Value.Url.Should().Be(next);
        (await session.QueryAsync("p")).Single().Text.Should().Be("destination");
        (await session.BackLoadedAsync()).Value.Url.Should().Be(first);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/links.html#following-hyperlinks", "4.6.4")]
    public async Task Fragment_link_click_stays_in_the_live_document()
    {
        using var files = new Pages();
        var first = files.Write("fragment.html", """
            <a id=go href=#part>Part</a><p id=part>part</p>
            <script>
            var changes = 0;
            addEventListener('hashchange', function () { changes++; document.title = changes + ':' + location.hash; });
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(first)).IsOk.Should().BeTrue();

        var clicked = (await session.ClickAsync("#go")).Value;
        var state = await session.AdvanceAsync();

        clicked.Title.Should().BeNull();
        state.Title.Should().Be("1:#part");
        state.History.Should().Equal(first, first + "#part");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#checkbox-state-(type=checkbox)", "4.10.5.1.15")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/forms.html#the-label-element", "4.10.4")]
    public async Task Clicking_a_checkbox_or_its_label_toggles_it_once()
    {
        using var files = new Pages();
        var page = files.Write("checkbox.html", """
            <input id=box type=checkbox><label id=label for=box>Box</label>
            <script>
            var box = document.getElementById('box'), changes = 0;
            box.addEventListener('change', function () { changes++; document.title = box.checked + ':' + changes; });
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        (await session.ClickAsync("#box")).Value.Title.Should().Be("true:1");
        (await session.ClickAsync("#label")).Value.Title.Should().Be("false:2");
    }

    [TestMethod]
    public async Task Page_calls_before_a_load_throw_no_page_loaded()
    {
        await using var session = new PageSession();

        var render = async () => { using var _ = await session.RenderAsync(); };
        var type = () => session.TypeTextAsync("x");

        await render.Should().ThrowExactlyAsync<NoPageLoadedException>();
        await type.Should().ThrowExactlyAsync<NoPageLoadedException>();
    }

    [TestMethod]
    [DataRow("<input id=field>", null)]
    [DataRow("<button id=field>Go</button>", "#field")]
    public async Task Typing_without_a_focused_text_control_throws_and_keeps_the_page(string body, string? focus)
    {
        using var files = new Pages();
        var url = files.Write("form.html", body);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        if (focus is not null)
        {
            await session.FocusAsync(focus);
        }

        var type = () => session.TypeTextAsync("x");

        await type.Should().ThrowExactlyAsync<NoTextControlFocusedException>();
        (await session.GetStateAsync()).Url.Should().Be(url);
    }

    [TestMethod]
    [DataRow(null, "body")]
    [DataRow("#go", "go")]
    public async Task Typing_without_a_focused_text_control_still_sends_the_keys(string? focus, string target)
    {
        using var files = new Pages();
        var url = files.Write("shortcut.html", "<button id=go>Go</button>" + KeyLogScript);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        if (focus is not null)
        {
            await session.FocusAsync(focus);
        }

        var type = () => session.TypeTextAsync("jk");

        await type.Should().ThrowExactlyAsync<NoTextControlFocusedException>();
        (await session.QueryAsync("#log")).Single().Text.Should().Be(
            $"keydown:j@{target} keyup:j@{target} keydown:k@{target} keyup:k@{target}");
    }

    [TestMethod]
    public async Task A_resize_before_the_first_navigation_sets_the_viewport_the_first_page_loads_with()
    {
        using var files = new Pages();
        var url = files.Write("sized.html", """
            <style>html,body{margin:0}#half{width:50vw;height:10px}</style>
            <div id=half></div>
            <script>
            var half = document.getElementById('half');
            half.setAttribute('data-inner', innerWidth + ':' + innerHeight);
            half.setAttribute('data-width', half.offsetWidth);
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(240, 120), 16));

        (await session.ResizeAsync(new ViewportSize(320, 160))).Viewport.Should().Be(new ViewportSize(320, 160));

        (await session.GetStateAsync()).Viewport.Should().Be(new ViewportSize(320, 160));
        (await session.GetFrameSizeAsync()).Should().Be(new FramePixelSize(320, 160));
        (await session.NavigateLoadedAsync(url)).Value.Viewport.Should().Be(new ViewportSize(320, 160));
        (await session.QueryAsync("#half[data-inner='320:160'][data-width='160']")).Should().HaveCount(1);
        using var frame = await session.RenderAsync();
        (frame.Width, frame.Height).Should().Be((320, 160));
    }

    [SpecFact]
    [Spec("css-shadow-1", "https://drafts.csswg.org/css-shadow-1/#flattening", "4.1")]
    [Spec("css-shadow-1", "https://drafts.csswg.org/css-shadow-1/#selectors-data-model", "3.2.1")]
    public async Task Frames_show_shadow_trees_with_their_own_styles_and_follow_a_later_attachShadow()
    {
        using var files = new Pages();
        var url = files.Write("shadow.html", """
            <style>
            html,body{margin:0}.fill{height:20px;background:rgb(255,0,0)}
            button{position:absolute;left:0;width:40px;height:10px}
            </style>
            <div id=styled><div class=fill></div></div><div class=fill></div>
            <div id=host><div class=fill></div></div><div class=fill style="background:rgb(0,128,0)"></div>
            <button id=attach style="top:100px">a</button><button id=fill style="top:110px">f</button>
            <script>
            document.getElementById('styled').attachShadow({ mode: 'open' }).innerHTML =
              '<style>.fill{height:20px;background:rgb(0,0,255)}</style><div class=fill></div>';
            var root;
            document.getElementById('attach').addEventListener('click', function () {
              root = document.getElementById('host').attachShadow({ mode: 'closed' });
            });
            document.getElementById('fill').addEventListener('click', function () {
              root.innerHTML = '<div style="height:20px;background:rgb(0,0,255)"></div>';
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(120, 120), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        var red = ((byte)255, (byte)0, (byte)0, (byte)255);
        var green = ((byte)0, (byte)128, (byte)0, (byte)255);
        var blue = ((byte)0, (byte)0, (byte)255, (byte)255);
        using (var loaded = await session.RenderAsync())
        {
            loaded.GetPixel(10, 10).Should().Be(blue, "the shadow tree replaces the light child, and the document's .fill rule stops at the boundary");
            loaded.GetPixel(10, 30).Should().Be(red, "the shadow sheet does not reach the document's .fill");
            loaded.GetPixel(10, 50).Should().Be(red);
            loaded.GetPixel(10, 70).Should().Be(green);
        }

        // The host stops rendering its child, so the next block moves up.
        await session.ClickAsync("#attach");
        using (var empty = await session.RenderAsync())
        {
            empty.GetPixel(10, 50).Should().Be(green);
        }

        await session.ClickAsync("#fill");
        using var filled = await session.RenderAsync();
        filled.GetPixel(10, 50).Should().Be(blue);
        filled.GetPixel(10, 70).Should().Be(green);
    }

    [SpecFact]
    [Spec("cssom-1", "https://drafts.csswg.org/cssom/#dom-cssstylesheet-insertrule", "6.1.2")]
    public async Task A_script_read_after_a_stylesheet_edit_uses_the_new_rules()
    {
        using var pages = new Pages();
        var url = pages.Write("sheet-edit.html", """
            <style>#box { width: 20px; height: 10px }</style>
            <div id=box></div><button id=button>edit</button>
            <script>
            document.getElementById('button').addEventListener('click', function () {
              var box = document.getElementById('box');
              document.styleSheets[0].insertRule('#box { width: 50px }', 1);
              box.setAttribute('data-width', box.offsetWidth);
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(240, 120), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync("#button");

        (await session.QueryAsync("#box[data-width='50']")).Should().HaveCount(1);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#clean-up-after-running-script", "8.1.4.4")]
    public async Task A_script_inserted_by_a_running_script_does_not_run_a_microtask_checkpoint()
    {
        using var files = new Pages();
        var url = files.Write("nested.html", """
            <p id=log></p>
            <script>
            function log(value) {
              var out = document.getElementById('log');
              out.textContent += (out.textContent ? ',' : '') + value;
            }
            Promise.resolve().then(function () { log('micro'); });
            var script = document.createElement('script');
            script.textContent = "log('inner')";
            document.body.appendChild(script);
            log('after');
            </script>
            """);
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        (await session.QueryAsync("#log")).Single().Text.Should().Be("inner,after,micro");
    }

    private static async Task<int> CountAsync(PageSession session, string selector) =>
        int.Parse((await session.QueryAsync(selector)).Single().Text, System.Globalization.CultureInfo.InvariantCulture);

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/timers-and-user-prompts.html#timer-initialisation-steps", "8.6")]
    public async Task Endless_zero_delay_timers_let_load_and_advance_return_within_the_clock_budget()
    {
        using var files = new Pages();
        var url = files.Write("busy.html", """
            <p id=hops>0</p><p id=ticks>0</p>
            <script>
            var hops = 0, ticks = 0;
            setTimeout(function hop() {
              document.getElementById('hops').textContent = ++hops;
              if (hops < 100000) setTimeout(hop, 0);
            }, 0);
            var id = setInterval(function () {
              document.getElementById('ticks').textContent = ++ticks;
              if (ticks >= 100000) clearInterval(id);
            }, 0);
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);

        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        var hops = await CountAsync(session, "#hops");
        var ticks = await CountAsync(session, "#ticks");

        // The 2 s load clock budget at one hop per 4 ms after six unclamped hops. Real time that the timers'
        // script takes also passes on the clock, so the two chains can stop one timer apart.
        hops.Should().BeInRange(400, 600);
        ticks.Should().BeInRange(hops - 1, hops + 1);

        // At most one timer per 4 ms of the 100 ms advance.
        await session.AdvanceAsync(clock, 100);
        (await CountAsync(session, "#hops")).Should().BeInRange(hops + 1, hops + 25);
        (await CountAsync(session, "#ticks")).Should().BeInRange(ticks + 1, ticks + 25);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/timers-and-user-prompts.html#timer-initialisation-steps", "8.6")]
    public async Task A_long_zero_delay_chain_during_load_completes_the_load_and_finishes_across_later_advances()
    {
        using var files = new Pages();
        var url = files.Write("chain.html", """
            <p id=hops>0</p><p id=state>pending</p><p id=load>no</p>
            <script>
            var hops = 0;
            addEventListener('load', function () { document.getElementById('load').textContent = document.readyState; });
            setTimeout(function hop() {
              document.getElementById('hops').textContent = ++hops;
              if (hops < 1000) { setTimeout(hop, 0); } else { document.getElementById('state').textContent = 'done'; }
            }, 0);
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);

        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        (await session.QueryAsync("#load")).Single().Text.Should().Be("complete");
        // At most six unclamped hops, then one per 4 ms. Real time that the hops' script takes also passes on
        // the clock, so it can leave fewer.
        var loaded = await CountAsync(session, "#hops");
        loaded.Should().BeInRange(7, 506);
        (await session.QueryAsync("#state")).Single().Text.Should().Be("pending");

        await session.AdvanceAsync(clock, 1000);
        (await CountAsync(session, "#hops")).Should().BeInRange(loaded + 1, loaded + 250);

        for (var time = 2000; time <= 10_000 && (await session.QueryAsync("#state")).Single().Text != "done"; time += 1000)
        {
            await session.AdvanceAsync(clock, time);
        }

        (await CountAsync(session, "#hops")).Should().Be(1000);
        (await session.QueryAsync("#state")).Single().Text.Should().Be("done");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#perform-a-microtask-checkpoint", "8.1.7.3")]
    public async Task Endless_promise_chain_lets_load_and_advance_return()
    {
        using var files = new Pages();
        var url = files.Write("spin.html", """
            <p id=jobs>0</p>
            <script>
            var jobs = 0, out = document.getElementById('jobs');
            setTimeout(function () {
              (function next() {
                if (++jobs % 1000 === 0) out.textContent = jobs;
                Promise.resolve().then(next);
              })();
            }, 0);
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);

        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        var loaded = await CountAsync(session, "#jobs");
        loaded.Should().BeGreaterThan(0);

        await session.AdvanceAsync(clock, 16);
        (await CountAsync(session, "#jobs")).Should().BeGreaterThan(loaded);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#the-navigate-event", "7.2.6.10")]
    public async Task A_link_click_fires_navigate_and_a_canceled_navigate_keeps_the_page()
    {
        using var files = new Pages();
        files.Write("links.html", """
            <a id=go href=next.html>Go</a>
            <script>
            var seen = 0;
            navigation.addEventListener('navigate', function (e) {
                seen++;
                document.title = [seen, e.navigationType, e.userInitiated, e.cancelable, e.destination.sameDocument].join(' ');
                if (seen === 1) { e.preventDefault(); }
            });
            </script>
            """);
        files.Write("next.html", "<title></title><script>document.title = navigation.activation.navigationType + ' ' + navigation.activation.from.url.split('/').pop()</script>");
        using var server = await SnapshotHttpServer.StartAsync(files.Directory);
        var first = $"http://127.0.0.1:{server.Port}/links.html";
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(first)).IsOk.Should().BeTrue();

        var canceled = (await session.ClickAsync("#go")).Value;
        var loaded = (await session.ClickAsync("#go")).Value;

        canceled.Url.Should().Be(first);
        canceled.Title.Should().Be("1 push true true false");
        loaded.Url.Should().Be($"http://127.0.0.1:{server.Port}/next.html");
        loaded.Title.Should().Be("push links.html");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#fire-a-traverse-navigate-event", "7.2.6.10")]
    public async Task Host_back_fires_a_traverse_navigate_event_that_cannot_be_canceled()
    {
        using var files = new Pages();
        files.Write("page.html", """
            <title></title><script>
            history.pushState(null, '', '#two');
            navigation.addEventListener('navigate', function (e) {
                document.title = [e.navigationType, e.userInitiated, e.cancelable, e.destination.index].join(' ');
                e.preventDefault();
            });
            </script>
            """);
        using var server = await SnapshotHttpServer.StartAsync(files.Directory);
        var page = $"http://127.0.0.1:{server.Port}/page.html";
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        var back = (await session.BackLoadedAsync()).Value;

        back.Url.Should().Be(page);
        back.Title.Should().Be("traverse true false 0");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#dom-navigation-activation", "7.2.6.5")]
    public async Task Activation_reports_how_each_document_became_active()
    {
        using var files = new Pages();
        const string Report = "<title></title><script>document.title = navigation.activation.navigationType + ' ' + (navigation.activation.from ? navigation.activation.from.url.split('/').pop() : 'none')</script>";
        files.Write("one.html", Report);
        files.Write("two.html", Report);
        using var server = await SnapshotHttpServer.StartAsync(files.Directory);
        var origin = $"http://127.0.0.1:{server.Port}";
        await using var session = new PageSession();

        var one = (await session.NavigateLoadedAsync(origin + "/one.html")).Value;
        var two = (await session.NavigateLoadedAsync(origin + "/two.html")).Value;
        var back = (await session.BackLoadedAsync()).Value;
        var reload = (await session.ReloadLoadedAsync()).Value;

        one.Title.Should().Be("push none");
        two.Title.Should().Be("push one.html");
        back.Title.Should().Be("traverse two.html");
        reload.Title.Should().Be("reload one.html");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/popover.html#hide-popover-algorithm", "6.12")]
    [DataRow("popovertarget=p")]
    [DataRow("commandfor=p command=toggle-popover")]
    public async Task Closing_a_popover_returns_focus_to_the_invoker_that_opened_it(string invoker)
    {
        using var files = new Pages();
        var url = files.Write("popover-focus.html", $"""
            <button id=open {invoker}>open</button>
            <div id=p popover><input id=field autofocus></div>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync("#open");
        await session.AdvanceAsync();
        var focusedWhileOpen = (await session.QueryAsync("#field:focus")).Count;
        await session.PressKeyAsync("Escape");
        await session.AdvanceAsync();

        focusedWhileOpen.Should().Be(1);
        (await session.QueryAsync("#p:popover-open")).Should().BeEmpty();
        (await session.QueryAsync("#open:focus")).Should().HaveCount(1);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/popover.html#topmost-clicked-popover", "6.12.4")]
    public async Task Clicking_the_command_invoker_of_an_open_popover_toggles_it_closed()
    {
        using var files = new Pages();
        var url = files.Write("popover-command.html", """
            <button id=open commandfor=p command=toggle-popover>open</button>
            <div id=p popover>p</div>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync("#open");
        await session.AdvanceAsync();
        var openedByFirstClick = (await session.QueryAsync("#p:popover-open")).Count;
        await session.ClickAsync("#open");
        await session.AdvanceAsync();

        openedByFirstClick.Should().Be(1);
        (await session.QueryAsync("#p:popover-open")).Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/popover.html#topmost-popover-ancestor", "6.12")]
    public async Task A_popover_opened_by_an_invoker_inside_another_nests_under_it()
    {
        using var files = new Pages();
        var url = files.Write("popover-nested.html", """
            <button id=open popovertarget=a>open</button>
            <div id=a popover><button id=inner commandfor=b command=show-popover>inner</button></div>
            <div id=b popover><span id=inside>inside</span></div>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync("#open");
        await session.AdvanceAsync();
        await session.ClickAsync("#inner");
        await session.AdvanceAsync();
        await session.ClickAsync("#inside");
        await session.AdvanceAsync();
        var openAfterInsideClick = (await session.QueryAsync("[popover]:popover-open")).Select(e => e.Id).ToArray();
        await session.PressKeyAsync("Escape");
        await session.AdvanceAsync();
        var openAfterEscape = (await session.QueryAsync("[popover]:popover-open")).Select(e => e.Id).ToArray();

        openAfterInsideClick.Should().Equal("a", "b");
        openAfterEscape.Should().Equal("a");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/popover.html#popover-light-dismiss", "6.12.4")]
    public async Task Escape_and_clicks_outside_dismiss_an_auto_popover()
    {
        using var files = new Pages();
        var url = files.Write("popover.html", """
            <button id=open popovertarget=p>open</button>
            <div id=outside>outside</div>
            <div id=p popover><span id=inside>inside</span></div>
            <div id=m popover=manual>manual</div>
            <p id=log></p>
            <script>
            document.getElementById('m').showPopover();
            document.getElementById('p').addEventListener('toggle', function (e) {
              var log = document.getElementById('log');
              log.textContent += e.newState + ' ';
            });
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync("#open");
        await session.AdvanceAsync();
        await session.ClickAsync("#inside");
        var keptOpen = (await session.QueryAsync("#p:popover-open")).Count;
        await session.ClickAsync("#outside");
        await session.AdvanceAsync();
        var afterOutside = (await session.QueryAsync("#p:popover-open")).Count;
        await session.ClickAsync("#open");
        await session.AdvanceAsync();
        await session.PressKeyAsync("Escape");
        await session.AdvanceAsync();

        (keptOpen, afterOutside).Should().Be((1, 0));
        (await session.QueryAsync("#p:popover-open")).Should().BeEmpty();
        (await session.QueryAsync("#m:popover-open")).Should().HaveCount(1);
        (await session.QueryAsync("#log")).Single().Text.Trim().Should().Be("open closed open closed");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#close-requests", "6.9.2")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#clean-up-after-running-script", "8.1.4.4")]
    public async Task Escape_fires_dialog_and_popover_events_as_user_input_with_microtasks_after_each_listener()
    {
        using var files = new Pages();
        var url = files.Write("escape-events.html", """
            <button id=b>b</button><dialog id=d><button>in</button></dialog><div id=p popover>p</div><p id=log></p>
            <script>
            function note(text) { log.textContent += text + ' '; }
            function watch(target, name) {
              for (const type of ['cancel', 'beforetoggle']) {
                target.addEventListener(type, () => { note(name + ':' + type); Promise.resolve().then(() => note('micro')); });
              }
            }
            watch(d, 'd');
            watch(p, 'p');
            b.addEventListener('focus', () => note('focus:b'));
            document.addEventListener('keydown', e => {
              if (e.key === 'd') { d.showModal(); } else if (e.key === 'p') { p.showPopover(); }
            });
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#b");
        await session.PressKeyAsync("d");
        await session.AdvanceAsync();
        await session.PressKeyAsync("p");
        await session.AdvanceAsync();
        var before = await Log(session);

        await session.PressKeyAsync("Escape");
        await session.AdvanceAsync();
        var popoverClosed = (await Log(session))[before.Length..];
        await session.PressKeyAsync("Escape");
        await session.AdvanceAsync();
        var dialogClosed = (await Log(session))[(before.Length + popoverClosed.Length)..];

        popoverClosed.Trim().Should().Be("p:beforetoggle micro");
        dialogClosed.Trim().Should().Be("d:cancel micro d:beforetoggle micro focus:b");

        static async Task<string> Log(PageSession session) => (await session.QueryAsync("#log")).Single().Text;
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/popover.html#attr-popover-hint", "6.12")]
    public async Task Escape_closes_the_hint_popover_before_the_auto_popover()
    {
        using var files = new Pages();
        var url = files.Write("hint.html", """
            <div id=a popover>a</div><div id=h popover=hint>h</div>
            <script>
            document.getElementById('a').showPopover();
            document.getElementById('h').showPopover();
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.PressKeyAsync("Escape");
        var afterFirst = (await session.QueryAsync(":popover-open")).Select(static e => e.Text.Trim()).ToList();
        await session.PressKeyAsync("Escape");

        afterFirst.Should().Equal("a");
        (await session.QueryAsync(":popover-open")).Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics-other.html#selector-user-invalid", "4.16.3")]
    public async Task An_edited_field_matches_user_invalid_once_focus_leaves_it()
    {
        using var files = new Pages();
        var url = files.Write("user-invalid.html", """
            <input id=a required minlength=3><input id=b>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.FocusAsync("#a");
        await session.TypeTextAsync("x");
        var whileEditing = (await session.QueryAsync("#a:user-invalid")).Count;
        await session.FocusAsync("#b");
        var afterLeaving = (await session.QueryAsync("#a:user-invalid")).Count;
        var untouched = (await session.QueryAsync("#b:user-valid, #b:user-invalid")).Count;

        (whileEditing, afterLeaving, untouched).Should().Be((0, 1, 0));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interactive-elements.html#the-dialog-element", "4.11.4")]
    public async Task A_modal_dialog_blocks_clicks_outside_and_closes_on_Escape()
    {
        using var files = new Pages();
        var url = files.Write("dialog.html", """
            <button id=outside>outside</button>
            <button id=openany>open any</button>
            <dialog id=d><button id=inside>inside</button></dialog>
            <dialog id=any closedby=any>any</dialog>
            <p id=log></p>
            <script>
            var log = document.getElementById('log');
            function note(text) { log.textContent += text + ' '; }
            document.getElementById('outside').addEventListener('click', function () { note('outside'); });
            document.getElementById('inside').addEventListener('click', function () { note('inside'); });
            var d = document.getElementById('d');
            d.addEventListener('click', function (e) { if (e.target === d) { note('backdrop'); } });
            d.addEventListener('cancel', function () { note('cancel'); });
            d.addEventListener('close', function () { note('close'); });
            document.getElementById('any').addEventListener('close', function () { note('any-close'); });
            document.getElementById('openany').addEventListener('click', function () { document.getElementById('any').showModal(); });
            d.showModal();
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync("#outside");
        await session.ClickAsync("#inside");
        await session.PressKeyAsync("Escape");
        await session.AdvanceAsync();
        await session.ClickAsync("#outside");
        await session.ClickAsync("#openany");
        await session.ClickAsync("#outside");
        await session.AdvanceAsync();

        (await session.QueryAsync("#log")).Single().Text.Trim().Should().Be("backdrop inside cancel close outside any-close");
        (await session.QueryAsync("dialog[open]")).Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#inert-subtrees", "6.3")]
    public async Task Tab_moves_focus_only_inside_a_modal_dialog()
    {
        using var files = new Pages();
        var url = files.Write("dialog-tab.html", """
            <button id=before>before</button>
            <dialog id=d><button id=one>one</button><button id=two>two</button></dialog>
            <button id=after>after</button><p id=focus></p>
            <script>
            document.getElementById('d').showModal();
            document.addEventListener('keyup', function () {
              document.getElementById('focus').textContent = document.activeElement.id;
            });
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        List<string> focused = [];
        for (var i = 0; i < 3; i++)
        {
            await session.PressKeyAsync("Tab");
            focused.Add((await session.QueryAsync("#focus")).Single().Text);
        }

        focused.Should().Equal("two", "one", "two");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interactive-elements.html#dialog-light-dismiss", "4.11.4")]
    public async Task A_dialog_opened_by_its_open_attribute_takes_Escape_and_light_dismiss()
    {
        using var files = new Pages();
        var url = files.Write("dialog-open.html", """
            <button id=outside>outside</button>
            <dialog id=any open closedby=any>any</dialog>
            <dialog id=esc open closedby=closerequest>esc</dialog>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.PressKeyAsync("Escape");
        await session.AdvanceAsync();
        var afterEscape = (await session.QueryAsync("dialog[open]")).Select(static e => e.Text.Trim()).ToList();
        await session.ClickAsync("#outside");
        await session.AdvanceAsync();

        afterEscape.Should().Equal("any");
        (await session.QueryAsync("dialog[open]")).Should().BeEmpty();
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-page-session-" + Guid.NewGuid());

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
