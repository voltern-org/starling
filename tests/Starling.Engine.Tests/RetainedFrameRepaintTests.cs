// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A frame after a hover or class change that restyles paint alone equals a full paint of
/// the same state, whatever the changed style paints past its box.</summary>
[TestClass]
public sealed class RetainedFrameRepaintTests
{
    [TestMethod]
    [DataRow("li:hover { background-color: rgb(230, 230, 250); color: rgb(0, 0, 255) }")]
    [DataRow("li:hover { outline: 6px solid rgb(255, 0, 0); outline-offset: 4px }")]
    [DataRow("li:hover { box-shadow: 0 0 12px rgb(255, 0, 0) }")]
    [DataRow("li:hover { text-decoration-line: underline; visibility: visible }")]
    [DataRow("li { white-space: nowrap; width: 40px } li:hover { color: rgb(255, 0, 0) }")]
    [DataRow("li { position: relative } li:hover { z-index: 2; background-color: rgb(0, 160, 0); top: 0 }")]
    [DataRow("li:hover { opacity: 0.4 } li:hover span { color: rgb(255, 0, 0) }")]
    [DataRow("ul { transform: rotate(4deg) translateX(20px) } li:hover { background-color: rgb(250, 200, 0) }")]
    [DataRow("li:hover::before { content: '> ' } li:hover { color: rgb(0, 0, 255) }")]
    [DataRow("li:hover + li { background-color: rgb(200, 0, 200) }")]
    [DataRow("body { margin: 0 60px 60px 0; height: 150px; overflow: hidden } body:hover { background-color: rgb(0, 120, 200) }")]
    [DataRow("html { margin: 0 30px 30px 0 } body { margin: 0 40px 40px 0; height: 150px; overflow: hidden } body:hover { background-color: rgb(0, 120, 200) }")]
    [DataRow("li { font-size: 48px; line-height: 56px } ul { transform: rotate(7deg) } li:hover { color: rgb(200, 0, 0) }")]
    [DataRow("li { font-size: 48px; line-height: 56px } ul { transform: rotate(7deg) } li:hover { color: rgb(200, 0, 0) }", 1.5)]
    [DataRow("li { font-size: 48px; line-height: 56px } ul { transform: rotate(-11deg) } li:hover { color: rgb(200, 0, 0) }", 2.0)]
    [DataRow("li:hover { outline: 3px dashed rgb(255, 0, 0); background-color: rgb(250, 250, 0) }", 1.5)]
    [DataRow("@keyframes k { to { background-color: rgb(255, 255, 255) } } li:nth-child(5) { animation: k 1s linear infinite } li:hover { color: rgb(0, 0, 255) }")]
    [DataRow("@keyframes k { to { background-color: rgb(255, 255, 255) } } li:nth-child(5) { animation: k 1s linear infinite } li:hover { color: rgb(0, 0, 255) }", 1.0, 16)]
    [DataRow("li { transition: background-color 200ms linear } li:hover { background-color: rgb(250, 200, 0) }")]
    [DataRow("li { transition: background-color 200ms linear } li:hover { background-color: rgb(250, 200, 0) }", 1.0, 50)]
    [DataRow("@property --c { syntax: '<color>'; inherits: true; initial-value: rgb(0, 0, 0) } @keyframes c { to { --c: rgb(255, 0, 0) } } ul { animation: c 1s linear infinite } span { background-color: var(--c) } li:hover { color: rgb(0, 0, 255) }")]
    [DataRow("@property --c { syntax: '<color>'; inherits: true; initial-value: rgb(0, 0, 0) } @keyframes c { to { --c: rgb(255, 0, 0) } } ul { animation: c 1s linear infinite } span { background-color: var(--c) } li:hover { color: rgb(0, 0, 255) }", 1.0, 16)]
    [DataRow("li:hover { background-color: rgb(230, 230, 250); color: rgb(0, 0, 255) }", 1.0, 0, "dialog")]
    [DataRow("li:hover { outline: 6px solid rgb(255, 0, 0); outline-offset: 4px }", 1.5, 0, "dialog")]
    [DataRow("li:hover { box-shadow: 0 0 12px rgb(255, 0, 0) }", 1.0, 0, "popover")]
    [DataRow("li:hover { background-color: rgb(230, 230, 250); color: rgb(0, 0, 255) }", 1.0, 0, "over")]
    public async Task A_frame_after_a_hover_move_matches_a_full_paint(string rule, double scale = 1, int advanceMs = 0, string container = "")
    {
        var html = new StringBuilder("<!doctype html><style>body { margin: 0; font: 16px/20px sans-serif } ul { margin: 0; padding: 8px }")
            .Append("#over { inset: 40px auto auto 60px; margin: 0; width: 80px; height: 90px; background: rgb(200, 240, 200) }")
            .Append(rule).Append("</style>")
            .Append(container switch
            {
                "dialog" => "<dialog id=top>",
                "popover" => "<div id=top popover>",
                "over" => "<div id=over popover>over</div>",
                _ => "",
            })
            .Append("<ul>");
        for (var i = 0; i < 12; i++)
        {
            html.Append("<li>item number ").Append(i).Append(" <span>tail</span></li>");
        }

        var path = Path.Combine(Path.GetTempPath(), "starling-retained-repaint-" + Guid.NewGuid() + ".html");
        html.Append("</ul><p>after</p>").Append(container switch
        {
            "dialog" => "</dialog><script>document.getElementById('top').showModal()</script>",
            "popover" => "</div><script>document.getElementById('top').showPopover()</script>",
            "over" => "<script>document.getElementById('over').showPopover()</script>",
            _ => "",
        });
        await File.WriteAllTextAsync(path, html.ToString());
        var pageClock = new ManualPageClock();
        await using var session = new PageSession(pageClock, new RenderOptions(new ViewportSize(300, 300), 16) { DeviceScaleFactor = scale });
        try
        {
            (await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri)).IsOk.Should().BeTrue();
        }
        finally
        {
            File.Delete(path);
        }

