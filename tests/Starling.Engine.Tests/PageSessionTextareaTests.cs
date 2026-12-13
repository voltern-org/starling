// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A textarea's laid-out lines drive its scrolling, its caret keys, clicks in it and the
/// caret and selection it paints.</summary>
[TestClass]
public sealed class PageSessionTextareaTests
{
    private const string Textarea = "https://html.spec.whatwg.org/multipage/rendering.html#the-textarea-element-2";

    // Lines are 12px tall and the box has no padding or border, so its content box is at (0, 0).
    private const string Style = """
        <style>
        body { margin: 0; background: white; }
        textarea { font: 10px monospace; line-height: 12px; padding: 0; border: 0; }
        </style>
        """;

    // Writes "selectionStart-selectionEnd/scrollTop" of #t into #out after each key and click.
    private const string Report = """
        <p id=out></p>
        <script>
        var t = document.getElementById('t');
        function report() {
          document.getElementById('out').textContent = t.selectionStart + '-' + t.selectionEnd + '/' + t.scrollTop;
        }
        document.addEventListener('keyup', report);
        document.addEventListener('click', report);
        </script>
        """;

    private static async Task<string> Out(PageSession session) => (await session.QueryAsync("#out")).Single().Text;

    private static async Task<PageSession> Open(Pages files, string body, int width = 400, int height = 300)
    {
        var url = files.Write("textarea.html", Style + body);
        var session = new PageSession(new RenderOptions(new ViewportSize(width, height), 16));
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        return session;
    }

    [SpecFact]
    [Spec("html", Textarea, "15.5.16")]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-element-scrollheight", "7")]
    public async Task Scroll_metrics_count_every_line_and_scrollTop_clamps_to_them()
    {
        using var files = new Pages();
        await using var session = await Open(files, """
            <textarea id=t>1
            2
            3
            4
            5
            6</textarea><textarea id=n>a
            b
            </textarea><p id=out></p>
            <script>
            var t = document.getElementById('t');
            var n = document.getElementById('n');
            t.scrollTop = 1000;
            document.getElementById('out').textContent = [t.clientHeight, t.scrollHeight, t.scrollTop, n.scrollHeight].join(' ');
            </script>
            """);

        (await Out(session)).Should().Be("24 72 48 36", "six lines in two rows scroll by four, and a trailing line feed adds a line");
    }

    [SpecFact]
    [Spec("html", Textarea, "15.5.16")]
    public async Task Arrow_keys_keep_the_pen_column_across_soft_wrapped_lines()
    {
        // Six columns hold "aaaa " but not "aaaa bbbb": the lines are "aaaa ", "bbbb ", "cc" and "dddd".
        using var files = new Pages();
        await using var session = await Open(files, "<textarea id=t cols=6>aaaa bbbb cc\ndddd</textarea>" + Report
            + "<script>t.focus(); t.setSelectionRange(3, 3);</script>");

        await session.PressKeyAsync("ArrowDown");
        var second = await Out(session);
        await session.PressKeyAsync("ArrowDown");
        var shortLine = await Out(session);
        await session.PressKeyAsync("ArrowDown");
        var hardLine = await Out(session);
        await session.PressKeyAsync("ArrowUp", shift: true);

        second.Should().StartWith("8-8", "column 3 of the second visual line");
        shortLine.Should().StartWith("12-12", "the end of the shorter third line");
        hardLine.Should().StartWith("16-16", "column 3 again after the line feed");
        (await Out(session)).Should().StartWith("12-16", "Shift extends the selection up to the shorter line");
    }

    [SpecFact]
    [Spec("html", Textarea, "15.5.16")]
    public async Task Home_and_End_go_to_the_edges_of_the_visual_line()
    {
        using var files = new Pages();
        await using var session = await Open(files, "<textarea id=t cols=6>aaaa bbbb cccc</textarea>" + Report);
        await session.FocusAsync("#t");
        await session.PressKeyAsync("ArrowUp");

        await session.PressKeyAsync("Home");
        var start = await Out(session);
        await session.PressKeyAsync("End");
        var end = await Out(session);
        await session.PressKeyAsync("End");
        var again = await Out(session);
        await session.PressKeyAsync("Home");

        start.Should().StartWith("5-5");
        end.Should().StartWith("10-10", "the end of the soft-wrapped line");
        again.Should().StartWith("10-10", "the caret stays at the end of the earlier line");
        (await Out(session)).Should().StartWith("5-5", "Home goes to the start of the line the caret is on");
    }

    [SpecFact]
    [Spec("html", Textarea, "15.5.16")]
    public async Task Page_keys_move_by_the_visible_height_and_scroll_the_caret_into_view()
    {
        using var files = new Pages();
        await using var session = await Open(files, "<textarea id=t>l0\nl1\nl2\nl3\nl4\nl5\nl6\nl7</textarea>" + Report
            + "<script>t.focus(); t.setSelectionRange(0, 0);</script>");

        await session.PressKeyAsync("PageDown");
        var down = await Out(session);
        await session.PressKeyAsync("PageDown");
        var downAgain = await Out(session);
        await session.PressKeyAsync("PageUp");

        down.Should().Be("6-6/12", "two 12px lines down, with the caret's line scrolled into view");
        downAgain.Should().Be("12-12/36");
        (await Out(session)).Should().Be("6-6/24");
    }

