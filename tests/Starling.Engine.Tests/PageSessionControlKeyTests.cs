// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Vertical and word caret keys in text controls, and the arrow keys of radio groups, range, number and
/// select controls.</summary>
[TestClass]
public sealed class PageSessionControlKeyTests
{
    // F2 appends the focused control's caret (or value) to #log. Input, change and beforeinput are logged too.
    private const string Log = """
        <p id=log></p>
        <script>
        var log = [];
        function show() { document.getElementById('log').textContent = log.join(' '); }
        document.addEventListener('keydown', function (e) {
          if (e.key !== 'F2') { return; }
          var f = document.activeElement;
          log.push(f.id + '=' + ('selectionStart' in f && f.selectionStart !== null && f.type !== 'number'
            ? f.selectionStart + (f.selectionEnd !== f.selectionStart ? '-' + f.selectionEnd : '') : f.value));
          show();
        });
        ['input', 'change', 'beforeinput'].forEach(function (type) {
          document.addEventListener(type, function (e) {
            log.push(type + (e.inputType ? ':' + e.inputType : '') + '@' + e.target.id);
            show();
          }, true);
        });
        </script>
        """;

    private static async Task<string> Text(PageSession session) => (await session.QueryAsync("#log")).Single().Text;

    private static async Task<PageSession> Open(Pages files, string body, string focus)
    {
        var session = new PageSession();
        (await session.NavigateLoadedAsync(files.Write("keys.html", body + Log))).IsOk.Should().BeTrue();
        await session.FocusAsync(focus);
        return session;
    }