        (await session.BitmapOutput.AcquireAsync()).Dispose();

        var root = (await session.LaidOutPageAsync()).Root;

        foreach (var y in new double[] { 30, 50, 70, 70, 150, 290, 30 })
        {
            await session.MoveAsync(20, y);
            if (advanceMs > 0)
            {
                await session.AdvanceAsync(pageClock, advanceMs);
            }

            using var frame = await session.ExportFrameAsync(CancellationToken.None);
            await session.SetDeviceScaleAsync(scale);
            using var full = await session.ExportFrameAsync(CancellationToken.None);
            frame.Rgba.Should().Equal(full.Rgba, $"the frame after hovering at y {y} matches a full paint");
        }

        if (container.Length > 0)
        {
            (await session.LaidOutPageAsync()).Root.Should().BeSameAs(root, "hovering in or beside the top layer keeps the retained tree");
        }
    }

    [TestMethod]
    [DataRow("li:hover { background-color: rgb(230, 230, 250) }")]
    [DataRow("li { position: relative; margin-top: -6px; background-color: rgb(240, 240, 200) } li:nth-child(odd) { z-index: 1 } li:hover { background-color: rgb(0, 160, 0) }")]
    [DataRow("ul { position: relative; z-index: 0 } li:nth-child(3n) { position: relative; z-index: -1; background-color: rgb(250, 0, 250); margin: -4px 0 } li:hover { color: rgb(255, 0, 0) }")]
    [DataRow("ul { border-radius: 30px; overflow: hidden; background-color: rgb(220, 220, 255) } li:hover { background-color: rgb(250, 200, 0) }")]
    [DataRow("ul { height: 120px; overflow: auto } li:hover { background-color: rgb(250, 200, 0) }", "scroll")]
    [DataRow("li:nth-child(2n) { transform: rotate(3deg) translateX(10px) } li:hover { background-color: rgb(0, 200, 200) }")]
    [DataRow("li:nth-child(4) { position: fixed; top: 100px; left: 120px; background-color: rgb(0, 0, 200) } li:hover { color: rgb(255, 0, 0) }", "page")]
    [DataRow("li:nth-child(4) { position: sticky; top: 0; background-color: rgb(0, 0, 200) } li:hover { color: rgb(255, 0, 0) }", "page")]
    [DataRow("li:hover { z-index: 3; position: relative; opacity: 0.5; background-color: rgb(250, 0, 0) }")]
    [DataRow("li { -webkit-background-clip: text; background-clip: text; background-image: linear-gradient(rgb(255, 0, 0), rgb(0, 0, 255)); color: transparent } li:hover { color: rgb(0, 0, 0) }")]
    [DataRow("li:nth-child(5) { mask-image: linear-gradient(black, transparent); background-color: rgb(0, 100, 0) } li:hover { background-color: rgb(250, 200, 0) }")]
    [DataRow("li:hover { background-color: rgb(230, 230, 250) }", "dialog")]
    public async Task Hover_moves_painted_in_a_row_match_full_paints(string rule, string twist = "")
    {
        var html = new StringBuilder("<!doctype html><style>body { margin: 0; font: 16px/20px sans-serif; height: 900px } ul { margin: 0; padding: 8px }")
            .Append(rule).Append("</style>").Append(twist == "dialog" ? "<dialog id=top>" : "").Append("<ul>");
        for (var i = 0; i < 16; i++)
        {
            html.Append("<li>item number ").Append(i).Append(" <span>tail</span></li>");
        }

        html.Append("</ul><p>after</p>").Append(twist == "dialog" ? "</dialog><script>document.getElementById('top').showModal()</script>" : "");
        var path = Path.Combine(Path.GetTempPath(), "starling-retained-sequence-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, html.ToString());
        await using var session = new PageSession(new RenderOptions(new ViewportSize(300, 300), 16));
        await using var reference = new PageSession(new RenderOptions(new ViewportSize(300, 300), 16));
        try
        {
            (await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri)).IsOk.Should().BeTrue();
            (await reference.NavigateLoadedAsync(new Uri(path).AbsoluteUri)).IsOk.Should().BeTrue();
        }
        finally
        {
            File.Delete(path);
        }

        (await session.BitmapOutput.AcquireAsync()).Dispose();

        var step = 0;
        foreach (var y in new double[] { 30, 250, 50, 290, 70, 130, 30, 210 })
        {
            if (step++ == 4)
            {
                await Scroll(session);
                await Scroll(reference);
            }

            await session.MoveAsync(20, y);
            await reference.MoveAsync(20, y);
            using var frame = await session.ExportFrameAsync(CancellationToken.None);
            await reference.SetDeviceScaleAsync(1);
            using var full = await reference.ExportFrameAsync(CancellationToken.None);
            frame.Rgba.Should().Equal(full.Rgba, $"the frame after hovering at y {y}, move {step}, matches a full paint");
        }

        Task Scroll(PageSession target) => twist switch
        {
            "scroll" => target.ScrollAsync(20, 40, 0, 30),
            "page" => target.ScrollToAsync(0, 60),
            _ => Task.CompletedTask,
        };
    }

    [Spec("css-backgrounds-3", "https://www.w3.org/TR/css-backgrounds-3/#body-background", "2.11.2")]
    [TestMethod]
    public async Task A_hovered_body_background_paints_the_whole_canvas()
    {
        var path = Path.Combine(Path.GetTempPath(), "starling-canvas-repaint-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, "<!doctype html><style>html, body { margin: 0; width: 60px; height: 40px } body:hover { background-color: rgb(255, 0, 0) } p { margin: 0; width: 20px; height: 20px; background-color: rgb(0, 0, 255) }</style><p></p>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));
        try
        {
            (await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri)).IsOk.Should().BeTrue();
        }
        finally
        {
            File.Delete(path);
        }

        (await session.BitmapOutput.AcquireAsync()).Dispose();

        await session.MoveAsync(150, 150);
        (await session.BitmapOutput.AcquireAsync()).Dispose();

        await session.MoveAsync(5, 5);
        using var frame = await session.ExportFrameAsync(CancellationToken.None);

        frame.GetPixel(150, 150).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255), "the background propagates to the whole canvas");
    }

    [Spec("html", "https://html.spec.whatwg.org/multipage/form-elements.html#the-select-element", "4.10.7")]
    [TestMethod]
    [DataRow(1.0, 10, "")]
    [DataRow(1.5, 10, "")]
    [DataRow(1.0, 240, "")]
    [DataRow(1.0, 10, "dialog")]
    [DataRow(1.0, 10, "animation")]
    [DataRow(1.0, 10, "transform")]
    [DataRow(1.0, 10, "opacity")]
    public async Task Opening_highlighting_and_closing_a_select_picker_match_full_paints(double scale, int top, string twist)
    {
        var html = new StringBuilder("<!doctype html><style>body { margin: 0; font: 16px/20px sans-serif }")
            .Append("#s { position: absolute; left: 30px; top: ").Append(top).Append("px; width: 120px }")
            .Append("li:nth-child(odd) { background-color: rgb(220, 240, 220) }")
            .Append("@keyframes k { to { background-color: rgb(0, 0, 255) } } @keyframes t { to { transform: translateX(200px) } }")
            .Append("@keyframes o { to { opacity: 0.2 } } #spin { width: 20px; height: 20px; background-color: rgb(200, 0, 0) }")
            .Append(twist switch
            {
                "animation" => "#spin { animation: k 1s linear infinite }",
                "transform" => "#spin { position: absolute; left: 0; top: 60px; animation: t 1s linear infinite }",
                "opacity" => "#spin { position: absolute; left: 60px; top: 50px; width: 100px; height: 60px; animation: o 1s linear infinite }",
                _ => "",
            })
            .Append("</style>")
            .Append(twist == "dialog" ? "<dialog id=top style='margin: 0; padding: 0; border: 0; inset: 0 auto auto 0; width: 300px; height: 300px'>" : "")
            .Append("<ul>");
        for (var i = 0; i < 12; i++)
        {
            html.Append("<li>row ").Append(i).Append("</li>");
        }

        html.Append("</ul>").Append(twist is "animation" or "transform" or "opacity" ? "<div id=spin></div>" : "")
            .Append("<select id=s>");
        for (var i = 0; i < 30; i++)
        {
            html.Append("<option").Append(i == 3 ? " disabled" : "").Append(">option ").Append(i).Append("</option>");
        }

        html.Append("</select>").Append(twist == "dialog" ? "</dialog><script>document.getElementById('top').showModal()</script>" : "");
        var path = Path.Combine(Path.GetTempPath(), "starling-picker-repaint-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, html.ToString());
        var pageClock = new ManualPageClock();
        await using var session = new PageSession(pageClock, new RenderOptions(new ViewportSize(300, 300), 16) { DeviceScaleFactor = scale });
        try
        {
            (await session.NavigateLoadedAsync(new Uri(path).AbsoluteUri)).IsOk.Should().BeTrue();
        }
        finally
        {
            File.Delete(path);
        }

        (await session.BitmapOutput.AcquireAsync()).Dispose();

        var below = top < 100;
        var row = below ? top + 40 : top - 40;
        var clock = 0L;
        var steps = new (string Name, Func<Task> Act)[]
        {
            ("a press opens", () => session.ClickAsync(60, top + 10)),
            ("ArrowDown highlights", () => session.PressKeyAsync("ArrowDown")),
            ("ArrowDown skips the disabled option", () => session.PressKeyAsync("ArrowDown")),
            ("End scrolls", () => session.PressKeyAsync("End")),
            ("Home scrolls back", () => session.PressKeyAsync("Home")),
            ("the pointer highlights", () => session.MoveAsync(60, row)),
            ("the wheel scrolls", () => session.ScrollAsync(60, row, 0, 60)),
            ("Escape closes", () => session.PressKeyAsync("Escape")),
            ("Space opens again", () => session.PressKeyAsync(" ")),
            ("a click chooses", async () => await session.ClickAsync(60, row)),
        };
        foreach (var (name, act) in steps)
        {
            await act();
            if (twist is "animation" or "transform" or "opacity")
            {
                clock += 16;
                await session.AdvanceAsync(pageClock, clock);
            }

            using var frame = await session.ExportFrameAsync(CancellationToken.None);
            await session.SetDeviceScaleAsync(scale);
            using var full = await session.ExportFrameAsync(CancellationToken.None);
            frame.Rgba.Should().Equal(full.Rgba, $"the frame after '{name}' matches a full paint");
        }
    }
}