    [SpecFact]
    [Spec("html", Textarea, "15.5.16")]
    public async Task Typing_scrolls_the_caret_into_view()
    {
        using var files = new Pages();
        await using var session = await Open(files, "<textarea id=t>1\n2\n3\n4\n5\n6</textarea>" + Report);
        await session.FocusAsync("#t");

        await session.TypeTextAsync("x");

        (await Out(session)).Should().Be("12-12/48");
    }

    [SpecFact]
    [Spec("html", Textarea, "15.5.16")]
    public async Task A_click_puts_the_caret_on_the_wrapped_and_scrolled_line_under_it()
    {
        // Lines "aaaa ", "bbbb ", "cccc " and "dddd", scrolled by two lines.
        using var files = new Pages();
        await using var session = await Open(files, "<textarea id=t cols=6>aaaa bbbb cccc dddd</textarea>" + Report
            + "<script>t.scrollTop = 24;</script>");

        (await session.ClickAsync(1, 6)).IsOk.Should().BeTrue();
        var top = await Out(session);
        (await session.ClickAsync(1, 18)).IsOk.Should().BeTrue();
        var bottom = await Out(session);
        (await session.ClickAsync(25, 18)).IsOk.Should().BeTrue();

        top.Should().Be("10-10/24");
        bottom.Should().Be("15-15/24");
        (await Out(session)).Should().Be("19-19/24", "past the end of the last line");
    }

    [SpecFact]
    [Spec("html", Textarea, "15.5.16")]
    [Spec("css-ui-4", "https://drafts.csswg.org/css-ui-4/#caret-color", "6.2")]
    public async Task The_caret_and_glyphs_paint_on_the_line_that_holds_them()
    {
        using var files = new Pages();
        await using var session = await Open(files, """
            <textarea id=t style="font-size:40px;line-height:50px;color:black;caret-color:rgb(255,0,0);width:200px;height:100px">a
            b</textarea>
            """, 300, 150);

        using var plain = await session.ExportFrameAsync(CancellationToken.None);
        await session.FocusAsync("#t");
        using var caretBelow = await session.ExportFrameAsync(CancellationToken.None);
        await session.PressKeyAsync("ArrowUp");
        using var caretAbove = await session.ExportFrameAsync(CancellationToken.None);

        Count(plain, 0, 50, Dark).Should().BeGreaterThan(20, "the first line draws 'a'");
        Count(plain, 50, 100, Dark).Should().BeGreaterThan(20, "the second line draws 'b'");
        Count(caretBelow, 50, 100, Red).Should().BeGreaterThan(20, "the caret ends the second line");
        Count(caretBelow, 0, 50, Red).Should().Be(0);
        Count(caretAbove, 0, 50, Red).Should().BeGreaterThan(20, "ArrowUp moves the caret to the first line");
        Count(caretAbove, 50, 100, Red).Should().Be(0);
    }

    [SpecFact]
    [Spec("html", Textarea, "15.5.16")]
    [Spec("css-pseudo-4", "https://drafts.csswg.org/css-pseudo-4/#selectordef-selection", "3.2")]
    public async Task A_selection_highlights_every_line_it_covers()
    {
        using var files = new Pages();
        await using var session = await Open(files, """
            <style>textarea::selection { background: rgb(0,0,255); }</style>
            <textarea id=t style="font-size:40px;line-height:50px;width:200px;height:150px">abc
            def
            ghi</textarea>
            <script>t = document.getElementById('t'); t.focus(); t.setSelectionRange(1, 6);</script>
            """, 300, 200);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        Count(frame, 0, 50, Blue).Should().BeGreaterThan(100, "'bc' on the first line");
        Count(frame, 50, 100, Blue).Should().BeGreaterThan(100, "'de' on the second line");
        Count(frame, 100, 150, Blue).Should().Be(0);
    }

    private static bool Dark(byte r, byte g, byte b) => r < 100 && g < 100 && b < 100;

    private static bool Red(byte r, byte g, byte b) => r > 200 && g < 80 && b < 80;

    private static bool Blue(byte r, byte g, byte b) => b > 150 && r < 120 && g < 120;

    private static int Count(RenderedBitmap frame, int top, int bottom, Func<byte, byte, byte, bool> matches)
    {
        var count = 0;
        for (var y = top; y < bottom; y++)
        {
            for (var x = 0; x < Math.Min(frame.Width, 200); x++)
            {
                var i = ((y * frame.Width) + x) * 4;
                if (matches(frame.Rgba[i], frame.Rgba[i + 1], frame.Rgba[i + 2]))
                {
                    count++;
                }
            }
        }

        return count;
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-textarea-" + Guid.NewGuid());

        public Pages() => System.IO.Directory.CreateDirectory(Directory);

        public string Write(string name, string html)
        {
            var path = Path.Combine(Directory, name);
            File.WriteAllText(path, "<!doctype html><html><head></head><body>" + html + "</body></html>");
            return new Uri(path).AbsoluteUri;
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
