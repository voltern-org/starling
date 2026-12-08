// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Dom.Events;
using Starling.Engine;
using Starling.Samples;

namespace Starling.E2E;

[TestClass]
public sealed class BrowserInputQueueTests
{
    [TestMethod]
    public async Task A_drag_and_shift_click_queued_while_a_frame_is_pending_select_across_paragraphs()
    {
        var url = new Uri(Path.Combine(AppContext.BaseDirectory, "testdata", "selection.html"));
        await using var page = new PageSession(new RenderOptions(new ViewportSize(700, 400), 16));
        (await page.NavigateAsync(url.AbsoluteUri)).IsOk.Should().BeTrue();

        var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<string>();
        var queue = new BrowserInputQueue(page, _ => frame.Task, errors.Add, CancellationToken.None);
        queue.Send(new BrowserInput.Press(70, 50, EventModifiers.None));
        queue.Send(new BrowserInput.Move(100, 50));
        queue.Send(new BrowserInput.Move(130, 102));
        queue.Send(new BrowserInput.Release(130, 102, EventModifiers.None));
        queue.Send(new BrowserInput.Press(325, 102, EventModifiers.Shift));
        queue.Send(new BrowserInput.Release(325, 102, EventModifiers.Shift));
        frame.SetResult();
        await queue.Drained;

        (await page.ClickAsync("#check")).IsOk.Should().BeTrue();
        errors.Should().BeEmpty();
        (await page.QueryAsync("#result")).Single().Text.Should().Be(
            "Cross-paragraph drag: PASS\nShift-click extension: PASS\nOne click per release: PASS");
    }
}
