// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Copy, cut and paste by keyboard shortcut and <c>execCommand</c>, over the session clipboard.</summary>
[TestClass]
public sealed class ClipboardSessionTests
{
    // #out collects a line per logged event; log() appends one.
    private const string Log = """
        <style>[contenteditable] { min-height: 20px }</style><pre id=out></pre>
        <script>
        function log(line) { document.getElementById('out').textContent += line + '|'; }
        for (const type of ['copy', 'cut', 'paste']) {
          document.addEventListener(type, e => log(type + '@' + e.target.id + ' trusted=' + e.isTrusted
            + (type === 'paste' ? ' text=' + e.clipboardData.getData('text/plain') : '')));
        }
        for (const type of ['beforeinput', 'input']) {
          document.addEventListener(type, e => log(type + ':' + e.inputType + ':' + e.data));
        }
        </script>
        """;

    [SpecFact]
    [Spec("clipboard-apis", "https://w3c.github.io/clipboard-apis/#clipboard-event-copy", "8.1")]
    [Spec("clipboard-apis", "https://w3c.github.io/clipboard-apis/#clipboard-event-paste", "8.3")]
    public async Task Copying_a_document_selection_and_pasting_it_into_an_editing_host_keeps_its_markup()
    {
        await using var session = await Open("""
            <p id=source>plain <b>bold</b> end</p><div id=host contenteditable></div>
            <script>
            var b = document.querySelector('b').firstChild;
            getSelection().setBaseAndExtent(document.getElementById('source').firstChild, 2, b, 4);
            </script>
            """);

        await session.PressKeyAsync("c", ctrl: true);
        await session.ClickAsync("#host");
        await session.PressKeyAsync("v", meta: true);

        session.Clipboard.ReadText().Should().Be("ain bold");
        (await Html(session, "#host")).Should().Be("<div id=\"host\" contenteditable=\"\">ain <b>bold</b></div>");
        (await Out(session)).Should().Be(
            "copy@source trusted=true|paste@host trusted=true text=ain bold|beforeinput:insertFromPaste:null|input:insertFromPaste:null|");
    }

