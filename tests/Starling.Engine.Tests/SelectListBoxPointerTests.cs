// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A pointer operates a list box: a <c>select</c> with <c>multiple</c> or a <c>size</c> above 1.</summary>
[TestClass]
public sealed class SelectListBoxPointerTests
{
    // Rows are 20px tall from y 0: a, b, c (disabled), the label of the disabled group g, d (in g), e, f.
    // F2 logs the selected option ids and the list's scrollTop.
    private const string Page = """
        <!doctype html>
        <style>
        html, body { margin: 0 }
        select { position: absolute; left: 0; top: 0; width: 200px; border: 0; padding: 0; font: 16px/20px sans-serif }
        select option, select optgroup, select optgroup::before { padding: 0; min-height: 0; font: 16px/20px sans-serif }
        </style>
        <select id=s ATTRS>
          <option id=a>a</option><option id=b>b</option><option id=c disabled>c</option>
          <optgroup label=g disabled><option id=d>d</option></optgroup>
          <option id=e>e</option><option id=f>f</option>
        </select>
        <p id=log style="position: absolute; top: 300px"></p>
        <script>
        var log = [];
        var s = document.getElementById('s');
        document.title = s.offsetHeight;
        function show() { document.getElementById('log').textContent = log.join(' '); }
        ['input', 'change'].forEach(function (type) {
          s.addEventListener(type, function (e) { log.push(type + '@' + e.target.id); show(); });
        });
        document.addEventListener('mousedown', function (e) { log.push('down@' + e.target.id); show(); });
        document.addEventListener('click', function (e) { log.push('click@' + e.target.id); show(); });
        document.addEventListener('keydown', function (e) {
          if (e.key !== 'F2') { return; }
          log.push('[' + Array.prototype.map.call(s.selectedOptions, function (o) { return o.id; }).join(',') + ']'
            + (s.scrollTop ? '@' + s.scrollTop : ''));
          show();
        });
        </script>
        """;

    private static async Task<PageSession> Open(string attributes)
    {
        var path = Path.Combine(Path.GetTempPath(), "starling-listbox-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, Page.Replace("ATTRS", attributes, StringComparison.Ordinal));
        var session = new PageSession(new RenderOptions(new ViewportSize(300, 400), 16));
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

    private static async Task<string> Log(PageSession session)
    {
        await session.PressKeyAsync("F2");
        return (await session.QueryAsync("#log")).Single().Text;
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task A_press_selects_the_option_and_the_release_fires_input_then_change()
    {
        await using var session = await Open("multiple size=7");

        await session.MouseDownAsync(10, 30, MouseButton.Primary);
        await session.PressKeyAsync("F2");
        await session.MouseUpAsync(10, 30, MouseButton.Primary);

        (await Log(session)).Should().Be("down@b [b] input@s change@s click@b [b]");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task Ctrl_click_toggles_and_shift_click_extends_past_disabled_options()
    {
        await using var session = await Open("multiple size=7");

        await session.ClickAsync(10, 10);
        await session.MouseDownAsync(10, 110, MouseButton.Primary, ctrl: true);
        await session.MouseUpAsync(10, 110, MouseButton.Primary, ctrl: true);
        await session.PressKeyAsync("F2");
        await session.MouseDownAsync(10, 10, MouseButton.Primary, meta: true);
        await session.MouseUpAsync(10, 10, MouseButton.Primary, meta: true);
        await session.PressKeyAsync("F2");
        await session.ClickAsync(10, 30);
        await session.MouseDownAsync(10, 130, MouseButton.Primary, shift: true);
        await session.MouseUpAsync(10, 130, MouseButton.Primary, shift: true);

        (await Log(session)).Should().Be(string.Join(' ',
            "down@a input@s change@s click@a",
            "down@e input@s change@s click@e [a,e]",
            "down@a input@s change@s click@a [e]",
            "down@b input@s change@s click@b",
            "down@f input@s change@s click@f [b,e,f]"));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task A_drag_selects_the_enabled_options_it_covers_and_fires_once()
    {
        await using var session = await Open("multiple size=7");

        await session.MouseDownAsync(10, 10, MouseButton.Primary);
        await session.MoveAsync(10, 50);
        await session.MoveAsync(10, 110);
        await session.PressKeyAsync("F2");
        await session.MouseUpAsync(10, 110, MouseButton.Primary);

        (await Log(session)).Should().Be("down@a [a,b,e] input@s change@s click@s [a,b,e]");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task A_press_on_a_disabled_option_or_group_label_changes_nothing()
    {
        await using var session = await Open("size=7");

        await session.ClickAsync(10, 30);
        await session.ClickAsync(10, 50);
        await session.ClickAsync(10, 70);
        await session.ClickAsync(10, 90);
        await session.ClickAsync(10, 30);

        var events = (await Log(session)).Split(' ').Where(static entry => !entry.StartsWith("down@", StringComparison.Ordinal)
            && !entry.StartsWith("click@", StringComparison.Ordinal));
        string.Join(' ', events).Should().Be("input@s change@s [b]");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    public async Task A_single_choice_list_box_moves_its_one_selection_with_the_pointer()
    {
        await using var session = await Open("size=7");

        await session.ClickAsync(10, 10);
        await session.MouseDownAsync(10, 110, MouseButton.Primary, ctrl: true);
        await session.MouseUpAsync(10, 110, MouseButton.Primary, ctrl: true);

        (await Log(session)).Should().Be("down@a input@s change@s click@a down@e input@s change@s click@e [e]");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/rendering.html#the-select-element-2", "15.5.15")]
    public async Task The_wheel_scrolls_a_list_box_taller_than_its_size()
    {
        await using var session = await Open("multiple size=3");

        await session.ScrollAsync(10, 30, 0, 60);
        await session.ClickAsync(10, 50);

        (await Log(session)).Should().Be("down@e input@s change@s click@e [e]@60",
            "rows a, b, c and the group label scroll by, so e shows second");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/rendering.html#the-select-element-2", "15.5.15")]
    public async Task A_list_box_is_size_rows_tall_and_paints_its_selected_rows()
    {
        await using var session = await Open("multiple size=3");
        await session.PressKeyAsync("F2");
        (await session.GetStateAsync()).Title.Should().Be("60", "three 20px rows show");

        using var before = await session.ExportFrameAsync(CancellationToken.None);
        await session.ClickAsync(10, 30);
        using var after = await session.ExportFrameAsync(CancellationToken.None);

        before.GetPixel(150, 30).Should().Be(before.GetPixel(150, 10), "no row is selected");
        after.GetPixel(150, 30).Should().NotBe(before.GetPixel(150, 30), "the selected row b paints its highlight");
        after.GetPixel(150, 10).Should().Be(before.GetPixel(150, 10), "row a stays unselected");
    }
}
