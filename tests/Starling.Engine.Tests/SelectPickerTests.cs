// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>The picker of a drop-down <c>select</c>: how a pointer and keys open it, highlight in it, choose from it
/// and close it, and where it paints.</summary>
[TestClass]
public sealed class SelectPickerTests
{
    // The select's border box spans x 10 to 130 and y 10 to 34. The picker opens below it with a 1px border, and
    // its 20px rows start at y 35: a, b, c (disabled), the label of group g, d and e (both in g).
    private const string Page = """
        <!doctype html>
        <style>
        html, body { margin: 0 }
        #s { position: absolute; left: 10px; top: TOPpx; width: 120px; font: 16px/20px sans-serif }
        </style>
        <select id=s>
          <option value=a>a</option><option value=b>b</option><option value=c disabled>c</option>
          <optgroup label=g><option value=d>d</option><option value=e>e</option></optgroup>
        </select>
        <button id=other style="position: absolute; left: 200px; top: 250px; width: 50px; height: 30px">x</button>
        <p id=log style="position: absolute; top: 400px"></p>
        <script>
        var log = [];
        var s = document.getElementById('s');
        function show() { document.getElementById('log').textContent = log.join(' '); }
        ['input', 'change'].forEach(function (type) {
          s.addEventListener(type, function () { log.push(type + '=' + s.value); show(); });
        });
        ['mousedown', 'click', 'keydown'].forEach(function (type) {
          document.addEventListener(type, function (e) { log.push(type + '@' + (e.target.id || e.target.localName)); show(); });
        });
        setInterval(function () { document.title = (s.matches(':open') ? 'open ' : 'closed ') + s.value; }, 5);
        </script>
        """;

    private static readonly (byte, byte, byte, byte) Highlight = (30, 144, 255, 255);

    private static async Task<PageSession> Open(int top = 10, string extra = "", int viewportHeight = 300)
    {
        var path = Path.Combine(Path.GetTempPath(), "starling-picker-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, Page.Replace("TOP", top.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal) + extra);
        var clock = new ManualPageClock();
        var session = new PageSession(clock, new RenderOptions(new ViewportSize(300, viewportHeight), 16));
        Clocks.Add(session, clock);
        try
        {
            (await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri)).IsOk.Should().BeTrue();
        }
        finally
        {
            File.Delete(path);
        }

        return session;
    }

    // AdvanceAsync takes the frame time, not a step, so each session keeps its own clock.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PageSession, ManualPageClock> Clocks = [];

    private static Task<PageState> Advance(PageSession session, long ms)
    {
        Clocks.TryGetValue(session, out var clock).Should().BeTrue();
        clock!.ElapsedMs += ms;
        return session.AdvanceAsync();
    }

    private static async Task<string> State(PageSession session)
    {
        await Advance(session, 20);
        return (await session.GetStateAsync()).Title ?? string.Empty;
    }

