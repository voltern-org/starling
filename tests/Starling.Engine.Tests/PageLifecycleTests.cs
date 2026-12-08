// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Page visibility, the unload events around navigation, and the beacon and keepalive requests that
/// analytics send from them.</summary>
[TestClass]
public sealed class PageLifecycleTests
{
    private const string LinkStyle = "style='display:block;width:100px;height:40px'";

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#unload-a-document", "7.5.6")]
    public async Task Leaving_a_page_fires_pagehide_then_visibilitychange_then_unload()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title><script>"
            + "function log(type) { sessionStorage.log = (sessionStorage.log || '') + type + ':' + document.visibilityState + ':' + document.hidden + ',' }"
            + "addEventListener('pagehide', () => log('pagehide'));"
            + "document.addEventListener('visibilitychange', () => log('visibilitychange'));"
            + $"addEventListener('unload', () => log('unload'));</script><a href=/b {LinkStyle}>next</a>");
        site.Html("/b", "<title></title><script>document.title = sessionStorage.log</script>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        var result = await session.ClickAsync("a");

        result.Value.Title.Should().Be("pagehide:visible:false,visibilitychange:hidden:true,unload:hidden:true,");
    }

    [SpecFact]
    [Spec("page-visibility", "https://html.spec.whatwg.org/multipage/interaction.html#update-the-visibility-state", "6.2")]
    public async Task The_host_hides_and_shows_the_page()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/", "<title></title><script>"
            + "document.title = document.visibilityState;"
            + "document.addEventListener('visibilitychange', e => document.title += ',' + document.visibilityState + ':' + document.hidden + ':' + e.bubbles)</script>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/"));

        await session.SetVisibilityAsync(PageVisibility.Hidden);
        await session.SetVisibilityAsync(PageVisibility.Hidden);
        var shown = await session.SetVisibilityAsync(PageVisibility.Visible);

        shown.Title.Should().Be("visible,hidden:true:true,visible:false:true");
    }

    [SpecFact]
    [Spec("page-visibility", "https://html.spec.whatwg.org/multipage/interaction.html#page-visibility", "6.2")]
    public async Task A_page_loaded_while_hidden_starts_hidden()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/", "<title></title><script>document.title = document.visibilityState + ':' + document.hidden</script>");
        await using var session = new PageSession();

        await session.SetVisibilityAsync(PageVisibility.Hidden);
        var loaded = await session.NavigateLoadedAsync(site.Url("/"));

        loaded.Value.Title.Should().Be("hidden:true");
    }

    [SpecFact]
    [Spec("beacon", "https://w3c.github.io/beacon/#sec-processing-model", "3.2")]
    public async Task A_beacon_from_visibilitychange_reaches_the_server_after_the_page_leaves()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title><script>document.addEventListener('visibilitychange', () => "
            + $"navigator.sendBeacon('/beacon', 'state=' + document.visibilityState))</script><a href=/b {LinkStyle}>next</a>");
        site.Html("/b", "<title>B</title>");
        site.Respond("/beacon", "204 No Content", null, "");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        (await session.ClickAsync("a")).Value.Title.Should().Be("B");
        await session.WaitForResourceFetchesAsync();

        var beacon = site.Request("/beacon");
        beacon.Method.Should().Be("POST");
        beacon.Body.Should().Be("state=hidden");
        beacon.Header("Content-Type").Should().Be("text/plain;charset=UTF-8");
        beacon.Header("Sec-Fetch-Mode").Should().Be("no-cors");
        beacon.Header("Sec-Fetch-Dest").Should().Be("empty");
        beacon.Header("Referer").Should().Be(site.Url("/a"));
    }

    [SpecFact]
    [Spec("beacon", "https://w3c.github.io/beacon/#sec-processing-model", "3.2")]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#concept-bodyinit-extract", "5.2")]
    public async Task A_beacon_sends_the_content_type_of_its_body()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/", "<title></title><script>"
            + "var form = new FormData(); form.append('k', 'v');"
            + "document.title = [navigator.sendBeacon('/params', new URLSearchParams('a=1')),"
            + " navigator.sendBeacon('/blob', new Blob(['b'], { type: 'text/plain' })),"
            + " navigator.sendBeacon('/buffer', new Uint8Array([65, 66])),"
            + " navigator.sendBeacon('/form', form),"
            + " navigator.sendBeacon('/json', new Blob(['{}'], { type: 'application/json' })),"
            + " navigator.sendBeacon('/empty')].join()</script>");
        foreach (var path in new[] { "/params", "/blob", "/buffer", "/form", "/json", "/empty" })
        {
            site.Respond(path, "204 No Content", null, "");
        }

        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/"))).Value.Title.Should().Be("true,true,true,true,true,true");
        await session.WaitForResourceFetchesAsync();

        site.Request("/params").Header("Content-Type").Should().Be("application/x-www-form-urlencoded;charset=UTF-8");
        site.Request("/params").Body.Should().Be("a=1");
        site.Request("/blob").Header("Content-Type").Should().Be("text/plain");
        site.Request("/buffer").Header("Content-Type").Should().BeNull();
        site.Request("/buffer").Body.Should().Be("AB");
        site.Request("/form").Header("Content-Type").Should().StartWith("multipart/form-data; boundary=");
        site.Request("/form").Header("Sec-Fetch-Mode").Should().Be("no-cors");
        site.Request("/json").Header("Content-Type").Should().Be("application/json");
        site.Request("/json").Header("Sec-Fetch-Mode").Should().Be("cors");
        site.Request("/empty").Method.Should().Be("POST");
        site.Request("/empty").Header("Content-Length").Should().Be("0");
    }

    [SpecFact]
    [Spec("beacon", "https://w3c.github.io/beacon/#sec-processing-model", "3.2")]
    public async Task A_beacon_refuses_bad_urls_and_bodies_over_the_quota()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/", "<title></title><script>var r = [];"
            + "try { navigator.sendBeacon('ftp://example.test/') } catch (e) { r.push(e.name) }"
            + "try { navigator.sendBeacon('http://[') } catch (e) { r.push(e.name) }"
            + "try { navigator.sendBeacon('/s', new ReadableStream()) } catch (e) { r.push(e.name) }"
            + "r.push(navigator.sendBeacon('/big', 'x'.repeat(65537)));"
            + "document.title = r.join()</script>");
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/"))).Value.Title.Should().Be("TypeError,TypeError,TypeError,false");
        await session.WaitForResourceFetchesAsync();

        site.RequestCount("/big").Should().Be(0);
        site.RequestCount("/s").Should().Be(0);
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#request-keepalive-flag", "2.2.5")]
    public async Task A_keepalive_fetch_from_pagehide_reaches_the_server_after_the_page_leaves()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title><script>addEventListener('pagehide', () => "
            + $"fetch('/k', {{ method: 'POST', body: 'bye', keepalive: true }}))</script><a href=/b {LinkStyle}>next</a>");
        site.Html("/b", "<title>B</title>");
        site.Respond("/k", "204 No Content", null, "");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        (await session.ClickAsync("a")).Value.Title.Should().Be("B");
        await session.WaitForResourceFetchesAsync();

        site.Request("/k").Method.Should().Be("POST");
        site.Request("/k").Body.Should().Be("bye");
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#http-network-or-cache-fetch", "4.5")]
    public async Task A_keepalive_fetch_over_the_quota_rejects()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/", "<title></title><script>"
            + "fetch('/big', { method: 'POST', body: 'x'.repeat(65537), keepalive: true }).then(() => document.title = 'sent', e => document.title = e.name)</script>");
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/"))).Value.Title.Should().Be("TypeError");

        site.RequestCount("/big").Should().Be(0);
    }
}
