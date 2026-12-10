// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Selection by pointer gestures: click count, drag, Shift+click, selectstart and user-select.</summary>
[TestClass]
public sealed class PointerSelectionSessionTests
{
    // Monospace 20px text at the viewport's top left: each character is about 12px wide and a line 23px tall.
    // #out holds the selected text after every mouseup.
    private const string Base = """
        <style>body { margin: 0; font: 20px monospace } p { margin: 0 } input { font: 20px monospace; border: 0; padding: 0; width: 280px }</style>
        <b id=out></b>
        <script>
        var events = [];
        document.addEventListener('selectstart', function (e) { events.push('selectstart'); });
        document.addEventListener('dblclick', function (e) { events.push('dblclick'); });
        document.addEventListener('mouseup', function () {
          var field = document.activeElement;
          var text = field && field.localName === 'input'
            ? field.value.slice(field.selectionStart, field.selectionEnd)
            : String(getSelection());
          document.getElementById('out').textContent = '[' + text + '] ' + events.join(',');
        });
        </script>
        """;

    [SpecFact]
    [Spec("uievents", "https://w3c.github.io/uievents/#event-type-dblclick", "4.3.3")]
    [Spec("uax29", "https://www.unicode.org/reports/tr29/#Word_Boundaries", "4")]
    public async Task A_double_click_selects_the_word_and_a_triple_click_the_paragraph()
    {
        await using var session = await Open("<p id=text>alpha beta-gamma delta</p><p>next</p>");
        var x = 9 * 12 + 4;

        await session.ClickAsync(x, 10);
        await session.ClickAsync(x, 10);
        var word = await Out(session);
        await session.ClickAsync(x, 10);

        word.Should().Be("[beta] selectstart,selectstart");
        (await Out(session)).Should().Be("[alpha beta-gamma delta] selectstart,selectstart,dblclick,selectstart");
    }

    [SpecFact]
    [Spec("uievents", "https://w3c.github.io/uievents/#event-type-dblclick", "4.3.3")]
    public async Task A_selector_click_with_an_offset_lands_at_that_point_of_the_element()
    {
        await using var session = await Open("<p id=text>alpha beta-gamma delta</p>");

        (await session.ClickAsync("#text", 9 * 12 + 4, 10)).IsOk.Should().BeTrue();
        await session.ClickAsync("#text", 9 * 12 + 4, 10);
        var word = await Out(session);
        var outside = await session.ClickAsync("#text", 10, 500);

        word.Should().Be("[beta] selectstart,selectstart");
        outside.IsErr.Should().BeTrue();
    }

    [SpecFact]
    [Spec("selection-api", "https://w3c.github.io/selection-api/#selectstart-event", "6")]
    public async Task A_drag_selects_from_the_press_to_the_pointer_and_Shift_click_extends_it()
    {
        var clock = new ManualPageClock();
        await using var session = await Open("<p>abcdefghij</p><p>klmnopqrst</p>", clock);

        await session.MouseDownAsync(2 * 12, 10, MouseButton.Primary);
        await session.MoveAsync(5 * 12, 10);
        await session.MoveAsync(3 * 12, 33);
        await session.MouseUpAsync(3 * 12, 33, MouseButton.Primary);
        var dragged = await Out(session);
        await session.AdvanceAsync(clock, 10_000);
        await session.MouseDownAsync(8 * 12, 33, MouseButton.Primary, shift: true);
        await session.MouseUpAsync(8 * 12, 33, MouseButton.Primary, shift: true);

        dragged.Should().Be("[cdefghij\n\nklm] selectstart");
        (await Out(session)).Should().Be("[cdefghij\n\nklmnopqr] selectstart");
    }

    [SpecFact]
    [Spec("css-ui-4", "https://drafts.csswg.org/css-ui-4/#content-selection", "6.1")]
    public async Task User_select_none_leaves_the_selection_and_all_selects_the_element_whole()
    {
        await using var session = await Open("""
            <p style="user-select: none">abcdefghij</p><p style="user-select: all">kl<span>mn</span>op</p>
            """);

        await session.ClickAsync(3 * 12, 10);
        var none = await Out(session);
        await session.ClickAsync(1 * 12, 33);

        none.Should().Be("[] ");
        (await Out(session)).Should().Be("[klmnop] selectstart");
    }

    [SpecFact]
    [Spec("selection-api", "https://w3c.github.io/selection-api/#selectstart-event", "6")]
    public async Task A_cancelled_selectstart_keeps_the_old_selection()
    {
        await using var session = await Open("""
            <p id=text>abcdefghij</p>
            <script>
            var t = document.getElementById('text').firstChild;
            getSelection().setBaseAndExtent(t, 0, t, 2);
            document.addEventListener('selectstart', function (e) { e.preventDefault(); });
            </script>
            """);

        await session.ClickAsync(6 * 12, 10);

        (await Out(session)).Should().Be("[ab] selectstart");
    }

    [SpecFact]
    [Spec("uievents", "https://w3c.github.io/uievents/#event-type-dblclick", "4.3.3")]
    public async Task Double_and_triple_clicks_and_drags_select_in_a_text_input()
    {
        var clock = new ManualPageClock();
        await using var session = await Open("<input id=field value='one two three'>", clock);

        await session.ClickAsync(5 * 12, 10);
        await session.ClickAsync(5 * 12, 10);
        var word = await Out(session);
        await session.ClickAsync(5 * 12, 10);
        var all = await Out(session);
        await session.AdvanceAsync(clock, 10_000);
        await session.MouseDownAsync(1 * 12, 10, MouseButton.Primary);
        await session.MoveAsync(6 * 12, 10);
        await session.MouseUpAsync(6 * 12, 10, MouseButton.Primary);

        word.Should().StartWith("[two]");
        all.Should().StartWith("[one two three]");
        (await Out(session)).Should().StartWith("[ne tw]");
    }

    private static async Task<string> Out(PageSession session) => (await session.QueryAsync("#out")).Single().Text;

    private static async Task<PageSession> Open(string body, ManualPageClock? clock = null)
    {
        var path = Path.Combine(Path.GetTempPath(), "starling-pointer-selection-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, "<!doctype html><html><body>" + body + Base + "</body></html>");
        var options = new RenderOptions(new ViewportSize(300, 120), 16);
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
