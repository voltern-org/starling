// SPDX-License-Identifier: Apache-2.0
using Starling.Samples.AvaloniaBrowser;

namespace Starling.AvaloniaBrowser.Tests;

[TestClass]
public sealed class BrowserTabsTests
{
    [TestMethod]
    public async Task Named_targets_reuse_the_exact_live_tab_only_until_close()
    {
        await using var tabs = new BrowserTabs<MemoryStream>(() => new MemoryStream());
        var first = tabs.Active;
        var named = tabs.Open("report");
        Assert.AreNotSame(named, tabs.Open("Report"));
        Assert.AreNotSame(first, tabs.Open(null));
        tabs.Open("report");
        Assert.AreSame(named, tabs.Active);
        await tabs.CloseAsync(named);
        Assert.IsFalse(named.CanRead);
        Assert.AreNotSame(named, tabs.Open("report"));
    }

    [TestMethod]
    public async Task Cycling_wraps_and_closing_a_background_tab_keeps_the_active_page()
    {
        await using var tabs = new BrowserTabs<MemoryStream>(() => new MemoryStream());
        var first = tabs.Active;
        var middle = tabs.Open(null);
        var last = tabs.OpenBackground();
        Assert.AreSame(middle, tabs.Active);
        tabs.Cycle(1);
        Assert.AreSame(last, tabs.Active);
        tabs.Cycle(1);
        Assert.AreSame(first, tabs.Active);
        tabs.Cycle(-1);
        Assert.AreSame(last, tabs.Active);
        await tabs.CloseAsync(first);
        Assert.AreSame(last, tabs.Active);
        await tabs.CloseAsync(last);
        Assert.AreSame(middle, tabs.Active);
        Assert.IsTrue(tabs.HasSingleTab);
    }

    [TestMethod]
    public async Task Closing_the_selected_tab_moves_right_and_window_close_disposes_every_remaining_page()
    {
        var tabs = new BrowserTabs<MemoryStream>(() => new MemoryStream());
        var first = tabs.Active;
        var middle = tabs.Open(null);
        var last = tabs.Open(null);
        tabs.Select(middle);
        await tabs.CloseAsync(middle);
        Assert.AreSame(last, tabs.Active);
        Assert.IsTrue(first.CanRead);
        Assert.IsTrue(last.CanRead);
        await tabs.DisposeAsync();
        Assert.IsFalse(first.CanRead);
        Assert.IsFalse(last.CanRead);
    }
}
