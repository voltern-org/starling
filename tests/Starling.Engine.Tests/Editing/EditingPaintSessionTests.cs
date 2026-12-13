// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>The selection highlight, the composition underline and the caret in painted frames.</summary>
[TestClass]
public sealed class EditingPaintSessionTests
{
    private const string Base = "<style>body { margin: 0 } p, #host { font: 20px monospace; margin: 0; color: black; outline: none }</style>";

    // Writes the viewport rectangle of the text [start, end) of #target's first text node into #out.
    private const string Measure = """
        <i id=out></i>
        <script>
        function measure(start, end) {
          var t = document.getElementById('target').firstChild;
          var r = document.createRange();
          r.setStart(t, start);
          r.setEnd(t, end);
          var b = r.getBoundingClientRect();
          document.getElementById('out').textContent = [b.left, b.right, b.top, b.bottom].map(Math.round).join(',');
        }
        </script>
        """;

    [SpecFact]
    [Spec("css-pseudo-4", "https://drafts.csswg.org/css-pseudo-4/#highlight-styling", "3.4")]
    public async Task Selected_text_paints_the_author_selection_background_and_color()
    {
        await using var session = await Open(Base + """
            <style>::selection { background: rgb(0, 160, 0); color: rgb(0, 0, 255) }</style>
            <p id=target>abcdef</p>
            """ + Measure + """
            <script>
            var t = document.getElementById('target').firstChild;
            getSelection().setBaseAndExtent(t, 2, t, 4);
            measure(2, 4);
            </script>
            """);
        var (left, right, top, bottom) = await Rect(session);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel((left + right) / 2, top + 1).Should().Be(((byte)0, (byte)160, (byte)0, (byte)255));
        frame.GetPixel(left - 10, top + 1).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
        Count(frame, left, right, top, bottom, IsBlue).Should().BePositive("selected glyphs take the selection color");
        Count(frame, 0, left - 1, top, bottom, IsBlue).Should().Be(0, "unselected glyphs keep their own color");
        Count(frame, right + 1, right + 40, top, bottom, IsBlue).Should().Be(0);
    }

    [SpecFact]
    [Spec("css-pseudo-4", "https://drafts.csswg.org/css-pseudo-4/#highlight-styling", "3.4")]
    public async Task A_selection_without_author_styles_paints_the_default_highlight_across_blocks()
    {
        await using var session = await Open(Base + """
            <p id=target>abcdef</p><p id=second>ghijkl</p>
            """ + Measure + """
            <script>
            var a = document.getElementById('target').firstChild;
            var b = document.getElementById('second').firstChild;
            getSelection().setBaseAndExtent(a, 3, b, 2);
            measure(3, 6);
            </script>
            """);
        var (left, right, top, bottom) = await Rect(session);
        var lineHeight = bottom - top;

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        IsHighlight(frame.GetPixel((left + right) / 2, top + 1)).Should().BeTrue();
        IsHighlight(frame.GetPixel(left - 10, top + 1)).Should().BeFalse("text before the selection start is not selected");
        IsHighlight(frame.GetPixel(2, top + lineHeight + 1)).Should().BeTrue("the selection continues into the next block");
        IsHighlight(frame.GetPixel(left + 10, top + lineHeight + 1)).Should().BeFalse("text after the selection end is not selected");
    }

    [SpecFact]
    [Spec("css-ui-4", "https://drafts.csswg.org/css-ui-4/#caret-color", "6.2")]
    public async Task The_caret_paints_in_caret_color_at_its_offset_and_blinks_on_the_frame_clock()
    {
        var clock = new ManualPageClock();
        await using var session = await Open(Base + """
            <style>#host { caret-color: rgb(255, 0, 0) }</style>
            <div id=host contenteditable><span id=target>abcd</span></div>
            """ + Measure + """
            <script>document.addEventListener('keyup', function () { measure(0, 2); });</script>
            """, clock);
        await session.AdvanceAsync(clock, 1_000_000);
        await session.ClickAsync("#host");
        await session.PressKeyAsync("Home");
        await session.PressKeyAsync("ArrowRight");
        await session.PressKeyAsync("ArrowRight");
        var (_, caretX, top, bottom) = await Rect(session);

        using (var shown = await session.ExportFrameAsync(CancellationToken.None))
        {
            Count(shown, caretX - 1, caretX + 1, top, bottom, IsRed).Should().BeGreaterThanOrEqualTo((bottom - top) / 2);
            Count(shown, 0, caretX - 3, top, bottom, IsRed).Should().Be(0);
        }

        await session.AdvanceAsync(clock, 1_000_500);
        (await session.BitmapOutput.NeedsRenderAsync()).Should().BeTrue("the blink hides the caret");
        using (var hidden = await session.ExportFrameAsync(CancellationToken.None))
        {
            Count(hidden, caretX - 1, caretX + 1, top, bottom, IsRed).Should().Be(0);
        }

        await session.AdvanceAsync(clock, 1_001_000);
        using (var again = await session.ExportFrameAsync(CancellationToken.None))
        {
            Count(again, caretX - 1, caretX + 1, top, bottom, IsRed).Should().BePositive();
        }

        await session.AdvanceAsync(clock, 1_001_500);
        await session.TypeTextAsync("x");
        using var typed = await session.ExportFrameAsync(CancellationToken.None);
        Count(typed, 0, 200, top, bottom, IsRed).Should().BePositive("input shows the caret at once");
    }

