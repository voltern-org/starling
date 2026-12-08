// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Top-level navigations to URLs that are not fetched over HTTP: blob:, data:, about: and javascript:.</summary>
[TestClass]
public sealed class SchemeNavigationTests
{
    private const string LinkStyle = "style='display:block;width:100px;height:40px'";

    private const string Report = "document.title += [origin, document.URL.slice(0, 5), JSON.stringify(document.referrer), document.baseURI].join('|')";

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#scheme-fetch", "4.2")]
    [Spec("url", "https://url.spec.whatwg.org/#concept-url-blob-entry", "4.3")]
    public async Task A_blob_navigation_loads_the_blob_in_its_creator_s_origin_even_when_revoked_right_after()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/dir/a", "<title>A</title><script>"
            + $"var u = URL.createObjectURL(new Blob([\"<title>B</title><script>{Report}<\\/script>\"], {{ type: 'text/html' }}));"
            + $"</script><a id=go {LinkStyle} onclick='location.href = u; URL.revokeObjectURL(u); return false'>go</a>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/dir/a"));

        var shown = (await session.ClickAsync("#go")).Value;

        shown.Url.Should().StartWith("blob:" + site.Origin + "/");
        shown.Title.Should().Be($"B{site.Origin}|blob:|\"{site.Url("/dir/a")}\"|{shown.Url}");
        shown.HttpStatus.Should().BeNull();
        shown.History.Should().Equal(site.Url("/dir/a"), shown.Url);
        (await session.BackLoadedAsync()).Value.Title.Should().Be("A");
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#scheme-fetch", "4.2")]
    public async Task A_blob_url_revoked_before_the_navigation_starts_loads_nothing()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title><script>var u = URL.createObjectURL(new Blob(['<title>B</title>'], { type: 'text/html' }));</script>"
            + $"<a id=go {LinkStyle} onclick='URL.revokeObjectURL(u); location.href = u; return false'>go</a>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        var state = (await session.ClickAsync("#go")).Value;

        state.Title.Should().Be("A");
        state.History.Should().Equal(site.Url("/a"));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#navigate", "7.4.2.2")]
    public async Task The_host_loads_a_data_url_in_an_opaque_origin()
    {
        using var site = await RecordingSite.StartAsync();
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/"));
        var url = "data:text/html,<title>D</title><script>" + Uri.EscapeDataString(Report) + "</script>";

        var shown = (await session.NavigateLoadedAsync(url)).Value;

        shown.Title.Should().Be($"Dnull|data:|\"\"|{url}");
        shown.Url.Should().Be(url);
        shown.HttpStatus.Should().BeNull();
        shown.History.Should().HaveCount(2);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#navigate", "7.4.2.2")]
    [DataRow("<a id=go href='data:text/html,<title>D</title>' STYLE>go</a>")]
    [DataRow("<a id=go STYLE onclick=\"location.href = 'data:text/html,<title>D</title>'; return false\">go</a>")]
    public async Task A_page_cannot_navigate_the_top_level_document_to_a_data_url(string link)
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title>" + link.Replace("STYLE", LinkStyle, StringComparison.Ordinal));
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        var state = (await session.ClickAsync("#go")).Value;

        state.Title.Should().Be("A");
        state.Url.Should().Be(site.Url("/a"));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#navigate", "7.4.2.2")]
    public async Task The_host_loads_about_blank_and_refuses_about_srcdoc()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        var blank = (await session.NavigateLoadedAsync("about:blank")).Value;
        var srcdoc = await session.NavigateLoadedAsync("about:srcdoc");

        blank.Url.Should().Be("about:blank");
        blank.Title.Should().BeNull();
        blank.HttpStatus.Should().BeNull();
        blank.History.Should().Equal(site.Url("/a"), "about:blank");
        srcdoc.IsErr.Should().BeTrue();
        (await session.GetStateAsync()).Url.Should().Be("about:blank");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-sequences.html#determining-the-origin", "7.3.1.4")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/urls-and-fetching.html#fallback-base-url", "2.4.1")]
    public async Task About_blank_from_a_page_takes_the_page_s_origin_and_base_url_and_replaces_its_entry()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/dir/a", "<title>A</title><base href=/base/>"
            + $"<a id=go {LinkStyle} onclick=\"location.href = 'about:blank'; return false\">go</a>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/dir/a"));

        var blank = (await session.ClickAsync("#go")).Value;
        await session.NavigateLoadedAsync("javascript:\"<title>J</title><script>" + Uri.EscapeDataString(Report) + "</script>\"");
        var shown = await session.AdvanceAsync();

        blank.Url.Should().Be("about:blank");
        blank.History.Should().Equal("about:blank");
        shown.Title.Should().Be($"J{site.Origin}|about|\"\"|{site.Url("/base/")}");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/urls-and-fetching.html#fallback-base-url", "2.4.1")]
    public async Task About_blank_followed_from_a_browser_session_page_takes_its_base_element_url()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/dir/a", "<title>A</title><base href=/base/>");
        using var session = new BrowserSession();
        var options = new RenderOptions(new ViewportSize(320, 180), 16f);
        var page = (await session.NavigateInteractiveAsync(site.Url("/dir/a"), options)).Value;

        var blank = await session.FollowInteractiveAsync("about:blank", page.InitiatorFor(null), options, null, CancellationToken.None);

        blank.Value.Document.BaseUrl.ToString().Should().Be(site.Url("/base/"));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#evaluate-a-javascript:-url", "7.4.2.3.2")]
    public async Task A_javascript_url_string_result_replaces_the_document_at_its_url_after_unloading_it()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title><script>addEventListener('pagehide', () => sessionStorage.log = 'pagehide');</script>"
            + $"<a id=go {LinkStyle} href=\"javascript:'<title>J</title><script>document.title += location.href + sessionStorage.log<\\/script>'\">go</a>"
            + $"<a id=quiet {LinkStyle} href=\"javascript:void(document.title = 'kept')\">quiet</a>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));
        await session.NavigateLoadedAsync(site.Url("/a"));

        await session.ClickAsync("#quiet");
        var kept = await session.AdvanceAsync();
        await session.ClickAsync("#go");
        var replaced = await session.AdvanceAsync();

        kept.Title.Should().Be("kept");
        replaced.Title.Should().Be("J" + site.Url("/a") + "pagehide");
        replaced.Url.Should().Be(site.Url("/a"));
        replaced.History.Should().Equal(site.Url("/a"), site.Url("/a"));
        site.RequestCount("/a").Should().Be(2);
    }

    [SpecFact]
    [Spec("csp", "https://w3c.github.io/webappsec-csp/#should-block-navigation-request", "4.2.4")]
    [DataRow("script-src 'self'", "A")]
    [DataRow("script-src 'self' 'unsafe-inline'", "J")]
    public async Task A_javascript_url_runs_only_when_the_policy_allows_inline_script(string policy, string expected)
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/a", "200 OK", "text/html; charset=utf-8",
            $"<!doctype html><title>A</title><a id=go {LinkStyle} href=\"javascript:'<title>J</title>'\">go</a>",
            $"Content-Security-Policy: {policy}\r\n");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        await session.ClickAsync("#go");

        (await session.AdvanceAsync()).Title.Should().Be(expected);
    }
}
