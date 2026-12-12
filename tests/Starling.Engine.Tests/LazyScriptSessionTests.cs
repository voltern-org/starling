// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Dom;
using Starling.Html;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>
/// A page without script opens without a script realm. Each test runs twice: on such a page, and on the same page
/// with an inert script, which opens with a realm. The host must see the same outcome from both.
/// </summary>
[TestClass]
public sealed class LazyScriptSessionTests
{
    private const string Html = "https://html.spec.whatwg.org/multipage/";
    private const string Inert = "<script>;</script>";

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "browsing-the-web.html#navigate-to-a-javascript:-url", "7.4.2.3.3")]
    public async Task A_host_javascript_navigation_runs_in_the_shown_document(string script)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<title>before</title>" + script);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        var run = await session.NavigateLoadedAsync("javascript:void(document.title = 'ran ' + document.readyState)");
        var state = await session.AdvanceAsync();

        run.IsOk.Should().BeTrue(run.IsErr ? run.Error.Message : "");
        state.Title.Should().Be("ran complete");
        state.Url.Should().Be(page);
        state.History.Should().Equal(page);
    }

    [SpecFact]
    [Spec("html", Html + "browsing-the-web.html#navigate-to-a-javascript:-url", "7.4.2.3.3")]
    public async Task A_host_javascript_navigation_runs_in_a_host_about_blank_page()
    {
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync("about:blank")).IsOk.Should().BeTrue();

        (await session.NavigateLoadedAsync("javascript:void(document.title = location.href)")).IsOk.Should().BeTrue();
        var state = await session.AdvanceAsync();

        state.Title.Should().Be("about:blank");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "parsing.html#the-end", "13.2.7")]
    public async Task Script_that_reaches_a_loaded_page_sees_no_load_event_again(string script)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<title>start</title>" + script);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        await session.NavigateLoadedAsync("javascript:void(['DOMContentLoaded', 'load', 'pageshow'].forEach(t => addEventListener(t, () => document.title += ' ' + t)))");
        await session.AdvanceAsync(clock, 100);
        var state = await session.AdvanceAsync(clock, 2000);

        state.Title.Should().Be("start");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "browsing-the-web.html#navigate-to-a-javascript:-url", "7.4.2.3.3")]
    public async Task Script_sees_the_scroll_focus_and_values_the_host_set_before_it(string script)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<title></title><input id=field><div style='height: 3000px'></div>" + script);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        await session.FocusAsync("#field");
        await session.TypeTextAsync("hi");
        await session.ScrollToAsync(0, 700);

        await session.NavigateLoadedAsync("javascript:void(document.title = [scrollY, document.activeElement.id, field.value, field.selectionStart].join(' '))");
        var state = await session.AdvanceAsync();

        state.Title.Should().Be("700 field hi 2");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "browsing-the-web.html#navigate-fragid", "7.4.2.3.3")]
    public async Task Script_sees_the_history_and_visibility_the_host_changed_before_it(string script)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<title></title><p id=part>part</p>" + script);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        (await session.NavigateLoadedAsync(page + "#part")).IsOk.Should().BeTrue();
        await session.SetVisibilityAsync(PageVisibility.Hidden);

        await session.NavigateLoadedAsync("javascript:void(document.title = [location.hash, history.length, navigation.entries().length, document.visibilityState, document.querySelector(':target')?.id].join(' '))");
        var state = await session.AdvanceAsync();

        state.Title.Should().Be("#part 2 2 hidden part");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "semantics.html#shared-declarative-refresh-steps", "4.2.5.3")]
    public async Task A_pending_refresh_navigates_once_and_fires_navigate_in_script_that_came_later(string script)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<title></title><meta http-equiv=refresh content='10; url=/next'>" + script);
        server.Page("/next", "<title></title><script>document.title = sessionStorage.seen</script>");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 1000);

        await session.NavigateLoadedAsync("javascript:void(navigation.onnavigate = e => sessionStorage.seen = (sessionStorage.seen || '') + e.navigationType)");
        PageState state = await session.AdvanceAsync(clock, 1500);
        for (var time = 2000L; time <= 12000; time += 500)
        {
            state = await session.AdvanceAsync(clock, time);
        }

        state.Url.Should().Be(server.Url("/next"));
        state.Title.Should().Be("replace");
        server.Hits("/next").Should().Be(1);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "links.html#following-hyperlinks-2", "4.6.4")]
    public async Task A_link_followed_after_script_arrived_loads_once_and_fires_navigate(string script)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<title></title><a id=go href=/next>go</a>" + script);
        server.Page("/next", "<title></title><script>document.title = sessionStorage.seen</script>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        await session.NavigateLoadedAsync("javascript:void(navigation.onnavigate = e => sessionStorage.seen = (sessionStorage.seen || '') + e.navigationType)");
        await session.AdvanceAsync();

        var state = (await session.ClickAsync("#go")).Value;

        state.Url.Should().Be(server.Url("/next"));
        state.Title.Should().Be("push");
        server.Hits("/next").Should().Be(1);
        state.History.Should().Equal(page, server.Url("/next"));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "webappapis.html#event-loop-processing-model", "8.1.7.3")]
    public async Task Script_that_arrives_late_runs_on_the_page_clock(string script)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", """
            <title></title>
            <style>@keyframes fade { from { opacity: 0 } to { opacity: 1 } } #bar { animation: fade 10s linear; height: 1px }</style>
            <div id=bar></div>
            """ + script);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        for (var time = 0L; time <= 5000; time += 250)
        {
            await session.AdvanceAsync(clock, time);
        }


        await session.NavigateLoadedAsync("javascript:void(requestAnimationFrame(t => document.title = [t >= 5000, performance.now() >= 5000, document.timeline.currentTime >= 5000, Math.round(getComputedStyle(bar).opacity * 10)].join(' ')))");
        await session.AdvanceAsync(clock, 5016);
        var state = await session.AdvanceAsync(clock, 5032);

        state.Title.Should().Be("true true true 5");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "scripting.html#prepare-the-script-element", "4.12.1.1")]
    public async Task A_script_the_host_appends_runs_once(string script)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<title></title>" + script);
        // Appending the script enters the runtime directly, outside the session's queue.
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        var document = (await session.PageAsync()).Document;

        var inserted = document.CreateElement("script");
        inserted.TextContent = "window.runs = (window.runs || 0) + 1; document.title = runs + ' ' + document.readyState;";
        document.Body!.AppendChild(inserted);
        var state = await session.AdvanceAsync(clock, 16);

        state.Title.Should().Be("1 complete");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "webappapis.html#event-handler-attributes", "8.1.8.1")]
    public async Task Markup_the_host_sets_runs_its_handlers_but_not_its_scripts(string script)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<title>start</title><div id=host></div>" + script);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        var document = (await session.PageAsync()).Document;

        document.GetElementById("host")!.InnerHTML = "<script>document.title = 'script ran'</script><img src=/missing.png onerror=\"document.title += ' error'\">";
        await session.AdvanceAsync();
        await session.WaitForResourceFetchesAsync();
        var state = await session.AdvanceAsync();

        state.Title.Should().Be("start error");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "webappapis.html#event-handler-attributes", "8.1.8.1")]
    public async Task A_handler_attribute_the_host_sets_runs_on_click(string script)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<title>start</title><button id=b style='width: 100px; height: 40px'>b</button>" + script);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        var document = (await session.PageAsync()).Document;

        document.GetElementById("b")!.SetAttribute("onclick", "document.title = 'clicked'");
        var state = (await session.ClickAsync("#b")).Value;

        state.Title.Should().Be("clicked");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "iframe-embed-object.html#the-iframe-element", "4.8.5")]
    public async Task A_frame_the_host_inserts_gets_a_window(string script)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<title>start</title>" + script);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        var document = (await session.PageAsync()).Document;

        document.Body!.AppendChild(document.CreateElement("iframe"));
        await session.NavigateLoadedAsync("javascript:void(document.title = [frames.length, frames[0].location.href, frames[0].document.readyState].join(' '))");
        var state = await session.AdvanceAsync();

        state.Title.Should().Be("1 about:blank complete");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "browsing-the-web.html#navigate-to-a-javascript:-url", "7.4.2.3.3")]
    public async Task A_javascript_link_the_host_inserts_runs_when_clicked(string script)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<title>start</title>" + script);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        var document = (await session.PageAsync()).Document;

        var link = document.CreateElement("a");
        link.SetAttribute("id", "run");
        link.SetAttribute("href", "javascript:void(document.title = 'clicked')");
        link.TextContent = "run";
        document.Body!.AppendChild(link);
        await session.AdvanceAsync();
        var click = await session.ClickAsync("#run");
        click.IsOk.Should().BeTrue(click.IsErr ? click.Error.Message : "");
        var state = await session.AdvanceAsync();

        state.Title.Should().Be("clicked");
        state.Url.Should().Be(page);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "form-control-infrastructure.html#form-submission-algorithm", "4.10.21.3")]
    public async Task A_form_the_user_fills_and_submits_loads_its_result_once(string script)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<title></title><form action=/result><input id=q name=q><button id=send>send</button></form>" + script);
        server.Page("/result", "<title>result</title>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        await session.FocusAsync("#q");
        await session.TypeTextAsync("cats");

        var state = (await session.ClickAsync("#send")).Value;

        state.Url.Should().Be(server.Url("/result?q=cats"));
        server.Hits("/result").Should().Be(1);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(Inert)]
    [Spec("html", Html + "scripting.html#prepare-the-script-element", "4.12.1.1")]
    public async Task A_script_a_browser_session_host_appends_runs_in_its_page(string script)
    {
        using var server = RoutedHttpServer.Start();
        var url = server.Page("/page", "<title>start</title>" + script);
        using var session = new BrowserSession();
        var loaded = await session.NavigateInteractiveAsync(url, new RenderOptions(new ViewportSize(320, 200)), onFirstPaint: static _ => { });
        using var page = loaded.Value;

        var inserted = page.Document.CreateElement("script");
        inserted.TextContent = "document.title = 'ran ' + document.readyState";
        page.Document.Body!.AppendChild(inserted);

        page.Document.Title.Should().Be("ran complete");
        page.Scripting.Should().NotBeNull();
    }
}
