// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;

namespace Starling.Engine.Tests;

[TestClass]
public sealed class PageSessionStorageTests
{
    [TestMethod]
    public async Task Each_storage_area_lists_its_items_in_key_order()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", """
            <script>
            localStorage.setItem('b', '2');
            localStorage.setItem('a', '1');
            localStorage.setItem('b', 'changed');
            sessionStorage.setItem('tab', 'one');
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        var local = await session.GetLocalStorageAsync();
        var tab = await session.GetSessionStorageAsync();

        local.Should().Equal(new PageStorageItem("b", "changed"), new PageStorageItem("a", "1"));
        tab.Should().Equal(new PageStorageItem("tab", "one"));
    }

    [TestMethod]
    public async Task A_write_after_the_load_is_listed()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<button id=save onclick=\"localStorage.setItem('saved', 'yes')\">Save</button>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        var before = await session.GetLocalStorageAsync();

        (await session.ClickAsync("#save")).IsOk.Should().BeTrue();
        var after = await session.GetLocalStorageAsync();

        before.Should().BeEmpty();
        after.Should().Equal(new PageStorageItem("saved", "yes"));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("<script>;</script>")]
    public async Task A_later_document_lists_what_an_earlier_document_of_its_origin_wrote(string script)
    {
        using var server = RoutedHttpServer.Start();
        var writer = server.Page("/writer", "<script>localStorage.setItem('kept', 'local'); sessionStorage.setItem('kept', 'session')</script>");
        var reader = server.Page("/reader", "<p>reader</p>" + script);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(writer)).IsOk.Should().BeTrue();
        (await session.NavigateLoadedAsync(reader)).IsOk.Should().BeTrue();

        var local = await session.GetLocalStorageAsync();
        var tab = await session.GetSessionStorageAsync();

        local.Should().Equal(new PageStorageItem("kept", "local"));
        tab.Should().Equal(new PageStorageItem("kept", "session"));
    }

    [TestMethod]
    public async Task A_page_lists_only_the_items_of_its_own_origin()
    {
        using var first = RoutedHttpServer.Start();
        using var second = RoutedHttpServer.Start();
        var writer = first.Page("/page", "<script>localStorage.setItem('first', '1'); sessionStorage.setItem('first', '1')</script>");
        var other = second.Page("/page", "<script>localStorage.setItem('second', '2')</script>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(writer)).IsOk.Should().BeTrue();
        (await session.NavigateLoadedAsync(other)).IsOk.Should().BeTrue();

        var local = await session.GetLocalStorageAsync();
        var tab = await session.GetSessionStorageAsync();

        local.Should().Equal(new PageStorageItem("second", "2"));
        tab.Should().BeEmpty();
    }

    [TestMethod]
    public async Task A_page_without_a_storage_key_lists_only_its_own_items()
    {
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync("about:blank")).IsOk.Should().BeTrue();
        (await session.NavigateLoadedAsync("javascript:void(localStorage.setItem('blank', 'first'))")).IsOk.Should().BeTrue();
        await session.AdvanceAsync();
        var first = await session.GetLocalStorageAsync();

        (await session.NavigateLoadedAsync("about:blank")).IsOk.Should().BeTrue();
        var second = await session.GetLocalStorageAsync();

        first.Should().Equal(new PageStorageItem("blank", "first"));
        second.Should().BeEmpty();
    }

    [TestMethod]
    public async Task Reading_storage_before_a_load_throws()
    {
        await using var session = new PageSession();

        var local = () => session.GetLocalStorageAsync();
        var tab = () => session.GetSessionStorageAsync();

        await local.Should().ThrowExactlyAsync<NoPageLoadedException>();
        await tab.Should().ThrowExactlyAsync<NoPageLoadedException>();
    }
}
