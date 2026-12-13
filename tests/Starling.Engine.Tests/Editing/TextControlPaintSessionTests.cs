// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>The caret and selection of text controls in painted frames, and clicks that place the caret.</summary>
[TestClass]
public sealed class TextControlPaintSessionTests
{
    // The control sits at the viewport's top left with no border or padding, so its text starts at x = 0.
    // #target holds text in the same font for measuring.
    private const string Base = """
        <style>
        body { margin: 0 }
        input, textarea, #target { font: 20px monospace; color: black }
        input, textarea { display: block; border: 0; padding: 0; margin: 0; outline: none; width: 200px; height: 30px; caret-color: rgb(255, 0, 0) }
        ::selection { background: rgb(0, 160, 0) }
        #target { position: absolute; top: 60px; left: 0 }
        #out { display: none }
        </style>
        <i id=out></i>
        <script>
        function width(n) {
          var t = document.getElementById('target').firstChild;
          var r = document.createRange();
          r.setStart(t, 0);
          r.setEnd(t, n);
          return Math.round(r.getBoundingClientRect().width);
        }
        </script>
        """;

    [SpecFact]
    [Spec("css-ui-4", "https://drafts.csswg.org/css-ui-4/#caret-color", "6.2")]
    public async Task A_focused_input_paints_its_caret_after_the_typed_text()
    {
        var clock = new ManualPageClock();
        await using var session = await Open(Base + """
            <input id=field><span id=target>abc</span>
            <script>document.addEventListener('keyup', function () { document.getElementById('out').textContent = width(3); });</script>
            """, clock);
        await session.AdvanceAsync(clock, 1_000_000);
        await session.ClickAsync("#field");
        await session.TypeTextAsync("abc");
        var caretX = await Out(session);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        Count(frame, caretX - 1, caretX + 1, 0, 30, IsRed).Should().BeGreaterThanOrEqualTo(10);
        Count(frame, 0, caretX - 3, 0, 30, IsRed).Should().Be(0);
    }

    [SpecFact]
    [Spec("css-ui-4", "https://drafts.csswg.org/css-ui-4/#caret-color", "6.2")]
    public async Task An_empty_focused_textarea_paints_its_caret_at_the_content_start()
    {
        var clock = new ManualPageClock();
        await using var session = await Open(Base + "<textarea id=field></textarea>", clock);
        await session.AdvanceAsync(clock, 1_000_000);
        await session.ClickAsync("#field");

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        Count(frame, 0, 2, 0, 30, IsRed).Should().BeGreaterThanOrEqualTo(10);
    }