    private static async Task<string> Log(PageSession session) => (await session.QueryAsync("#log")).Single().Text;

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics-other.html#selector-open", "4.16.3")]
    public async Task A_press_opens_the_picker_and_a_click_on_an_option_chooses_it()
    {
        await using var session = await Open();

        await session.ClickAsync(70, 20);
        (await State(session)).Should().Be("open a");
        using var open = await session.ExportFrameAsync(CancellationToken.None);
        await session.ClickAsync(60, 65);

        (await State(session)).Should().Be("closed b");
        (await Log(session)).Should().Be("mousedown@s click@s input=b change=b",
            "the page sees the press that opened the picker, not the one inside it");
        open.GetPixel(125, 46).Should().Be(Highlight, "the picker opens with the selected option highlighted");
        open.GetPixel(125, 66).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255), "the picker paints over the page below the select");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task Choosing_the_selected_option_closes_without_events_and_a_disabled_row_keeps_it_open()
    {
        await using var session = await Open();

        await session.ClickAsync(70, 20);
        await session.ClickAsync(60, 85);
        await session.ClickAsync(60, 105);
        (await State(session)).Should().Be("open a", "a disabled option and a group label choose nothing");
        await session.ClickAsync(60, 45);

        (await State(session)).Should().Be("closed a");
        (await Log(session)).Should().Be("mousedown@s click@s");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task Pointer_moves_highlight_and_a_press_drag_release_chooses()
    {
        await using var session = await Open();

        await session.MouseDownAsync(70, 20, MouseButton.Primary);
        await session.MoveAsync(60, 125);
        using var highlighted = await session.ExportFrameAsync(CancellationToken.None);
        await session.MouseUpAsync(60, 125, MouseButton.Primary);

        highlighted.GetPixel(125, 126).Should().Be(Highlight, "the row under the pointer is highlighted");
        highlighted.GetPixel(125, 46).Should().NotBe(Highlight, "the highlight left the selected option");
        (await State(session)).Should().Be("closed d");
        (await Log(session)).Should().Be("mousedown@s input=d change=d");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task A_press_outside_closes_the_picker_and_reaches_nothing()
    {
        await using var session = await Open();

        await session.ClickAsync(70, 20);
        await session.MoveAsync(60, 125);
        await session.ClickAsync(225, 265);
        (await State(session)).Should().Be("closed a");
        await session.ClickAsync(70, 20);
        await session.ClickAsync(70, 20);

        (await State(session)).Should().Be("closed a", "a press on the select closes its open picker");
        (await Log(session)).Should().Be("mousedown@s click@s mousedown@s click@s");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task Keys_move_the_highlight_while_open_and_Enter_chooses()
    {
        await using var session = await Open();

        await session.ClickAsync(70, 20);
        await session.PressKeyAsync("ArrowDown");
        await session.PressKeyAsync("ArrowDown");
        (await State(session)).Should().Be("open a", "arrow keys move the highlight, not the value, while the picker is open");
        await session.PressKeyAsync("Enter");
        (await State(session)).Should().Be("closed d", "the second ArrowDown skips the disabled option and the group label");
        await session.PressKeyAsync(" ");
        await session.PressKeyAsync("Home");
        await session.PressKeyAsync("End");
        await session.PressKeyAsync("ArrowUp");
        await session.PressKeyAsync("Enter");

        (await State(session)).Should().Be("closed d");
        (await Log(session)).Should().Be("mousedown@s click@s input=d change=d keydown@s",
            "the page gets no keys while the picker is open, and Space opens it");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task Type_ahead_highlights_the_next_matching_option_open_and_chooses_it_closed()
    {
        await using var session = await Open();
        await session.FocusAsync("#s");

        await session.PressKeyAsync("e");
        (await State(session)).Should().Be("closed e", "type-ahead chooses at once on a closed select");
        await session.PressKeyAsync("ArrowDown", alt: true);
        await session.PressKeyAsync("b");
        (await State(session)).Should().Be("open e");
        await session.PressKeyAsync("Enter");

        (await State(session)).Should().Be("closed b");
        (await Log(session)).Should().Be("keydown@s input=e change=e keydown@s input=b change=b");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task Escape_and_Tab_close_without_change()
    {
        await using var session = await Open();

        await session.ClickAsync(70, 20);
        await session.PressKeyAsync("ArrowDown");
        await session.PressKeyAsync("Escape");
        (await State(session)).Should().Be("closed a");
        await session.ClickAsync(70, 20);
        await session.PressKeyAsync("ArrowDown");
        await session.PressKeyAsync("Tab");

        (await State(session)).Should().Be("closed a");
        (await Log(session)).Should().Be("mousedown@s click@s mousedown@s click@s keydown@s",
            "Tab closes the picker and then moves focus as usual");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task The_picker_closes_when_the_select_blurs_is_disabled_or_removed()
    {
        await using var session = await Open(extra: """
            <script>
            var actions = [
              function () { s.blur(); },
              function () { s.disabled = true; setTimeout(function () { s.disabled = false; }, 30); },
              function () { s.remove(); document.body.appendChild(s); },
            ];
            var step = 0;
            s.addEventListener('mousedown', function () { setTimeout(actions[step++], 50); });
            </script>
            """);

        for (var i = 0; i < 3; i++)
        {
            await session.ClickAsync(70, 20);
            (await State(session)).Should().Be("open a");
            await Advance(session, 50);
            (await State(session)).Should().Be("closed a", $"action {i} closes the picker");
        }
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task The_picker_flips_above_a_select_near_the_bottom()
    {
        await using var session = await Open(top: 250);

        await session.ClickAsync(70, 260);
        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(125, 139).Should().Be(Highlight, "the picker's first row, the selected a, starts 122px above the select");
        frame.GetPixel(125, 128).Should().NotBe(((byte)255, (byte)255, (byte)255, (byte)255), "the picker's top border");
        frame.GetPixel(125, 240).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255), "row e ends just above the select");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#dom-select-showpicker", "4.10.7")]
    public async Task ShowPicker_opens_the_picker_from_a_user_gesture()
    {
        await using var session = await Open(extra: """
            <script>
            document.getElementById('other').addEventListener('click', function () { s.showPicker(); });
            </script>
            """);

        await session.ClickAsync(225, 265);

        (await State(session)).Should().Be("open a");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/forms.html#the-label-element", "4.10.4")]
    public async Task A_label_click_focuses_the_select_without_opening_it()
    {
        await using var session = await Open(extra: """
            <label for=s style="position: absolute; left: 10px; top: 200px">pick</label>
            """);

        await session.ClickAsync(20, 205);

        (await State(session)).Should().Be("closed a");
        (await session.QueryAsync(":focus")).Single().Id.Should().Be("s");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task The_wheel_scrolls_a_long_picker()
    {
        var options = string.Concat(Enumerable.Range(0, 40).Select(static i => $"<option value=n{i}>n{i}</option>"));
        await using var session = await Open(extra: $"<script>s.innerHTML = '{options}';</script>", viewportHeight: 600);

        await session.ClickAsync(70, 20);
        await session.ScrollAsync(60, 100, 0, 200);
        await session.ClickAsync(60, 45);

        (await State(session)).Should().Be("closed n10", "the picker shows 20 rows and the wheel scrolled ten of them by");
    }
}
