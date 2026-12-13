// SPDX-License-Identifier: Apache-2.0
using System.Text.Json;
using AwesomeAssertions;
using Starling.Common.Image;
using Starling.Bindings;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Verification;

namespace Starling.Engine.Tests;

/// <summary>Typing into a text control lays out only the control's text: every box keeps its object
/// and its frame, the tree matches a page that loads with the typed value, and the frame changes only
/// inside the control.</summary>
[TestClass]
public sealed class TextControlRelayoutTests
{
    private const string Style = """
        <style>
        body { margin: 0; font: 16px sans-serif }
        input, textarea { caret-color: transparent; outline: none }
        </style>
        """;

    [TestMethod]
    [DataRow("<textarea id=c rows=3 cols=12>one\ntwo</textarea><p>after</p>", "ab|Enter|wide wide wide")]
    [DataRow("<div style='display: flex'><input id=c value=one><p>after</p></div>", "ab|wide wide wide")]
    [DataRow("<div style='display: grid; grid-template-columns: auto 1fr'><input id=c value=one><p>after</p></div>", "ab|wide wide wide")]
    [DataRow("<table><tr><td><input id=c value=one></td><td>after</td></tr></table>", "ab|wide wide wide")]
    [DataRow("<div style='position: absolute; top: 80px; left: 10px'><input id=c value=one> after</div>", "ab|wide wide wide")]
    [DataRow("<div style='float: left'><input id=c value=one></div><p>after</p>", "ab|wide wide wide")]
    [DataRow("<p><label>Name <input id=c value=one> after</label></p>", "ab|wide wide wide")]
    [DataRow("<input id=c value=one style='display: block'><p>after</p>", "ab|wide wide wide")]
    [DataRow("<p><input id=c type=password value=one> after</p>", "ab|wide wide wide")]
    [DataRow("<p><input id=c size=3 value=one> after</p>", "ab|wide wide wide")]
    [DataRow("<p><input id=c placeholder=hint value=x> after</p>", "ab|wide wide wide")]
    [DataRow("<p><input id=c placeholder=hint> after</p>", "a")]
    [DataRow("<p><input id=c placeholder=hint value=a> after</p>", "Backspace")]
    [DataRow("<input id=c placeholder=hint style='display: block'><p>after</p>", "a|Backspace|b")]
    [DataRow("<style>::placeholder { font-size: 22px; color: green; text-transform: uppercase }</style><p><input id=c placeholder='a  hint' value=a> after</p>", "Backspace")]
    [DataRow("<style>::placeholder { font-size: 40px }</style><p style='margin-top: 40px'><input id=c placeholder=Hint value=a> after</p>", "Backspace")]
    [DataRow("<textarea id=c rows=3 cols=12 placeholder=hint></textarea><p>after</p>", "a")]
    [DataRow("<textarea id=c rows=3 cols=12 placeholder='two&#10;lines'>a</textarea><p>after</p>", "Backspace")]
    [DataRow("<textarea id=c style='field-sizing: content'>a much longer line\nab</textarea><p>after</p>", "c|Backspace|d")]
    [DataRow("<p><input id=c style='field-sizing: content; width: 80px' value=a> after</p>", "bc")]
    [DataRow("<p>behind</p><dialog id=d><input id=c value=one><p>after</p></dialog><script>document.getElementById('d').showModal()</script>", "ab|wide wide wide")]
    [DataRow("<p>behind</p><div id=d popover><textarea id=c rows=3 cols=12>one</textarea> after</div><script>document.getElementById('d').showPopover()</script>", "ab|Enter|wide wide wide")]
    public async Task Typing_changes_only_the_control_and_matches_a_page_loaded_with_the_value(string markup, string keys)
    {
        await using var typed = await Open(markup, "c.focus(); c.setSelectionRange(c.value.length, c.value.length);");
        using var before = await typed.ExportFrameAsync(CancellationToken.None);
        var page = await typed.PageAsync();
        var boxes = Boxes(page.Root);
        var control = Control(page);

        foreach (var key in keys.Split('|'))
        {
            await (key is "Enter" or "Backspace" ? typed.PressKeyAsync(key) : typed.TypeTextAsync(key));
        }

        using var after = await typed.ExportFrameAsync(CancellationToken.None);
        var typedPage = await typed.LaidOutPageAsync();
        var value = (await typed.QueryAsync("#c")).Single().Value!;

        await using var loaded = await Open(markup,
            $"c.value = {JsonSerializer.Serialize(value)}; c.focus(); c.setSelectionRange(c.value.length, c.value.length); c.scrollTop = 1e6;");
        using var reference = await loaded.ExportFrameAsync(CancellationToken.None);
        var loadedPage = await loaded.LaidOutPageAsync();

        typedPage.Root.Should().BeSameAs(page.Root, "the first key after load lays out only the control");
        var now = Boxes(typedPage.Root);
        now.Select(b => b.Box).Where(b => !IsControlRun(b, control)).Should().Equal(
            boxes.Select(b => b.Box).Where(b => !IsControlRun(b, control)), ReferenceEquals,
            "every box but the control's text run, which swaps between value and placeholder, stays the same object");
        now.Where(b => !Inside(b.Box, control)).Select(b => b.Frame)
            .Should().Equal(boxes.Where(b => !Inside(b.Box, control)).Select(b => b.Frame), "no box outside the control moves");
        LayoutVerifier.FindFirstDivergence(loadedPage.Root, typedPage.Root).Should().BeNull();
        after.Rgba.Should().Equal(reference.Rgba, "the frame matches the page loaded with the value");
        ChangedOutside(before, after, ControlRect(page, control)).Should().Be(0, "the frame changes only inside the control");
    }