    [SpecFact]
    [Spec("css-ui-4", "https://drafts.csswg.org/css-ui-4/#caret-color", "6.2")]
    public async Task The_caret_paints_on_an_empty_line_in_the_text_color_by_default()
    {
        var clock = new ManualPageClock();
        await using var session = await Open(Base + """
            <style>#host { color: rgb(255, 0, 0); height: 40px }</style>
            <div id=host contenteditable><br></div>
            """, clock);
        await session.AdvanceAsync(clock, 1_000_000);
        await session.ClickAsync("#host");

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        Count(frame, 0, 3, 0, 30, IsRed).Should().BeGreaterThanOrEqualTo(10);
    }

    [SpecFact]
    [Spec("css-pseudo-4", "https://drafts.csswg.org/css-pseudo-4/#highlight-selectors", "3.1")]
    public async Task No_caret_or_highlight_paints_without_a_focused_host_or_a_selection()
    {
        var clock = new ManualPageClock();
        await using var session = await Open(Base + """
            <style>#host { caret-color: rgb(255, 0, 0) }</style>
            <div id=host contenteditable>abcd</div>
            """, clock);
        await session.AdvanceAsync(clock, 1_000_000);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        Count(frame, 0, 200, 0, 30, IsRed).Should().Be(0);
    }

