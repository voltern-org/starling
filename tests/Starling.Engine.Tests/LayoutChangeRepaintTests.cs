// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Common.Image;

namespace Starling.Engine.Tests;

/// <summary>Every frame of a run of class changes that resize boxes, hover moves and selections equals a
/// full paint of the same state, in every kind of formatting context and paint context.</summary>
[TestClass]
public sealed class LayoutChangeRepaintTests
{
    // A click on an item toggles a class that grows it; the press also moves the selection.
    private const string Page = """
        <!doctype html><style>
        body { margin: 0; font: 16px/20px sans-serif; height: 900px }
        ul { margin: 0; padding: 8px; background-color: rgb(250, 250, 235) }
        li { min-height: 20px; color: rgb(1, 2, 3) }
        li:hover { background-color: rgb(230, 230, 250) }
        li.big { font-size: 24px; line-height: 30px; padding: 4px 6px; font-weight: bold }
        li.big span { color: rgb(200, 0, 0) }
        p { margin: 0 }
        {RULE}
        </style>
        {OPEN}<ul>{ITEMS}</ul><p>after the list</p>{CLOSE}
        <script>
        document.querySelector('ul').addEventListener('click', e => { const li = e.target.closest('li'); if (li) li.classList.toggle('big'); });
        {SCRIPT}
        </script>
        """;

    [TestMethod]
    [DataRow("block", "")]
    [DataRow("flex", "ul { display: flex; flex-wrap: wrap; gap: 4px } li { flex: 0 0 auto; width: 130px }")]
    [DataRow("grid", "ul { display: grid; grid-template-columns: 1fr 1fr; gap: 2px }")]
    [DataRow("table", "ul { display: table; border-collapse: collapse } li { display: table-row } li > span { display: table-cell; border: 1px solid rgb(0, 0, 0) }")]
    [DataRow("float", "li:nth-child(3n) { float: left; width: 90px; background-color: rgb(200, 240, 200) }")]
    [DataRow("inline", "li { display: inline; border: 1px solid rgb(0, 120, 0) }")]
    [DataRow("scrolled", "ul { height: 150px; overflow: auto }")]
    [DataRow("transformed", "ul { transform: rotate(3deg) translateX(10px) }")]
    [DataRow("clipped", "ul { height: 160px; overflow: hidden; border-radius: 20px }")]
    [DataRow("fixed", "ul { position: fixed; top: 20px; left: 20px; width: 220px }")]
    [DataRow("sticky", "li:nth-child(2) { position: sticky; top: 0; background-color: rgb(0, 0, 200) }")]
    [DataRow("relative", "li:nth-child(odd) { position: relative; left: 4px; top: 2px } li:nth-child(5) { position: absolute; right: 0; top: 40px; width: 70px }")]
    [DataRow("shadow", "li.big { box-shadow: 0 0 10px rgb(255, 0, 0); outline: 2px solid rgb(0, 0, 255) }")]
    [DataRow("top-layer", "dialog { margin: 0; padding: 0; border: 0 }", "<dialog id=top>", "</dialog>", "document.getElementById('top').showModal();")]
    [DataRow("editable", "ul { outline: none }", "<div contenteditable>", "</div>", "")]
    public async Task Frames_after_size_changing_class_changes_match_full_paints(string context, string rule, string open = "",
        string close = "", string script = "")
    {
        var items = new StringBuilder();
        for (var i = 0; i < 14; i++)
        {
            items.Append("<li>item number ").Append(i).Append(" <span>tail</span></li>");
        }

        var html = Page.Replace("{RULE}", rule, StringComparison.Ordinal).Replace("{OPEN}", open, StringComparison.Ordinal)
            .Replace("{CLOSE}", close, StringComparison.Ordinal).Replace("{ITEMS}", items.ToString(), StringComparison.Ordinal)
            .Replace("{SCRIPT}", script, StringComparison.Ordinal);
        var path = Path.Combine(Path.GetTempPath(), "starling-layout-repaint-" + Guid.NewGuid() + ".html");
        await File.WriteAllTextAsync(path, html);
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

        (string Name, Func<PageSession, Task> Input)[] steps =
        [
            ("click at y 50", target => target.ClickAsync(30, 50)),
            ("hover at y 60", target => target.MoveAsync(30, 60)),
            ("hover at y 110", target => target.MoveAsync(40, 110)),
            ("click at y 110", target => target.ClickAsync(40, 110)),
            ("press at y 30", target => target.MouseDownAsync(20, 30, MouseButton.Primary)),
            ("drag to y 140", target => target.MoveAsync(60, 140)),
            ("release at y 140", target => target.MouseUpAsync(60, 140, MouseButton.Primary)),
            ("scroll", target => context is "scrolled" ? target.ScrollAsync(40, 60, 0, 30) : target.ScrollToAsync(0, 25)),
            ("click at y 70", target => target.ClickAsync(50, 70)),
            ("shift-press at y 200", target => target.MouseDownAsync(30, 200, MouseButton.Primary, shift: true)),
            ("release at y 200", target => target.MouseUpAsync(30, 200, MouseButton.Primary, shift: true)),
            ("hover at y 200", target => target.MoveAsync(35, 200)),
            ("click at y 50 again", target => target.ClickAsync(30, 50)),
            ("click at y 90", target => target.ClickAsync(25, 90)),
            ("hover at y 250", target => target.MoveAsync(30, 250)),
        ];
        foreach (var (name, input) in steps)
        {
            await input(session);
            await input(reference);
            using var frame = await session.ExportFrameAsync(CancellationToken.None);
            await reference.SetDeviceScaleAsync(1);
            using var full = await reference.ExportFrameAsync(CancellationToken.None);
            frame.Rgba.Should().Equal(full.Rgba, $"the frame after '{name}' in the {context} row matches a full paint{Diff(frame, full)}");
        }
    }

    // Where the frames differ, for the failure message.
    private static string Diff(RenderedBitmap frame, RenderedBitmap full)
    {
        int left = int.MaxValue, top = int.MaxValue, right = -1, bottom = -1, count = 0;
        for (var i = 0; i < frame.Rgba.Length; i += 4)
        {
            if (!frame.Rgba.AsSpan(i, 4).SequenceEqual(full.Rgba.AsSpan(i, 4)))
            {
                var x = i / 4 % frame.Width;
                var y = i / 4 / frame.Width;
                count++;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x);
                bottom = Math.Max(bottom, y);
            }
        }

        return count == 0 ? "" : $" ({count} pixels differ in {left},{top} to {right},{bottom})";
    }
}
