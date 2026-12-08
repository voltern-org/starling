// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

[TestClass]
public sealed class PageSessionKeyboardTests
{
    // Logs each listed event type as type:detail@target into #log, where detail is chosen per test.
    private static string LogScript(string types, string detail) => $$"""
        <p id=log></p>
        <script>
        var log = [];
        '{{types}}'.split(' ').forEach(function (type) {
          document.addEventListener(type, function (e) {
            log.push(type + ':' + ({{detail}}) + '@' + (e.target.id || e.target.localName));
            document.getElementById('log').textContent = log.join(' ');
          }, true);
        });
        </script>
        """;

    private static async Task<string> Log(PageSession session) => (await session.QueryAsync("#log")).Single().Text;

    private static async Task<string> Value(PageSession session, string selector)
        => (await session.QueryAsync(selector)).Single().Value ?? "";

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#dom-keyboardevent-code")]
    [Spec("ui-events", "https://w3c.github.io/uievents/#legacy-key-attributes")]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-keypress")]
    public async Task Key_events_carry_code_legacy_codes_location_and_view()
    {
        using var files = new Pages();
        var url = files.Write("keys.html", "<input id=q>" + LogScript("keydown keypress keyup",
            "[e.key, e.code, e.keyCode, e.which, e.charCode, e.location, e.repeat, e.view === window, e.shiftKey].join(',')"));
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#q");

        await session.TypeTextAsync("aA1;");
        await session.PressKeyAsync("Enter");
        await session.PressKeyAsync("ArrowLeft");
        await session.PressKeyAsync("Shift", shift: true);

        (await Log(session)).Should().Be(string.Join(' ',
            "keydown:a,KeyA,65,65,0,0,false,true,false@q keypress:a,KeyA,97,97,97,0,false,true,false@q keyup:a,KeyA,65,65,0,0,false,true,false@q",
            "keydown:A,KeyA,65,65,0,0,false,true,true@q keypress:A,KeyA,65,65,65,0,false,true,true@q keyup:A,KeyA,65,65,0,0,false,true,true@q",
            "keydown:1,Digit1,49,49,0,0,false,true,false@q keypress:1,Digit1,49,49,49,0,false,true,false@q keyup:1,Digit1,49,49,0,0,false,true,false@q",
            "keydown:;,Semicolon,186,186,0,0,false,true,false@q keypress:;,Semicolon,59,59,59,0,false,true,false@q keyup:;,Semicolon,186,186,0,0,false,true,false@q",
            "keydown:Enter,Enter,13,13,0,0,false,true,false@q keypress:Enter,Enter,13,13,13,0,false,true,false@q keyup:Enter,Enter,13,13,0,0,false,true,false@q",
            "keydown:ArrowLeft,ArrowLeft,37,37,0,0,false,true,false@q keyup:ArrowLeft,ArrowLeft,37,37,0,0,false,true,false@q",
            "keydown:Shift,ShiftLeft,16,16,0,1,false,true,true@q keyup:Shift,ShiftLeft,16,16,0,1,false,true,true@q"));
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-keydown")]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-focus")]
    [Spec("input-events", "https://w3c.github.io/input-events/#event-type-input")]
    public async Task User_agent_key_input_and_focus_events_are_composed()
    {
        using var files = new Pages();
        var url = files.Write("composed.html", "<input id=a><input id=b>"
            + LogScript("keydown keypress beforeinput input keyup focus blur focusin focusout", "e.composed"));
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#a");

        await session.TypeTextAsync("x");
        await session.FocusAsync("#b");

        (await Log(session)).Should().Be(
            "focus:true@a focusin:true@a keydown:true@a keypress:true@a beforeinput:true@a input:true@a keyup:true@a "
            + "blur:true@a focusout:true@a focus:true@b focusin:true@b");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#event-input-change", "4.10.5.5")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#focus-update-steps", "6.6.4")]
    public async Task A_text_control_fires_change_before_blur_only_when_its_value_changed()
    {
        using var files = new Pages();
        var url = files.Write("change.html", "<input id=a value=v><textarea id=t></textarea><input id=b>"
            + LogScript("change blur", "e.bubbles + '/' + e.composed + '/' + e.isTrusted"));
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.FocusAsync("#a");
        await session.TypeTextAsync("x");
        await session.PressKeyAsync("Backspace");
        await session.FocusAsync("#t");
        await session.TypeTextAsync("y");
        await session.FocusAsync("#b");
        await session.FocusAsync("#t");
        await session.FocusAsync("#b");

        (await Log(session)).Should().Be(
            "blur:false/true/true@a change:true/false/true@t blur:false/true/true@t blur:false/true/true@b blur:false/true/true@t");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#event-input-change", "4.10.5.5")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#implicit-submission", "4.10.21.2")]
    public async Task Enter_in_an_input_commits_change_once_and_submits_through_the_default_button()
    {
        using var files = new Pages();
        var url = files.Write("enter.html", """
            <form id=f><input id=q><button id=go>Go</button></form><input id=other>
            <script>
            document.getElementById('f').addEventListener('submit', function (e) { e.preventDefault(); });
            </script>
            """ + LogScript("change click submit", "e.isTrusted"));
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#q");

        await session.TypeTextAsync("hi");
        await session.PressKeyAsync("Enter");
        await session.FocusAsync("#other");

        (await Log(session)).Should().Be("change:true@q click:true@go submit:true@f");
        (await Value(session, "#q")).Should().Be("hi");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#implicit-submission", "4.10.21.2")]
    public async Task Implicit_submission_follows_the_default_button_and_the_single_field_rule()
    {
        using var files = new Pages();
        var url = files.Write("implicit.html", """
            <form id=one><input id=only></form>
            <form id=two><input id=first><input id=second type=email></form>
            <form id=disabled><input id=d><button disabled>Go</button></form>
            <form id=cancelled><input id=c><input type=submit id=cs></form>
            <script>
            document.getElementById('cs').addEventListener('click', function (e) { e.preventDefault(); });
            document.addEventListener('submit', function (e) { e.preventDefault(); });
            </script>
            """ + LogScript("submit", "e.submitter ? e.submitter.id : 'none'"));
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        foreach (var field in new[] { "#only", "#first", "#d", "#c" })
        {
            await session.FocusAsync(field);
            await session.PressKeyAsync("Enter");
        }

        (await Log(session)).Should().Be("submit:none@one");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#implicit-submission", "4.10.21.2")]
    public async Task Enter_in_a_form_field_navigates_to_the_form_action()
    {
        using var files = new Pages();
        files.Write("done.html", "<title>done</title>");
        var url = files.Write("search.html", "<form action=done.html><input id=q name=q></form>");
        using var server = await SnapshotHttpServer.StartAsync(files.Directory);
        var page = $"http://127.0.0.1:{server.Port}/search.html";
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        await session.FocusAsync("#q");
        await session.TypeTextAsync("z");

        var state = await session.PressKeyAsync("Enter");

        state.Url.Should().Be($"http://127.0.0.1:{server.Port}/done.html?q=z");
        state.Title.Should().Be("done");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#activation", "6.4")]
    public async Task Enter_and_space_activate_focused_buttons_links_checkboxes_and_summaries()
    {
        using var files = new Pages();
        var url = files.Write("activate.html", """
            <button id=enter>e</button><button id=space>s</button><button id=blocked>b</button>
            <input type=checkbox id=box><details id=det><summary id=sum>more</summary>x</details>
            <a id=link href="#jumped">link</a>
            <script>
            document.getElementById('blocked').addEventListener('keydown', function (e) { e.preventDefault(); });
            </script>
            """ + LogScript("click", "e.isTrusted"));
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.FocusAsync("#enter");
        await session.PressKeyAsync("Enter");
        await session.FocusAsync("#space");
        await session.PressKeyAsync(" ");
        await session.FocusAsync("#blocked");
        await session.PressKeyAsync(" ");
        await session.PressKeyAsync("Enter");
        await session.FocusAsync("#box");
        await session.PressKeyAsync(" ");
        await session.PressKeyAsync("Enter");
        await session.FocusAsync("#sum");
        await session.PressKeyAsync("Enter");
        await session.FocusAsync("#link");
        var state = await session.PressKeyAsync("Enter");

        (await Log(session)).Should().Be("click:true@enter click:true@space click:true@box click:true@sum click:true@link");
        (await session.QueryAsync("#box:checked")).Should().HaveCount(1);
        (await session.QueryAsync("#det[open]")).Should().HaveCount(1);
        state.Url.Should().EndWith("#jumped");
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-keypress")]
    public async Task Cancelling_keypress_blocks_the_character_and_the_enter_action()
    {
        using var files = new Pages();
        var url = files.Write("keypress.html", """
            <input id=q><button id=go>go</button>
            <script>
            document.addEventListener('keypress', function (e) { if (e.key !== 'b') e.preventDefault(); });
            </script>
            """ + LogScript("beforeinput click", "e.inputType || e.type"));
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#q");

        await session.TypeTextAsync("abc");
        await session.FocusAsync("#go");
        await session.PressKeyAsync("Enter");

        (await Value(session, "#q")).Should().Be("b");
        (await Log(session)).Should().Be("beforeinput:insertText@q");
    }

    [SpecFact]
    [Spec("input-events", "https://w3c.github.io/input-events/#interface-InputEvent-Attributes")]
    public async Task Editing_keys_report_input_type_and_data_and_skip_input_when_nothing_changes()
    {
        using var files = new Pages();
        var url = files.Write("types.html", "<textarea id=t></textarea>"
            + LogScript("beforeinput input", "e.inputType + '/' + e.data"));
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#t");

        await session.PressKeyAsync("Backspace");
        await session.TypeTextAsync("ab");
        await session.PressKeyAsync("Enter");
        await session.PressKeyAsync("Backspace");
        await session.PressKeyAsync("ArrowLeft");
        await session.PressKeyAsync("Delete");
        await session.PressKeyAsync("Delete");

        (await Log(session)).Should().Be(
            "beforeinput:deleteContentBackward/null@t "
            + "beforeinput:insertText/a@t input:insertText/a@t beforeinput:insertText/b@t input:insertText/b@t "
            + "beforeinput:insertLineBreak/null@t input:insertLineBreak/null@t "
            + "beforeinput:deleteContentBackward/null@t input:deleteContentBackward/null@t "
            + "beforeinput:deleteContentForward/null@t input:deleteContentForward/null@t "
            + "beforeinput:deleteContentForward/null@t");
        (await Value(session, "#t")).Should().Be("a");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#attr-fe-maxlength", "4.10.18.3")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#attr-input-readonly", "4.10.5.3.3")]
    public async Task Typing_respects_maxlength_and_readonly_but_still_sends_key_events()
    {
        using var files = new Pages();
        var url = files.Write("limits.html", "<input id=m maxlength=3><input id=r readonly value=ro>"
            + LogScript("keydown input", "e.key || e.data"));
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.FocusAsync("#m");
        await session.TypeTextAsync("ab\U0001F600c");
        await session.FocusAsync("#r");
        await session.TypeTextAsync("z");
        await session.PressKeyAsync("Backspace");

        (await Value(session, "#m")).Should().Be("abc");
        (await Value(session, "#r")).Should().Be("ro");
        (await Log(session)).Should().Be(
            "keydown:a@m input:a@m keydown:b@m input:b@m keydown:\U0001F600@m keydown:c@m input:c@m keydown:z@r keydown:Backspace@r");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#textFieldSelection", "4.10.20")]
    public async Task Arrow_home_end_and_select_all_move_the_caret_and_selection()
    {
        using var files = new Pages();
        var url = files.Write("caret.html", """
            <input id=q value=""><input id=e type=email value="a@b.c"><p id=sel></p>
            <script>
            var q = document.getElementById('q');
            document.addEventListener('keyup', function () {
              document.getElementById('sel').textContent += q.selectionStart + '-' + q.selectionEnd + ':' + q.selectionDirection + ' ';
            });
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#q");
        await session.TypeTextAsync("abcd");
        (await session.QueryAsync("#sel")).Single().Text.Should().Be("1-1:none 2-2:none 3-3:none 4-4:none ");

        await session.PressKeyAsync("ArrowLeft");
        await session.PressKeyAsync("ArrowLeft", shift: true);
        await session.PressKeyAsync("Home", shift: true);
        await session.PressKeyAsync("ArrowRight");
        await session.PressKeyAsync("Home");
        await session.PressKeyAsync("End", shift: true);
        await session.PressKeyAsync("ArrowLeft");
        await session.PressKeyAsync("End");
        await session.PressKeyAsync("a", ctrl: true);
        await session.TypeTextAsync("Z");

        (await session.QueryAsync("#sel")).Single().Text.Should().Be(
            "1-1:none 2-2:none 3-3:none 4-4:none 3-3:none 2-3:backward 0-3:backward 3-3:none 0-0:none 0-4:forward "
            + "0-0:none 4-4:none 0-4:none 1-1:none ");
        (await Value(session, "#q")).Should().Be("Z");

        await session.FocusAsync("#e");
        await session.PressKeyAsync("a", meta: true);
        await session.TypeTextAsync("x");
        (await Value(session, "#e")).Should().Be("x");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#sequential-focus-navigation", "6.6.3")]
    public async Task Tab_selects_text_fields_and_enters_a_radio_group_once()
    {
        using var files = new Pages();
        var url = files.Write("radios.html", """
            <input id=q value=hello>
            <input type=radio name=g id=r1><input type=radio name=g id=r2 checked><input type=radio name=g id=r3>
            <input type=radio name=h id=h1><input type=radio name=h id=h2>
            <button id=end>end</button><textarea id=t>abc</textarea><p id=out></p>
            <script>
            var q = document.getElementById('q');
            document.addEventListener('keyup', function () {
              var a = document.activeElement;
              document.getElementById('out').textContent += a.id
                + (a.localName === 'textarea' || a.type === 'text' ? ':' + a.selectionStart + '-' + a.selectionEnd : '') + ' ';
            });
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        for (var i = 0; i < 6; i++)
        {
            await session.PressKeyAsync("Tab");
        }

        await session.PressKeyAsync("Tab", shift: true);
        await session.PressKeyAsync("Tab", shift: true);
        await session.PressKeyAsync("Tab", shift: true);

        (await session.QueryAsync("#out")).Single().Text.Should().Be("q:0-5 r2 h1 end t:3-3 q:0-5 t:3-3 end h2 ");
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#events-keyboard-event-order")]
    public async Task A_keydown_handler_that_moves_focus_redirects_the_character()
    {
        using var files = new Pages();
        var url = files.Write("redirect.html", """
            <input id=a><input id=b>
            <script>
            document.getElementById('a').addEventListener('keydown', function () { document.getElementById('b').focus(); });
            </script>
            """ + LogScript("keydown keypress input keyup", "e.type"));
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#a");

        await session.TypeTextAsync("x");

        (await Value(session, "#a")).Should().BeEmpty();
        (await Value(session, "#b")).Should().Be("x");
        (await Log(session)).Should().Be("keydown:keydown@a keypress:keypress@b input:input@b keyup:keyup@b");
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#events-keyboard-event-order")]
    public async Task Typing_into_a_field_that_keydown_focuses_does_not_throw()
    {
        using var files = new Pages();
        var url = files.Write("shortcut-focus.html", """
            <input id=search>
            <script>
            document.addEventListener('keydown', function () { document.getElementById('search').focus(); });
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.TypeTextAsync("k");

        (await Value(session, "#search")).Should().Be("k");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#clean-up-after-running-a-callback")]
    [Spec("ui-events", "https://w3c.github.io/uievents/#events-keyboard-event-order")]
    public async Task Microtasks_a_key_listener_queues_run_before_the_next_event_of_the_press()
    {
        using var files = new Pages();
        var url = files.Write("microtasks.html", """
            <input id=a><input id=b><p id=log></p>
            <script>
            var a = document.getElementById('a');
            var log = [];
            function show() { document.getElementById('log').textContent = log.join(' '); }
            a.addEventListener('keydown', function (e) { if (e.key === 'Tab') { log.length = 0; } });
            ['keydown', 'keypress', 'beforeinput', 'input', 'change', 'blur', 'focusout', 'keyup'].forEach(function (type) {
              a.addEventListener(type, function () {
                log.push(type);
                show();
                Promise.resolve().then(function () { log.push(type + '-micro'); show(); });
              });
            });
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#a");

        await session.TypeTextAsync("x");

        (await Log(session)).Should().Be(
            "keydown keydown-micro keypress keypress-micro beforeinput beforeinput-micro input input-micro keyup keyup-micro");

        await session.PressKeyAsync("Tab");

        (await Log(session)).Should().Be("keydown keydown-micro change change-micro blur blur-micro focusout focusout-micro");
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-keyboard-" + Guid.NewGuid());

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
