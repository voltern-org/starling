// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>An element that leaves the document cancels its running CSS transitions, which fire their cancel
/// events at it.</summary>
[TestClass]
public sealed class RemovedElementAnimationEventTests
{
    [SpecFact]
    [Spec("css-transitions-1", "https://drafts.csswg.org/css-transitions-1/#transitioncancel", "6.1")]
    public async Task A_removed_element_fires_transitioncancel()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", """
            <title></title>
            <style>
              #box { width: 10px; height: 10px; transition: width 10s; }
              #box.wide { width: 100px; }
            </style>
            <div id=box></div>
            <script>
              var box = document.getElementById('box');
              var log = [];
              box.addEventListener('transitioncancel', e => log.push('transitioncancel ' + e.propertyName));
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 100);
        await session.NavigateLoadedAsync("javascript:void(box.className = 'wide')");
        await session.AdvanceAsync(clock, 100);
        await session.AdvanceAsync(clock, 100);

        await session.NavigateLoadedAsync("javascript:void(box.remove())");
        await session.AdvanceAsync(clock, 100);
        await session.AdvanceAsync(clock, 100);
        await session.NavigateLoadedAsync("javascript:void(document.title = log.sort().join(', '))");
        var state = await session.AdvanceAsync(clock, 100);

        state.Title.Should().Be("transitioncancel width");
    }
}
