// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Host input into <c>contenteditable</c> editing hosts through <see cref="PageSession"/>.</summary>
[TestClass]
public sealed class ContentEditableSessionTests
{
    // Logs each event as type:inputType/key:data and the selection after each keyup and click.
    private const string Log = """
        <p id=log></p><p id=sel></p>
        <script>
        var log = [];
        function where(node, offset) {
          return node ? (node.nodeType === 3 ? JSON.stringify(node.data) : node.localName) + ':' + offset : 'none';
        }
        function record(e) {
          var s = getSelection();
          document.getElementById('sel').textContent = where(s.anchorNode, s.anchorOffset) + ' ' + where(s.focusNode, s.focusOffset);
        }
        ['keydown', 'keyup', 'beforeinput', 'input', 'compositionstart', 'compositionupdate', 'compositionend'].forEach(function (type) {
          document.addEventListener(type, function (e) {
            var detail = e.inputType !== undefined ? e.inputType + ':' + e.data : (e.key !== undefined ? e.key : e.data);
            log.push(type + ':' + detail);
            document.getElementById('log').textContent = log.join(' ');
          });
        });
        document.addEventListener('keyup', record);
        document.addEventListener('click', record);
        </script>
        """;

    [SpecFact]
    [Spec("input-events", "https://w3c.github.io/input-events/#event-type-beforeinput", "4.1")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#contenteditable", "6.8.1")]
    public async Task Typed_text_goes_into_the_focused_editing_host()
    {
        using var files = new Pages();
        var url = files.Write("type.html", "<div id=host contenteditable>ab</div>" + Log);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ClickAsync("#host");
        await session.PressKeyAsync("End");

        await session.TypeTextAsync("c");

        (await session.QueryAsync("#host")).Single().Html.Should().Be("<div id=\"host\" contenteditable=\"\">abc</div>");
        (await session.QueryAsync("#log")).Single().Text.Should().EndWith(
            "keydown:c beforeinput:insertText:c input:insertText:c keyup:c");
        (await session.QueryAsync("#sel")).Single().Text.Should().Be("\"abc\":3 \"abc\":3");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#focusable-area", "6.6.2")]
    public async Task Tab_focuses_an_editing_host_and_puts_the_caret_at_its_start()
    {
        using var files = new Pages();
        var url = files.Write("tab.html", "<input id=first><div id=host contenteditable>xy</div>" + Log);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#first");

        await session.PressKeyAsync("Tab");
        await session.TypeTextAsync("a");

        (await session.QueryAsync("#host")).Single().Text.Should().Be("axy");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#contenteditable", "6.8.1")]
    public async Task A_click_puts_the_caret_at_the_clicked_character()
    {
        using var files = new Pages();
        var url = files.Write("click.html",
            "<div id=host contenteditable style='position: absolute; left: 0; top: 0; font: 20px monospace; width: 400px'>abcdefgh</div>" + Log);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync(37, 10);
        await session.TypeTextAsync("|");

        (await session.QueryAsync("#host")).Single().Text.Should().Be("abc|defgh");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#contenteditable", "6.8.1")]
    public async Task A_click_aimed_by_selector_puts_the_caret_under_its_point()
    {
        using var files = new Pages();
        var url = files.Write("selector.html", "<span id=host contenteditable style='font: 20px monospace'>abcdef</span>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync("#host");
        await session.TypeTextAsync("|");

        (await session.QueryAsync("#host")).Single().Text.Should().Be("abc|def", "the press lands at the element's centre");
    }

    [SpecFact]
    [Spec("input-events", "https://w3c.github.io/input-events/#interface-InputEvent-Attributes", "3.1")]
    public async Task Keys_split_blocks_insert_breaks_and_delete()
    {
        var html = await Edit("<div id=host contenteditable>abcd</div>", async session =>
        {
            await session.ClickAsync("#host");
            await session.PressKeyAsync("End");
            await session.PressKeyAsync("ArrowLeft");
            await session.PressKeyAsync("ArrowLeft");
            await session.PressKeyAsync("Enter");
            await session.TypeTextAsync("x");
            await session.PressKeyAsync("Enter", shift: true);
            await session.TypeTextAsync("y");
        });

        html.Should().Be("<div id=\"host\" contenteditable=\"\"><div>ab</div><div>x<br>ycd</div></div>");
    }

    [SpecFact]
    [Spec("input-events", "https://w3c.github.io/input-events/#interface-InputEvent-Attributes", "3.1")]
    public async Task Backspace_at_a_block_start_merges_it_into_the_previous_block()
    {
        var html = await Edit("<div id=host contenteditable><p>ab</p><p id=second>cd</p></div>", async session =>
        {
            await session.ClickAsync("#host");
            await session.PressKeyAsync("ArrowDown");
            await session.PressKeyAsync("Home");
            await session.PressKeyAsync("Backspace");
            await session.TypeTextAsync("-");
        });

        html.Should().Be("<div id=\"host\" contenteditable=\"\"><p>ab-cd</p></div>");
    }

    [SpecFact]
    [Spec("input-events", "https://w3c.github.io/input-events/#interface-InputEvent-Attributes", "3.1")]
    public async Task Shift_arrows_select_and_typing_replaces_the_selection()
    {
        var html = await Edit("<div id=host contenteditable>one two</div>", async session =>
        {
            await session.ClickAsync("#host");
            await session.PressKeyAsync("Home");
            await session.PressKeyAsync("ArrowRight", shift: true, ctrl: true);
            await session.TypeTextAsync("1");
            await session.PressKeyAsync("End");
            await session.PressKeyAsync("ArrowLeft", shift: true);
            await session.PressKeyAsync("ArrowLeft", shift: true);
            await session.PressKeyAsync("Backspace");
        });

        html.Should().Be("<div id=\"host\" contenteditable=\"\">1 t</div>");
    }

    [SpecFact]
    [Spec("input-events", "https://w3c.github.io/input-events/#event-type-beforeinput", "4.1")]
    public async Task A_cancelled_beforeinput_leaves_the_dom_to_the_page()
    {
        const string script = """
            <script>
            var host = document.getElementById('host');
            var ranges = [];
            host.addEventListener('beforeinput', function (e) {
              e.preventDefault();
              var r = e.getTargetRanges()[0];
              ranges.push(e.inputType + ':' + r.startOffset + '-' + r.endOffset + ':' + e.isTrusted + ':' + e.composed);
              host.dataset.ranges = ranges.join(' ');
              if (e.inputType === 'insertText') {
                host.firstChild.insertData(r.startOffset, e.data.toUpperCase());
                getSelection().collapse(host.firstChild, r.startOffset + 1);
              }
            });
            </script>
            """;
        var html = await Edit("<div id=host contenteditable>ab</div>" + script, async session =>
        {
            await session.ClickAsync("#host");
            await session.PressKeyAsync("End");
            await session.TypeTextAsync("c");
            await session.PressKeyAsync("Backspace");
        });

        html.Should().Be("<div id=\"host\" contenteditable=\"\" data-ranges=\"insertText:2-2:true:true deleteContentBackward:2-3:true:true\">abC</div>");
    }

    [SpecFact]
    [Spec("dom", "https://dom.spec.whatwg.org/#mutation-observers", "4.3")]
    public async Task Mutation_observers_see_typing_before_the_input_event()
    {
        const string script = """
            <script>
            var host = document.getElementById('host');
            var seen = [];
            new MutationObserver(function (records) {
              records.forEach(function (r) { seen.push(r.type); });
            }).observe(host, { characterData: true, childList: true, subtree: true });
            host.addEventListener('input', function () {
              Promise.resolve().then(function () { host.dataset.seen = seen.join(','); });
            });
            </script>
            """;
        var html = await Edit("<div id=host contenteditable>a</div>" + script, async session =>
        {
            await session.ClickAsync("#host");
            await session.PressKeyAsync("End");
            await session.TypeTextAsync("b");
        });

        html.Should().Be("<div id=\"host\" contenteditable=\"\" data-seen=\"characterData\">ab</div>");
    }

    [SpecFact]
    [Spec("execcommand", "https://w3c.github.io/editing/docs/execCommand/#the-undo-command", "9")]
    public async Task Undo_and_redo_keys_restore_typed_text()
    {
        var html = await Edit("<div id=host contenteditable>a</div>", async session =>
        {
            await session.ClickAsync("#host");
            await session.PressKeyAsync("End");
            await session.TypeTextAsync("bc");
            await session.PressKeyAsync("Enter");
            await session.TypeTextAsync("d");
            await session.PressKeyAsync("z", ctrl: true);
            await session.PressKeyAsync("z", ctrl: true);
            await session.PressKeyAsync("z", ctrl: true);
            await session.PressKeyAsync("z", shift: true, ctrl: true);
        });

        html.Should().Be("<div id=\"host\" contenteditable=\"\">abc</div>");
    }

    [SpecFact]
    [Spec("execcommand", "https://w3c.github.io/editing/docs/execCommand/#the-selectall-command", "10")]
    public async Task Select_all_then_typing_replaces_the_host_contents()
    {
        var html = await Edit("<div id=host contenteditable><p>one</p><p>two</p></div><p>outside</p>", async session =>
        {
            await session.ClickAsync("#host");
            await session.PressKeyAsync("a", ctrl: true);
            await session.TypeTextAsync("z");
        });

        html.Should().Be("<div id=\"host\" contenteditable=\"\"><p>z</p></div>");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#attr-contenteditable-plaintext-only", "6.8.1")]
    public async Task Enter_in_a_plaintext_only_host_inserts_a_newline_that_renders()
    {
        using var files = new Pages();
        var url = files.Write("plain.html", "<div id=host contenteditable=plaintext-only style='font: 20px monospace'>ab</div>"
            + "<p id=h></p><script>document.addEventListener('keyup', function () { document.getElementById('h').textContent += document.getElementById('host').getBoundingClientRect().height + ' '; });</script>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ClickAsync("#host");
        await session.PressKeyAsync("End");

        await session.PressKeyAsync("Enter");
        await session.TypeTextAsync("c");

        (await session.QueryAsync("#host")).Single().Html.Should().Be("<div id=\"host\" contenteditable=\"plaintext-only\" style=\"font: 20px monospace\">ab\nc</div>");
        (await session.GetComputedStyleAsync("#host", Starling.Css.Properties.PropertyId.WhiteSpace)).Should().Be("pre-wrap");
        var heights = (await session.QueryAsync("#h")).Single().Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(double.Parse).ToList();
        heights[^1].Should().BeGreaterThan(1.5 * heights[0]);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#contenteditable", "6.8.1")]
    public async Task Spaces_typed_in_a_row_stay_visible()
    {
        var html = await Edit("<div id=host contenteditable>a</div>", async session =>
        {
            await session.ClickAsync("#host");
            await session.PressKeyAsync("End");
            await session.TypeTextAsync("  b ");
        });

        html.Should().Be("<div id=\"host\" contenteditable=\"\">a&nbsp; b&nbsp;</div>");
    }

    [SpecFact]
    [Spec("selection-api", "https://w3c.github.io/selection-api/#dom-selection-modify", "3")]
    public async Task Arrow_down_moves_to_the_next_rendered_line()
    {
        var html = await Edit(
            "<div id=host contenteditable style='font: 20px monospace; width: 100px'>aaaa bbbb cccc</div>", async session =>
            {
                await session.ClickAsync("#host");
                await session.PressKeyAsync("Home", ctrl: true);
                await session.PressKeyAsync("ArrowDown");
                await session.TypeTextAsync("|");
            });

        html.Should().Contain(">aaaa |bbbb cccc<");
    }

    [SpecFact]
    [Spec("selection-api", "https://w3c.github.io/selection-api/#dom-selection-modify", "3")]
    [DataRow("End,End", ">aaaa |bbbb cccc<")]
    [DataRow("End,Home", ">|aaaa bbbb cccc<")]
    [DataRow("End,ArrowUp,ArrowDown,End", ">aaaa bbbb |cccc<")]
    public async Task A_line_end_at_a_soft_wrap_stays_on_its_line(string keys, string expected)
    {
        var html = await Edit(
            "<div id=host contenteditable style='font: 20px monospace; width: 100px'>aaaa bbbb cccc</div>", async session =>
            {
                await session.ClickAsync("#host");
                await session.PressKeyAsync("Home", ctrl: true);
                if (keys.EndsWith("ArrowDown,End", StringComparison.Ordinal))
                {
                    await session.PressKeyAsync("ArrowDown");
                }

                foreach (var key in keys.Split(','))
                {
                    await session.PressKeyAsync(key);
                }

                await session.TypeTextAsync("|");
            });

        html.Should().Contain(expected);
    }

    [SpecFact]
    [Spec("input-events", "https://w3c.github.io/input-events/#interface-InputEvent-Attributes", "3.1")]
    public async Task Backspace_removes_a_whole_grapheme_cluster()
    {
        var html = await Edit("<div id=host contenteditable>a\U0001F469‍\U0001F4BBé</div>", async session =>
        {
            await session.ClickAsync("#host");
            await session.PressKeyAsync("End");
            await session.PressKeyAsync("Backspace");
            await session.PressKeyAsync("Backspace");
        });

        html.Should().Be("<div id=\"host\" contenteditable=\"\">a</div>");
    }

    [SpecFact]
    [Spec("input-events", "https://w3c.github.io/input-events/#interface-InputEvent-Attributes", "3.1")]
    public async Task Delete_at_a_block_end_pulls_up_the_next_block()
    {
        var html = await Edit("<div id=host contenteditable><p>ab</p><p>cd</p></div>", async session =>
        {
            await session.ClickAsync("#host p");
            await session.PressKeyAsync("End");
            await session.PressKeyAsync("Delete");
        });

        html.Should().Be("<div id=\"host\" contenteditable=\"\"><p>abcd</p></div>");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#designMode", "6.8.2")]
    public async Task Design_mode_takes_typing_anywhere_in_the_document()
    {
        using var files = new Pages();
        var url = files.Write("design.html", "<p id=host>ab</p><script>document.designMode = 'on';</script>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();

        await session.ClickAsync(9, 20);
        await session.PressKeyAsync("End");
        await session.TypeTextAsync("c");

        (await session.QueryAsync("#host")).Single().Text.Should().Be("abc");
    }

    [SpecFact]
    [Spec("execcommand", "https://w3c.github.io/editing/docs/execCommand/#the-bold-command", "7.2")]
    public async Task Bold_at_a_collapsed_caret_formats_the_next_typed_text()
    {
        var html = await Edit("<div id=host contenteditable>a</div>", async session =>
        {
            await session.ClickAsync("#host");
            await session.PressKeyAsync("End");
            await session.PressKeyAsync("b", ctrl: true);
            await session.TypeTextAsync("bc");
            await session.PressKeyAsync("b", meta: true);
            await session.TypeTextAsync("d");
        });

        html.Should().Be("<div id=\"host\" contenteditable=\"\">a<b>bc</b>d</div>");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#contenteditable", "6.8.1")]
    public async Task A_text_input_inside_a_host_keeps_its_own_keys()
    {
        using var files = new Pages();
        var url = files.Write("nested.html", "<div id=host contenteditable>x<input id=field value=ab>y</div>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.FocusAsync("#field");

        await session.PressKeyAsync("Backspace");
        await session.TypeTextAsync("c");

        (await session.QueryAsync("#field")).Single().Value.Should().Be("ac");
        (await session.QueryAsync("#host")).Single().Text.Should().Be("xy");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#contenteditable", "6.8.1")]
    public async Task Typing_with_a_button_focused_leaves_the_host_alone()
    {
        using var files = new Pages();
        var url = files.Write("button.html", "<div id=host contenteditable>ab</div><button id=go>go</button>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await session.ClickAsync("#host");
        await session.FocusAsync("#go");

        var type = () => session.TypeTextAsync("c");

        await type.Should().ThrowAsync<NoTextControlFocusedException>();
        (await session.QueryAsync("#host")).Single().Text.Should().Be("ab");
    }

    [SpecFact]
    [Spec("selection-api", "https://w3c.github.io/selection-api/#dom-selection-modify", "3")]
    public async Task Script_modify_moves_by_rendered_line_and_line_boundary()
    {
        const string script = """
            <script>
            document.addEventListener('keydown', function (e) {
              if (e.key !== 'F2') { return; }
              var s = getSelection();
              s.collapse(document.getElementById('host').firstChild, 1);
              s.modify('move', 'forward', 'line');
              s.modify('extend', 'forward', 'lineboundary');
              document.getElementById('host').dataset.sel = s.anchorOffset + '-' + s.focusOffset;
            });
            </script>
            """;
        var html = await Edit(
            "<div id=host contenteditable style='font: 20px monospace; width: 100px'>aaaa bbbb cccc</div>" + script,
            session => session.PressKeyAsync("F2"));

        html.Should().Contain("data-sel=\"6-10\"");
    }

    private static async Task<string> Edit(string body, Func<PageSession, Task> steps)
    {
        using var files = new Pages();
        var url = files.Write("edit.html", body);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        await steps(session);
        return (await session.QueryAsync("#host")).Single().Html;
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-contenteditable-" + Guid.NewGuid());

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