    [SpecFact]
    [Spec("selection-api", "https://w3c.github.io/selection-api/#dom-selection-stringifier", "4")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/dom.html#the-innertext-idl-attribute", "3.2.7")]
    public async Task Selection_text_and_copied_text_are_the_rendered_text_of_the_selection()
    {
        await using var session = await Open("""
            <div id=source>xa   b<span style="display: none">X</span><span style="user-select: none">Y</span><span style="text-transform: uppercase">c</span><br>d</div><p id=end>ef</p>
            <script>
            var source = document.getElementById('source');
            getSelection().setBaseAndExtent(source.firstChild, 1, document.getElementById('end').firstChild, 1);
            log(JSON.stringify(getSelection() + ''));
            </script>
            """);

        await session.PressKeyAsync("c", ctrl: true);

        session.Clipboard.ReadText().Should().Be("a bC\nd\n\ne");
        (await Out(session)).Should().StartWith("\"a bC\\nd\\n\\ne\"|");
    }

    [SpecFact]
    [Spec("input-events-2", "https://w3c.github.io/input-events/#dom-inputevent-datatransfer", "4.1")]
    public async Task Paste_input_events_carry_the_pasted_content_in_dataTransfer_for_an_editing_host_only()
    {
        await using var session = await Open("""
            <div id=host contenteditable></div><input id=field>
            <script>
            var kept;
            document.addEventListener('beforeinput', e => {
              kept = e.dataTransfer;
              log('dt=' + (e.dataTransfer ? e.dataTransfer.getData('text/html') + '/' + e.dataTransfer.getData('text/plain') : 'null'));
              if (e.dataTransfer) {
                e.dataTransfer.setData('text/plain', 'changed');
                log('after=' + e.dataTransfer.getData('text/plain'));
              }
            });
            var made = new InputEvent('beforeinput', { dataTransfer: new DataTransfer() });
            log('made=' + (made.dataTransfer instanceof DataTransfer) + '/' + new InputEvent('input').dataTransfer);
            </script>
            """);
        Seed(session, ("text/plain", "x"), ("text/html", "<i>x</i>"));

        await session.ClickAsync("#host");
        await session.PressKeyAsync("v", ctrl: true);
        await session.ClickAsync("#field");
        await session.PressKeyAsync("v", ctrl: true);

        var log = await Out(session);
        log.Should().StartWith("made=true/null|");
        log.Should().Contain("beforeinput:insertFromPaste:null|dt=<i>x</i>/x|after=x|");
        log.Should().Contain("beforeinput:insertFromPaste:x|dt=null|");
    }

    [SpecFact]
    [Spec("clipboard-apis", "https://w3c.github.io/clipboard-apis/#clipboard-event-paste", "8.3")]
    public async Task Pasted_markup_runs_no_script_and_keeps_no_handler_or_script_URL()
    {
        var clock = new ManualPageClock();
        await using var session = await Open("<div id=host contenteditable></div>", clock);
        Seed(session, ("text/plain", "x"), ("text/html", """
            <p onclick="log('ran 1')">a<script>log('ran 2')</script><img src=missing.png onerror="log('ran 3')">
            <a href="  java&#10;script:log('ran 4')">link</a><iframe src="javascript:parent.log('ran 5')"></iframe><custom>kept</custom></p>
            """));

        await session.ClickAsync("#host");
        await session.PressKeyAsync("v", ctrl: true);
        await session.AdvanceAsync(clock, 100);
        await session.ClickAsync("#host a");

        var html = await Html(session, "#host");
        html.Should().NotContainAny("script", "onclick", "onerror", "iframe", "custom");
        html.Should().Contain("<img src=\"missing.png\">").And.Contain("<a>link</a>").And.Contain("kept");
        (await Out(session)).Should().NotContain("ran");
    }

    [SpecFact]
    [Spec("clipboard-apis", "https://w3c.github.io/clipboard-apis/#clipboard-event-cut", "8.2")]
    [Spec("input-events-2", "https://w3c.github.io/input-events/#interface-InputEvent-Attributes", "4.1")]
    public async Task Cut_and_paste_in_text_controls_edit_their_values_as_plain_text()
    {
        await using var session = await Open("""
            <input id=field value="one two"><textarea id=area></textarea>
            <script>document.getElementById('field').addEventListener('mouseup', e => e.target.setSelectionRange(4, 7));</script>
            """);
        Seed(session, ("text/html", "<b>ignored</b>"));

        await session.ClickAsync("#field");
        await session.PressKeyAsync("x", ctrl: true);
        var cut = session.Clipboard.ReadText();
        session.Clipboard.WriteText("a\r\nb");
        await session.PressKeyAsync("v", ctrl: true);
        await session.ClickAsync("#area");
        await session.PressKeyAsync("v", ctrl: true);

        cut.Should().Be("two");
        (await Value(session, "#field") + "/" + await Value(session, "#area")).Should().Be("one a b/a\nb");
        (await Out(session)).Should().Be("cut@field trusted=true|beforeinput:deleteByCut:null|input:deleteByCut:null|"
            + "paste@field trusted=true text=a\r\nb|beforeinput:insertFromPaste:a b|input:insertFromPaste:a b|"
            + "paste@area trusted=true text=a\r\nb|beforeinput:insertFromPaste:a\nb|input:insertFromPaste:a\nb|");
    }

    [SpecFact]
    [Spec("clipboard-apis", "https://w3c.github.io/clipboard-apis/#override-copy", "6.1")]
    public async Task A_cancelled_copy_writes_what_its_listener_set_and_a_plaintext_host_takes_only_text()
    {
        var clock = new ManualPageClock();
        await using var session = await Open("""
            <p id=source>abc</p><div id=host contenteditable=plaintext-only></div>
            <script>
            getSelection().selectAllChildren(document.getElementById('source'));
            document.addEventListener('copy', e => {
              e.clipboardData.setData('text/plain', 'custom');
              e.clipboardData.setData('text/html', '<i>custom</i>');
              e.preventDefault();
            });
            document.addEventListener('paste', e => {
              try { e.clipboardData.setData('text/plain', 'changed'); } catch (x) { log('threw'); }
              var later = e.clipboardData;
              setTimeout(() => log('later=' + later.getData('text/plain') + '/' + later.types.length));
            });
            </script>
            """, clock);

        await session.PressKeyAsync("c", ctrl: true);
        await session.ClickAsync("#host");
        await session.PressKeyAsync("v", ctrl: true);
        await session.AdvanceAsync(clock, 10);

        (await Html(session, "#host")).Should().Be("<div id=\"host\" contenteditable=\"plaintext-only\">custom</div>");
        (await Out(session)).Should().Be("copy@source trusted=true|paste@host trusted=true text=custom|"
            + "beforeinput:insertFromPaste:null|input:insertFromPaste:null|later=/0|");
    }

    [SpecFact]
    [Spec("clipboard-apis", "https://w3c.github.io/clipboard-apis/#integration-with-other-scripts-and-events", "7.1")]
    public async Task ExecCommand_copies_and_cuts_only_with_user_activation_and_never_pastes()
    {
        await using var session = await Open("""
            <input id=field value="abcdef"><button id=go>go</button>
            <script>
            var field = document.getElementById('field');
            log('copy=' + document.execCommand('copy'));
            document.getElementById('go').addEventListener('click', () => {
              field.focus();
              field.setSelectionRange(1, 3);
              log('cut=' + document.execCommand('cut'));
              log('paste=' + document.execCommand('paste'));
              log('supported=' + document.queryCommandSupported('paste'));
            });
            </script>
            """);

        await session.ClickAsync("#go");

        session.Clipboard.ReadText().Should().Be("bc");
        (await Value(session, "#field")).Should().Be("adef");
        (await Out(session)).Should().Be(
            "copy=false|cut@field trusted=true|input:deleteByCut:null|cut=true|paste=false|supported=true|");
    }

    private static void Seed(PageSession session, params (string Type, string Data)[] items)
    {
        var representations = items.Select(item => new ClipboardRepresentation(ClipboardFormat.Parse(item.Type)!,
            new WebBlob(Encoding.UTF8.GetBytes(item.Data), item.Type))).ToList();
        session.Clipboard.Write([new ClipboardEntry(representations, PresentationStyle.Unspecified)]);
    }

    private static async Task<string> Out(PageSession session) => (await session.QueryAsync("#out")).Single().Text;

    private static async Task<string> Html(PageSession session, string selector) => (await session.QueryAsync(selector)).Single().Html;

    private static async Task<string?> Value(PageSession session, string selector) => (await session.QueryAsync(selector)).Single().Value;

    private static async Task<PageSession> Open(string body, ManualPageClock? clock = null)
    {
        var path = Path.Combine(Path.GetTempPath(), "starling-clipboard-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, "<!doctype html><html><body>" + Log + body + "</body></html>");
        var options = new RenderOptions(new ViewportSize(400, 300), 16);
        var session = clock is null ? new PageSession(options) : new PageSession(clock, options);
        try
        {
            (await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri)).IsOk.Should().BeTrue();
            return session;
        }
        finally
        {
            File.Delete(path);
        }
    }
}