    private static async Task Press(PageSession session, params string[] keys)
    {
        foreach (var key in keys)
        {
            await session.PressKeyAsync(key);
        }
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#events-keyboardevents")]
    public async Task Up_and_down_move_a_textarea_caret_by_line_and_keep_its_column()
    {
        using var files = new Pages();
        await using var session = await Open(files, "<textarea id=f rows=6>abcdef\nab\nabcdef</textarea>", "#f");
        await Press(session, "Home");
        await session.PressKeyAsync("ArrowUp");
        await session.PressKeyAsync("ArrowUp");
        await Press(session, "ArrowRight", "ArrowRight", "ArrowRight", "ArrowRight", "ArrowRight");

        await Press(session, "F2", "ArrowDown", "F2", "ArrowDown", "F2", "ArrowUp", "F2", "ArrowUp", "F2", "ArrowUp", "F2");

        (await Text(session)).Should().Be("f=5 f=9 f=15 f=9 f=5 f=0");
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#events-keyboardevents")]
    public async Task Page_up_and_page_down_move_a_textarea_caret_by_its_visible_height()
    {
        using var files = new Pages();
        await using var session = await Open(files, "<textarea id=f>a\nb\nc</textarea>", "#f");
        await session.PressKeyAsync("ArrowLeft");

        await Press(session, "PageUp", "F2");
        await session.PressKeyAsync("PageDown", shift: true);
        await session.PressKeyAsync("F2");

        // Two rows: a page is two lines, so PageUp goes from the third line to the first and back.
        (await Text(session)).Should().Be("f=0 f=0-4");
    }

    [SpecFact]
    [Spec("ui-events", "https://w3c.github.io/uievents/#events-keyboardevents")]
    public async Task Up_and_down_move_a_single_line_input_caret_to_its_ends()
    {
        using var files = new Pages();
        await using var session = await Open(files, "<input id=f value='hello world'>", "#f");

        await Press(session, "ArrowLeft", "ArrowUp", "F2", "ArrowDown", "F2");

        (await Text(session)).Should().Be("f=0 f=11");
    }

    [SpecFact]
    [Spec("uax29", "https://www.unicode.org/reports/tr29/#Word_Boundaries", "4.1")]
    public async Task Control_and_alt_arrows_move_by_word()
    {
        using var files = new Pages();
        await using var session = await Open(files, "<input id=f value=\"one two, three\">", "#f");
        await session.PressKeyAsync("Home");

        await session.PressKeyAsync("ArrowRight", ctrl: true);
        await session.PressKeyAsync("F2");
        await session.PressKeyAsync("ArrowRight", ctrl: true);
        await session.PressKeyAsync("F2");
        await session.PressKeyAsync("Home");
        await session.PressKeyAsync("ArrowRight", alt: true);
        await session.PressKeyAsync("F2");
        await session.PressKeyAsync("ArrowRight", alt: true);
        await session.PressKeyAsync("F2");
        await session.PressKeyAsync("End");
        await session.PressKeyAsync("ArrowLeft", ctrl: true);
        await session.PressKeyAsync("F2");
        await session.PressKeyAsync("ArrowLeft", shift: true, alt: true);
        await session.PressKeyAsync("F2");

        (await Text(session)).Should().Be("f=4 f=7 f=3 f=7 f=9 f=4-9");
    }

    [SpecFact]
    [Spec("input-events", "https://w3c.github.io/input-events/#interface-InputEvent-Attributes")]
    public async Task Control_and_alt_backspace_and_delete_remove_a_word()
    {
        using var files = new Pages();
        await using var session = await Open(files, "<input id=f value=\"one two three\">", "#f");

        await session.PressKeyAsync("Backspace", ctrl: true);
        await session.PressKeyAsync("Home");
        await session.PressKeyAsync("Delete", ctrl: true);
        await session.PressKeyAsync("Delete", alt: true);

        (await Text(session)).Should().Be(string.Join(' ',
            "beforeinput:deleteWordBackward@f input:deleteWordBackward@f",
            "beforeinput:deleteWordForward@f input:deleteWordForward@f",
            "beforeinput:deleteWordForward@f input:deleteWordForward@f"));
        (await session.QueryAsync("#f")).Single().Value.Should().Be(" ");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#radio-button-state-(type=radio)", "4.10.5.1.18")]
    public async Task Arrow_keys_check_the_next_enabled_radio_and_wrap()
    {
        using var files = new Pages();
        await using var session = await Open(files, """
            <input type=radio name=g id=a checked><input type=radio name=g id=b disabled><input type=radio name=g id=c>
            <input type=radio name=other id=x>
            """, "#a");

        await Press(session, "ArrowDown", "F2", "ArrowRight", "F2", "ArrowUp", "F2");

        (await Text(session)).Should().Be("input@c change@c c=on input@a change@a a=on input@c change@c c=on");
        (await session.QueryAsync(":checked")).Select(static e => e.Id).Should().Equal("c");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#range-state-(type=range)", "4.10.5.1.14")]
    public async Task Arrow_page_home_and_end_keys_step_a_range()
    {
        using var files = new Pages();
        await using var session = await Open(files, "<input type=range id=f min=0 max=50 step=5 value=20>", "#f");

        await Press(session, "ArrowRight", "F2", "ArrowDown", "F2", "PageUp", "F2", "End", "F2", "ArrowUp", "Home", "F2");

        (await Text(session)).Should().Be(
            "input@f change@f f=25 input@f change@f f=20 input@f change@f f=25 input@f change@f f=50 input@f change@f f=0");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#number-state-(type=number)", "4.10.5.1.13")]
    public async Task Up_and_down_step_a_number_input_within_its_limits()
    {
        using var files = new Pages();
        await using var session = await Open(files, """
            <input type=number id=f min=1 max=2.5 step=0.5 value=2><input type=number id=g step=any>
            """, "#f");

        await Press(session, "ArrowUp", "F2", "ArrowUp", "F2", "ArrowDown", "ArrowDown", "ArrowDown", "ArrowDown", "F2");
        await session.FocusAsync("#g");
        await Press(session, "ArrowUp", "F2");

        (await Text(session)).Should().Be(string.Join(' ',
            "input@f change@f f=2.5 f=2.5",
            "input@f change@f input@f change@f input@f change@f f=1",
            "input@g change@g g=1"));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#date-state-(type=date)", "4.10.5.1.7")]
    public async Task Up_steps_a_date_input_by_a_day()
    {
        using var files = new Pages();
        await using var session = await Open(files, "<input type=date id=f value=2024-02-28>", "#f");

        await Press(session, "ArrowUp", "ArrowUp", "F2");

        (await Text(session)).Should().Be("input@f change@f input@f change@f f=2024-03-01");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task Arrow_keys_choose_the_next_enabled_option_of_a_select()
    {
        using var files = new Pages();
        await using var session = await Open(files, """
            <select id=f><option>a<option disabled>b<option>c</select>
            """, "#f");

        await Press(session, "ArrowDown", "F2", "ArrowDown", "F2", "Home", "F2");

        (await Text(session)).Should().Be("input@f change@f f=c f=c input@f change@f f=a");
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-control-keys-" + Guid.NewGuid());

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