    [TestMethod]
    [DataRow("<style>input:invalid + p { margin-top: 40px }</style><input id=c required><p>after</p>")]
    [DataRow("<style>input:placeholder-shown { width: 50px }</style><p><input id=c placeholder=hint> after</p>")]
    [DataRow("<p><input id=c style='width: max-content'> after</p>")]
    [DataRow("<p><input id=c style='field-sizing: content'> after</p>")]
    [DataRow("<p><input id=c style='field-sizing: content' placeholder='a long hint'> after</p>")]
    [DataRow("<p><input id=c style='field-sizing: content; display: block'> after</p>")]
    [DataRow("<textarea id=c style='field-sizing: content'></textarea><p>after</p>")]
    [DataRow("<div style='display: flex'><textarea id=c style='field-sizing: content' placeholder=hint></textarea><p>after</p></div>")]
    public async Task Typing_that_changes_more_than_the_control_text_matches_a_page_loaded_with_the_value(string markup)
    {
        await using var typed = await Open(markup, "c.focus();");
        (await typed.BitmapOutput.AcquireAsync()).Dispose();

        await typed.TypeTextAsync("ab");
        using var after = await typed.ExportFrameAsync(CancellationToken.None);
        var typedPage = await typed.LaidOutPageAsync();

        await using var loaded = await Open(markup, "c.value = 'ab'; c.focus(); c.setSelectionRange(2, 2);");
        using var reference = await loaded.ExportFrameAsync(CancellationToken.None);
        LayoutVerifier.FindFirstDivergence((await loaded.LaidOutPageAsync()).Root, typedPage.Root).Should().BeNull();
        after.Rgba.Should().Equal(reference.Rgba);
    }

    [TestMethod]
    [DataRow("<textarea id=c rows=3 cols=12>one\ntwo</textarea>", "type", 1d)]
    [DataRow("<textarea id=c rows=3 cols=12>one\ntwo</textarea>", "caret", 2d)]
    [DataRow("<textarea id=c rows=3 cols=12>one\ntwo</textarea>", "select", 1.5d)]
    [DataRow("<input id=c value=one style='border: 0; padding: 0'>", "type", 1.5d)]
    [DataRow("<input id=c value=one style='border-radius: 6px; box-shadow: 0 0 6px red'>", "select", 1d)]
    [DataRow("<input id=c type=password value=one>", "caret", 2d)]
    [DataRow("<div style='transform: rotate(3deg); margin: 10px'><input id=c value=one></div>", "type", 1d)]
    [DataRow("<textarea id=c rows=3 cols=12 style='margin: 45px 0 0 77.3px'>one\ntwo</textarea>", "caret", 2d)]
    [DataRow("<textarea id=c rows=3 cols=12 style='margin: 45px 0 0 77.3px'>one\ntwo</textarea>", "type", 1.5d)]
    [DataRow("<input id=c value=one style='margin: 41.6px 0 0 93.7px'>", "type", 1d)]
    [DataRow("<div style='transform: rotate(3deg); margin: 50px 0 0 90px'><input id=c value=one></div>", "type", 1d)]
    [DataRow("<div style='transform: rotate(3deg); margin: 50px 0 0 90px'><input id=c value=one></div>", "select", 2d)]
    [DataRow("<textarea id=c rows=5 cols=12 style='line-height: 0.6'>a\nbb\nccc\ndd\ne</textarea>", "up", 1.5d)]
    [DataRow("<textarea id=c rows=5 cols=12 style='line-height: 3'>a\nbb\nccc\ndd\ne</textarea>", "select up", 1d)]
    [DataRow("<textarea id=c rows=6 cols=12>a\nbb\nccc\ndd\ne</textarea>", "start", 2d)]
    [DataRow("<input id=c value=one oninput=\"document.getElementById('o').textContent = this.value\"><i id=o></i>", "type", 1d)]
    [DataRow("<div style='filter: blur(1px)'><input id=c value=one></div>", "type", 1d)]
    [DataRow("<div style='position: fixed; top: 60px; left: 40px'><input id=c value=one></div>", "type", 1d)]
    [DataRow("<dialog id=d><input id=c value=one></dialog><script>document.getElementById('d').showModal()</script>", "type", 1.5d)]
    [DataRow("<dialog id=d><textarea id=c rows=3 cols=12>one\ntwo</textarea></dialog><script>document.getElementById('d').showModal()</script>", "select up", 1d)]
    [DataRow("<input id=c value=one style='box-shadow: 0 0 0 40px rgba(0, 0, 255, 0.3)'><input value=two>", "select", 1d)]
    public async Task A_frame_after_typing_or_moving_the_caret_matches_a_full_paint(string control, string action, double scale)
    {
        await using var session = await Open(
            "<style>body { background: linear-gradient(90deg, #fff, #9cf) } input, textarea { caret-color: auto; outline: 2px solid blue }</style>"
            + "<p>before</p>" + control + "<p>after</p><div style='height: 400px'></div>",
            "c.focus(); c.setSelectionRange(c.value.length, c.value.length);");
        await session.SetDeviceScaleAsync(scale);
        await session.ScrollToAsync(0, 7);
        using var before = await session.ExportFrameAsync(CancellationToken.None);

        switch (action)
        {
            case "type":
                await session.TypeTextAsync("ab");
                break;
            case "caret":
                await session.PressKeyAsync("ArrowLeft");
                break;
            case "up":
                await session.PressKeyAsync("ArrowUp");
                break;
            case "select up":
                await session.PressKeyAsync("ArrowUp", shift: true);
                break;
            case "start":
                for (var line = 0; line < 4; line++)
                {
                    await session.PressKeyAsync("ArrowUp");
                }

                break;
            default:
                await session.PressKeyAsync("ArrowLeft", shift: true);
                break;
        }

        using var after = await session.ExportFrameAsync(CancellationToken.None);
        await session.SetDeviceScaleAsync(scale);
        using var full = await session.ExportFrameAsync(CancellationToken.None);

        after.Rgba.Should().NotEqual(before.Rgba, "the change shows");
        after.Rgba.Should().Equal(full.Rgba, "the frame matches a full paint of the same state");
    }