    [SpecFact]
    [Spec("css-pseudo-4", "https://drafts.csswg.org/css-pseudo-4/#highlight-styling", "3.4")]
    public async Task The_selection_of_a_focused_input_is_highlighted_and_hidden_once_it_blurs()
    {
        await using var session = await Open(Base + """
            <input id=field value=abcdef><input id=other style='margin-top: 10px'><span id=target>abcdef</span>
            <script>
            var field = document.getElementById('field');
            field.focus();
            field.setSelectionRange(1, 3);
            document.getElementById('out').textContent = width(1) + ',' + width(3);
            </script>
            """);
        var bounds = (await session.QueryAsync("#out")).Single().Text.Split(',').Select(v => int.Parse(v, CultureInfo.InvariantCulture)).ToArray();

        using (var focused = await session.ExportFrameAsync(CancellationToken.None))
        {
            focused.GetPixel((bounds[0] + bounds[1]) / 2, 4).Should().Be(((byte)0, (byte)160, (byte)0, (byte)255));
            focused.GetPixel(bounds[1] + 10, 4).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
        }

        await session.FocusAsync("#other");
        using var blurred = await session.ExportFrameAsync(CancellationToken.None);
        blurred.GetPixel((bounds[0] + bounds[1]) / 2, 4).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#the-input-element", "4.10.5")]
    public async Task Typing_past_the_end_of_a_narrow_input_scrolls_its_text_to_keep_the_caret_visible()
    {
        var clock = new ManualPageClock();
        await using var session = await Open(Base + """
            <input id=field style='width: 60px; overflow: hidden'><span id=target>a</span>
            """, clock);
        await session.AdvanceAsync(clock, 1_000_000);
        await session.ClickAsync("#field");
        await session.TypeTextAsync("abcdefghijkl");

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        Count(frame, 0, 59, 0, 30, IsRed).Should().BeGreaterThanOrEqualTo(10, "the caret stays inside the control");
        Count(frame, 60, 299, 0, 30, IsDark).Should().Be(0, "text past the content box is clipped");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#the-input-element", "4.10.5")]
    public async Task A_click_in_a_text_control_puts_the_caret_at_the_character_under_the_pointer()
    {
        await using var session = await Open(Base + """
            <input id=field value=abcdef><span id=target>abcdef</span>
            <script>
            document.addEventListener('mouseup', function () {
              var field = document.getElementById('field');
              document.getElementById('out').textContent = field.selectionStart + ',' + field.selectionEnd + ',' + width(1);
            });
            </script>
            """);
        await session.ClickAsync(1, 10);
        var charWidth = int.Parse((await session.QueryAsync("#out")).Single().Text.Split(',')[2], CultureInfo.InvariantCulture);

        await session.ClickAsync(charWidth * 2 + charWidth / 3, 10);

        (await session.QueryAsync("#out")).Single().Text.Should().StartWith("2,2,");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#password-state-(type=password)", "4.10.5.1.6")]
    public async Task A_password_input_paints_and_places_its_caret_on_mask_characters_while_its_value_stays_real()
    {
        var clock = new ManualPageClock();
        await using var session = await Open(Base + """
            <style>.serif, #target.serif { font-family: serif }</style>
            <input id=field type=password class=serif><input id=shown class=serif value="•••">
            <span id=target class=serif>•••</span>
            <script>document.addEventListener('keyup', function () { document.getElementById('out').textContent = width(3); });</script>
            """, clock);
        await session.AdvanceAsync(clock, 1_000_000);
        await session.ClickAsync("#field");
        await session.TypeTextAsync("WWW");
        var caretX = await Out(session);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        (await session.QueryAsync("#field")).Single().Value.Should().Be("WWW");
        Count(frame, caretX - 1, caretX + 1, 0, 30, IsRed).Should().BeGreaterThanOrEqualTo(10, "the caret follows the masks");
        Count(frame, caretX + 3, 200, 0, 30, IsRed).Should().Be(0);
        Count(frame, 0, caretX - 2, 0, 30, IsDark).Should().Be(Count(frame, 0, caretX - 2, 30, 60, IsDark),
            "the field draws the same bullets as an input showing them");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/input.html#password-state-(type=password)", "4.10.5.1.6")]
    public async Task A_password_input_masks_a_surrogate_pair_with_one_character()
    {
        var clock = new ManualPageClock();
        await using var session = await Open(Base + """
            <style>.serif, #target.serif { font-family: serif }</style>
            <input id=field type=password class=serif><input id=shown class=serif value="•••">
            <span id=target class=serif>•••</span>
            <script>document.addEventListener('keyup', function () { document.getElementById('out').textContent = width(3); });</script>
            """, clock);
        await session.AdvanceAsync(clock, 1_000_000);
        await session.ClickAsync("#field");
        await session.TypeTextAsync("W\U0001F600W");
        var caretX = await Out(session);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        (await session.QueryAsync("#field")).Single().Value.Should().Be("W\U0001F600W");
        Count(frame, caretX - 1, caretX + 1, 0, 30, IsRed).Should().BeGreaterThanOrEqualTo(10, "the caret follows three masks");
        Count(frame, 0, caretX - 2, 0, 30, IsDark).Should().Be(Count(frame, 0, caretX - 2, 30, 60, IsDark),
            "the field draws three bullets");
    }

    [SpecFact]
    [Spec("css-overflow-3", "https://drafts.csswg.org/css-overflow-3/#overflow-control", "3")]
    public async Task An_unfocused_input_clips_its_value_to_the_content_box_from_the_start()
    {
        await using var session = await Open(Base + """
            <input id=field style="width: 60px" value="abcdefghijklmnopqrstuvwxyz">
            """);

        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        Count(frame, 0, 12, 0, 30, IsDark).Should().BePositive("the value shows from its start");
        Count(frame, 62, 299, 0, 30, IsDark).Should().Be(0, "no text paints past the content box");
    }

    private static bool IsRed((byte R, byte G, byte B, byte A) p) => p.R > 200 && p.G < 80 && p.B < 80;

    private static bool IsDark((byte R, byte G, byte B, byte A) p) => p.R < 100 && p.G < 100 && p.B < 100;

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

    private static async Task<int> Out(PageSession session)
        => int.Parse((await session.QueryAsync("#out")).Single().Text, CultureInfo.InvariantCulture);

    private static async Task<PageSession> Open(string body, ManualPageClock? clock = null)
    {
        var path = Path.Combine(Path.GetTempPath(), "starling-control-paint-" + Guid.NewGuid() + ".html");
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