    [SpecFact]
    [Spec("uievents", "https://w3c.github.io/uievents/#events-compositionevents", "5.7")]
    public async Task An_active_composition_is_underlined()
    {
        await using var session = await Open(Base + """
            <style>#host { color: rgb(0, 0, 255); caret-color: transparent }</style>
            <div id=host contenteditable><span id=target>ab</span></div>
            """ + Measure + """
            <script>document.addEventListener('input', function () { measure(2, 5); });</script>
            """);
        await session.ClickAsync("#host");
        await session.PressKeyAsync("End");
        await session.StartCompositionAsync();
        await session.UpdateCompositionAsync("xxx");
        var (left, right, top, bottom) = await Rect(session);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        var underlined = Enumerable.Range(top, bottom - top).Any(y => Count(frame, left + 1, right - 2, y, y + 1, IsBlue) >= right - left - 3);
        underlined.Should().BeTrue("a row under the composed text is drawn in the text color");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#dom-document-hasfocus", "6.6.5")]
    public async Task A_page_without_system_focus_reports_it_fires_blur_and_paints_an_inactive_selection_without_a_caret()
    {
        var clock = new ManualPageClock();
        await using var session = await Open(Base + """
            <style>#host { caret-color: rgb(255, 0, 0) }</style>
            <div id=host contenteditable>xy</div><p id=target>abcdef</p>
            <b id=log></b>
            """ + Measure + """
            <script>
            var log = [];
            function note(e) {
              log.push(e.type + ':' + (e.target === window ? 'window' : e.target.id) + ':' + document.hasFocus());
              document.getElementById('log').textContent = log.join(' ');
            }
            ['focus', 'blur', 'focusin', 'focusout'].forEach(function (type) { window.addEventListener(type, note, true); });
            window.addEventListener('blur', function (e) {
              if (e.target !== window) { return; }
              var t = document.getElementById('target').firstChild;
              getSelection().setBaseAndExtent(t, 2, t, 4);
              measure(2, 4);
            });
            </script>
            """, clock);
        await session.AdvanceAsync(clock, 1_000_000);
        await session.ClickAsync("#host");
        using (var focused = await session.ExportFrameAsync(CancellationToken.None))
        {
            Count(focused, 0, 300, 0, 120, IsRed).Should().BePositive("the focused host shows its caret");
        }

        await session.SetFocusAsync(PageFocus.Unfocused);
        await session.AdvanceAsync(clock, 1_000_000);
        var (left, right, top, _) = await Rect(session);
        using (var inactive = await session.ExportFrameAsync(CancellationToken.None))
        {
            inactive.GetPixel((left + right) / 2, top + 1).Should().Match<(byte R, byte G, byte B, byte A)>(
                p => p.R == p.G && p.G == p.B && p.R < 250 && p.R > 150, "the inactive highlight is grey");
        }

        await session.SetFocusAsync(PageFocus.Focused);
        using (var active = await session.ExportFrameAsync(CancellationToken.None))
        {
            IsHighlight(active.GetPixel((left + right) / 2, top + 1)).Should().BeTrue();
        }

        (await session.QueryAsync("#log")).Single().Text.Should().EndWith(
            "blur:host:false focusout:host:false blur:window:false focus:window:true focus:host:true focusin:host:true");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#focus-update-steps", "6.6.4")]
    public async Task System_focus_changes_fire_in_the_focused_frame_and_reach_its_hasFocus()
    {
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(300, 200), 16));
        var path = Path.Combine(Path.GetTempPath(), "starling-frame-focus-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, """
            <!doctype html><b id=log></b>
            <iframe id=frame srcdoc="<input id=inner><script>document.getElementById('inner').focus();
              function note(e) {
                var log = parent.document.getElementById('log');
                log.textContent += e.type + ':' + (e.target === window ? 'window' : e.target.id) + ':' + document.hasFocus() + ':' + parent.document.hasFocus() + ' ';
              }
              ['focus', 'blur'].forEach(function (type) { window.addEventListener(type, note, true); });
            </script>"></iframe>
            <script>
            ['focus', 'blur'].forEach(function (type) { window.addEventListener(type, function (e) { document.getElementById('log').textContent += 'top-' + e.type + ':' + (e.target === window ? 'window' : e.target.id) + ':' + document.hasFocus() + ' '; }, true); });
            window.onload = function () { document.getElementById('log').textContent = document.activeElement.id + ' '; };
            </script>
            """);
        try
        {
            (await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri)).IsOk.Should().BeTrue();
        }
        finally
        {
            File.Delete(path);
        }

        await session.AdvanceAsync(clock, 1_000);
        await session.SetFocusAsync(PageFocus.Unfocused);
        await session.SetFocusAsync(PageFocus.Focused);

        (await session.QueryAsync("#log")).Single().Text.Should().Be(
            "frame blur:inner:false:false blur:window:false:false top-blur:frame:false top-blur:window:false top-focus:window:true top-focus:frame:true focus:window:true:true focus:inner:true:true ");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#dom-document-hasfocus", "6.6.5")]
    public async Task A_focused_page_hides_the_caret_once_it_loses_system_focus()
    {
        var clock = new ManualPageClock();
        await using var session = await Open(Base + """
            <style>#host { caret-color: rgb(255, 0, 0) }</style>
            <div id=host contenteditable>xy</div>
            """, clock);
        await session.AdvanceAsync(clock, 1_000_000);
        await session.ClickAsync("#host");
        await session.SetFocusAsync(PageFocus.Unfocused);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        Count(frame, 0, 300, 0, 120, IsRed).Should().Be(0);
    }

    private static bool IsRed((byte R, byte G, byte B, byte A) p) => p.R > 200 && p.G < 80 && p.B < 80;

    private static bool IsBlue((byte R, byte G, byte B, byte A) p) => p.B > 150 && p.R < 120 && p.G < 120;

    private static bool IsHighlight((byte R, byte G, byte B, byte A) p) => p.B > 230 && p.R < 220 && p.G < 240;

    private static int Count(RenderedBitmap frame, int left, int right, int top, int bottom, Func<(byte R, byte G, byte B, byte A), bool> match)
    {
        var count = 0;
        for (var y = Math.Max(top, 0); y < Math.Min(bottom, frame.Height); y++)
        {
            for (var x = Math.Max(left, 0); x <= Math.Min(right, frame.Width - 1); x++)
            {
                if (match(frame.GetPixel(x, y)))
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static async Task<(int Left, int Right, int Top, int Bottom)> Rect(PageSession session)
    {
        var parts = (await session.QueryAsync("#out")).Single().Text.Split(',').Select(v => int.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        return (parts[0], parts[1], parts[2], parts[3]);
    }

    private static async Task<PageSession> Open(string body, ManualPageClock? clock = null)
    {
        var path = Path.Combine(Path.GetTempPath(), "starling-editing-paint-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, "<!doctype html><html><body>" + body + "</body></html>");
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