    [TestMethod]
    public async Task A_script_reading_geometry_on_input_sees_the_typed_value_laid_out()
    {
        await using var session = await Open("""
            <textarea id=c rows=2 cols=12>one</textarea><i id=out></i>
            <script>
            c.addEventListener('input', function () { document.getElementById('out').textContent = c.scrollHeight; });
            </script>
            """, "c.focus(); c.setSelectionRange(3, 3);");

        await session.PressKeyAsync("Enter");
        await session.PressKeyAsync("Enter");
        var typed = (await session.QueryAsync("#out")).Single().Text;

        await using var loaded = await Open("<textarea id=c rows=2 cols=12>one\n\n</textarea><i id=out></i>",
            "document.getElementById('out').textContent = c.scrollHeight;");
        typed.Should().Be((await loaded.QueryAsync("#out")).Single().Text, "the script reads the height of three lines");
    }

    private static async Task<PageSession> Open(string markup, string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "starling-control-relayout-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path,
            "<!doctype html><html><body>" + Style + markup + "<script>var c = document.getElementById('c'); " + script + "</script></body></html>");
        var session = new PageSession(new RenderOptions(new ViewportSize(400, 200), 16));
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

    private static bool IsControlRun(Box box, Box control) => box is TextBox && Inside(box, control);

    private static Box Control(LaidOutPage page)
    {
        var element = page.Document.GetElementById("c")!;
        return Boxes(page.Root).Select(b => b.Box).First(b => ReferenceEquals(b.Element, element));
    }

    private static List<(Box Box, Rect Frame)> Boxes(Box root)
    {
        var boxes = new List<(Box, Rect)>();
        Walk(root);
        return boxes;

        void Walk(Box box)
        {
            boxes.Add((box, box.Frame));
            foreach (var child in box.Children)
            {
                Walk(child);
            }
        }
    }

    private static bool Inside(Box box, Box control)
    {
        for (var b = box.Parent; b is not null; b = b.Parent)
        {
            if (ReferenceEquals(b, control))
            {
                return true;
            }
        }

        return false;
    }

    private static ViewportRect ControlRect(LaidOutPage page, Box control)
        => new BoxGeometry(page.ScrollState).ToViewport(control, new Rect(0, 0, control.Frame.Width, control.Frame.Height));

    private static int ChangedOutside(RenderedBitmap before, RenderedBitmap after, ViewportRect control)
    {
        var changed = 0;
        for (var y = 0; y < before.Height; y++)
        {
            for (var x = 0; x < before.Width; x++)
            {
                var inside = x >= Math.Floor(control.X) && x < Math.Ceiling(control.X + control.Width)
                    && y >= Math.Floor(control.Y) && y < Math.Ceiling(control.Y + control.Height);
                if (!inside && before.GetPixel(x, y) != after.GetPixel(x, y))
                {
                    changed++;
                }
            }
        }

        return changed;
    }
}
