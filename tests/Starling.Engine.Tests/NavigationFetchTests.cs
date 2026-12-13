// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>The request a top-level navigation sends and what the session does with each kind of response.</summary>
[TestClass]
public sealed class NavigationFetchTests
{
    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#navigation-request", "2.2.5")]
    [Spec("fetch-metadata", "https://w3c.github.io/webappsec-fetch-metadata/#fetch-integration", "5")]
    [Spec("upgrade-insecure-requests", "https://w3c.github.io/webappsec-upgrade-insecure-requests/#preference", "3.2.1")]
    public async Task A_host_navigation_sends_document_request_headers_without_a_referrer()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/start", "<title>Start</title>");
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/start"))).IsOk.Should().BeTrue();

        var request = site.Request("/start");
        request.Header("Accept").Should().Be("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        request.Header("Accept-Language").Should().Be("en-US,en;q=0.9");
        request.Header("Sec-Fetch-Dest").Should().Be("document");
        request.Header("Sec-Fetch-Mode").Should().Be("navigate");
        request.Header("Sec-Fetch-Site").Should().Be("none");
        request.Header("Sec-Fetch-User").Should().Be("?1");
        request.Header("Upgrade-Insecure-Requests").Should().Be("1");
        request.Header("Referer").Should().BeNull();
        request.Header("Origin").Should().BeNull();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/links.html#following-hyperlinks-2", "4.6.4")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/dom.html#dom-document-referrer", "3.1.3")]
    public async Task A_link_click_sends_the_document_as_referrer_and_document_referrer_reports_it()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title><a href=/b style='display:block;width:100px;height:40px'>next</a>");
        site.Html("/b", "<title></title><script>document.title = 'ref=' + document.referrer</script>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        var clicked = await session.ClickAsync("a");

        clicked.Value.Title.Should().Be("ref=" + site.Url("/a"));
        var request = site.Request("/b");
        request.Header("Referer").Should().Be(site.Url("/a"));
        request.Header("Sec-Fetch-Site").Should().Be("same-origin");
        request.Header("Sec-Fetch-User").Should().Be("?1");
        request.Header("Sec-Fetch-Mode").Should().Be("navigate");
        request.Header("Origin").Should().BeNull();
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#origin-header", "3.1")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#form-submission-algorithm", "4.10.21.3")]
    public async Task A_form_post_sends_origin_and_referrer()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/form", "<title>Form</title><form method=post action=/submit><input name=q value=x><button style='width:80px;height:30px'>go</button></form>");
        site.Html("/submit", "<title>Done</title>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/form"));

        (await session.ClickAsync("button")).Value.Title.Should().Be("Done");

        var request = site.Request("/submit");
        request.Method.Should().Be("POST");
        request.Header("Origin").Should().Be(site.Origin);
        request.Header("Referer").Should().Be(site.Url("/form"));
        request.Header("Sec-Fetch-Site").Should().Be("same-origin");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#location-object-navigate", "7.2.4")]
    public async Task A_location_assignment_sends_the_document_as_referrer_without_user_activation()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title><script>location.href = '/b'</script>");
        site.Html("/b", "<title>B</title>");
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/a"))).Value.Title.Should().Be("B");

        var request = site.Request("/b");
        request.Header("Referer").Should().Be(site.Url("/a"));
        request.Header("Sec-Fetch-Site").Should().Be("same-origin");
        request.Header("Sec-Fetch-User").Should().BeNull();
    }

    private const string LinkStyle = "style='display:block;width:100px;height:40px'";
    private const string ShowReferrer = "<script>document.title = 'ref=' + document.referrer</script>";

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#reload", "7.4.6.4")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#create-navigation-params-by-fetching", "7.4.5")]
    public async Task A_host_reload_sends_the_entry_s_original_referrer_and_initiator()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", $"<title>A</title><a href=/b {LinkStyle}>next</a>");
        site.Html("/b", "<title></title>" + ShowReferrer);
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));
        await session.ClickAsync("a");

        var reloaded = await session.ReloadLoadedAsync();

        reloaded.Value.Title.Should().Be("ref=" + site.Url("/a"));
        site.RequestCount("/b").Should().Be(2);
        var request = site.Request("/b");
        request.Header("Referer").Should().Be(site.Url("/a"));
        request.Header("Sec-Fetch-Site").Should().Be("same-origin");
        request.Header("Sec-Fetch-User").Should().Be("?1");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#dom-location-reload", "7.2.4")]
    public async Task A_location_reload_sends_the_original_referrer_without_user_activation()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", $"<title>A</title><a href=/b {LinkStyle}>next</a>");
        site.Html("/b", "<title></title>" + ShowReferrer + "<script>if (!sessionStorage.done) { sessionStorage.done = 1; location.reload() }</script>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        var clicked = await session.ClickAsync("a");

        clicked.Value.Title.Should().Be("ref=" + site.Url("/a"));
        site.RequestCount("/b").Should().Be(2);
        var request = site.Request("/b");
        request.Header("Referer").Should().Be(site.Url("/a"));
        request.Header("Sec-Fetch-Site").Should().Be("same-origin");
        request.Header("Sec-Fetch-User").Should().BeNull();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#dom-location-reload", "7.2.4")]
    [Spec("fetch-metadata", "https://w3c.github.io/webappsec-fetch-metadata/#sec-fetch-site-header", "2.4")]
    public async Task A_script_reload_of_a_host_loaded_page_keeps_sec_fetch_site_none()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title><script>if (!sessionStorage.done) { sessionStorage.done = 1; location.reload() }</script>");
        await using var session = new PageSession();

        await session.NavigateLoadedAsync(site.Url("/a"));

        site.RequestCount("/a").Should().Be(2);
        var request = site.Request("/a");
        request.Header("Referer").Should().BeNull();
        request.Header("Sec-Fetch-Site").Should().Be("none");
        request.Header("Sec-Fetch-User").Should().BeNull();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#apply-the-history-step", "7.4.6.3")]
    public async Task Host_back_and_forward_send_each_entry_s_original_referrer()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", $"<title>A</title><a href=/b {LinkStyle}>next</a>");
        site.Html("/b", $"<title></title>{ShowReferrer}<a href=/c {LinkStyle}>next</a>");
        site.Html("/c", "<title></title>" + ShowReferrer);
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));
        await session.ClickAsync("a");
        await session.ClickAsync("a");

        var back = await session.BackLoadedAsync();

        back.Value.Title.Should().Be("ref=" + site.Url("/a"));
        site.Request("/b").Header("Referer").Should().Be(site.Url("/a"));
        site.Request("/b").Header("Sec-Fetch-Site").Should().Be("same-origin");

        var forward = await session.ForwardLoadedAsync();

        forward.Value.Title.Should().Be("ref=" + site.Url("/b"));
        site.RequestCount("/c").Should().Be(2);
        site.Request("/c").Header("Referer").Should().Be(site.Url("/b"));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#dom-history-back", "7.2.2")]
    public async Task History_back_from_script_sends_the_target_entry_s_referrer()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", $"<title>A</title><a href=/b {LinkStyle}>next</a>");
        site.Html("/b", $"<title></title>{ShowReferrer}<a href=/c {LinkStyle}>next</a>");
        site.Html("/c", "<title>C</title><script>if (!sessionStorage.done) { sessionStorage.done = 1; history.back() }</script>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));
        await session.ClickAsync("a");

        var result = await session.ClickAsync("a");

        result.Value.Title.Should().Be("ref=" + site.Url("/a"));
        site.RequestCount("/b").Should().Be(2);
        site.Request("/b").Header("Referer").Should().Be(site.Url("/a"));
        site.Request("/b").Header("Sec-Fetch-User").Should().BeNull();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#reload", "7.4.6.4")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#document-state-resource", "7.4.1.2")]
    public async Task Reloading_or_returning_to_a_post_result_posts_the_same_body_again()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/form", "<title>Form</title><form method=post action=/submit><input name=q value=x><button style='width:80px;height:30px'>go</button></form>");
        site.Html("/submit", $"<title>Done</title><a href=/next {LinkStyle}>next</a>");
        site.Html("/next", "<title>Next</title>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/form"));
        await session.ClickAsync("button");

        (await session.ReloadLoadedAsync()).Value.Title.Should().Be("Done");

        site.RequestCount("/submit").Should().Be(2);
        var reload = site.Request("/submit");
        reload.Method.Should().Be("POST");
        reload.Body.Should().Be("q=x");
        reload.Header("Content-Type").Should().Be("application/x-www-form-urlencoded");
        reload.Header("Origin").Should().Be(site.Origin);
        reload.Header("Referer").Should().Be(site.Url("/form"));

        await session.ClickAsync("a");
        (await session.BackLoadedAsync()).Value.Title.Should().Be("Done");

        site.RequestCount("/submit").Should().Be(3);
        site.Request("/submit").Method.Should().Be("POST");
        site.Request("/submit").Body.Should().Be("q=x");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#create-navigation-params-by-fetching", "7.4.5")]
    public async Task Reloading_the_target_of_a_post_redirected_with_303_uses_get()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/form", "<title>Form</title><form method=post action=/submit><input name=q value=x><button style='width:80px;height:30px'>go</button></form>");
        site.Respond("/submit", "303 See Other", null, "", "Location: /done\r\n");
        site.Html("/done", "<title>Done</title>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/form"));
        await session.ClickAsync("button");

        (await session.ReloadLoadedAsync()).Value.Title.Should().Be("Done");

        site.RequestCount("/submit").Should().Be(1);
        site.RequestCount("/done").Should().Be(2);
        var reload = site.Request("/done");
        reload.Method.Should().Be("GET");
        reload.Header("Referer").Should().Be(site.Url("/form"));
        reload.Header("Origin").Should().BeNull();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#navigate-html", "7.5.1")]
    [DataRow("404 Not Found", 404)]
    [DataRow("500 Internal Server Error", 500)]
    [DataRow("503 Service Unavailable", 503)]
    public async Task An_error_status_renders_its_body(string status, int code)
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/missing", status, "text/html", "<title>Not here</title><p id=why>gone</p>");
        await using var session = new PageSession();

        var result = await session.NavigateLoadedAsync(site.Url("/missing"));

        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
        result.Value.Title.Should().Be("Not here");
        result.Value.Url.Should().Be(site.Url("/missing"));
        result.Value.HttpStatus.Should().Be(code);
        result.Value.Navigation.Should().Be(new NavigationResult.Displayed());
        (await session.QueryAsync("#why")).Single().Text.Should().Be("gone");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#navigate-html", "7.5.1")]
    [Spec("mimesniff", "https://mimesniff.spec.whatwg.org/#rules-for-identifying-an-unknown-mime-type", "7.1")]
    [DataRow("text/html")]
    [DataRow(null)]
    public async Task An_empty_error_response_shows_an_empty_document_and_reports_its_status(string? contentType)
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title>");
        site.Respond("/broken", "500 Internal Server Error", contentType, "");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        var result = await session.NavigateLoadedAsync(site.Url("/broken"));

        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
        result.Value.Url.Should().Be(site.Url("/broken"));
        result.Value.Title.Should().BeNullOrEmpty();
        result.Value.HttpStatus.Should().Be(500);
        result.Value.Navigation.Should().Be(new NavigationResult.Displayed());
        result.Value.History.Should().Equal(site.Url("/a"), site.Url("/broken"));
        (await session.QueryAsync("body")).Single().Text.Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#create-navigation-params-by-fetching", "7.4.5")]
    [DataRow("204 No Content", 204)]
    [DataRow("205 Reset Content", 205)]
    public async Task A_no_content_response_keeps_the_current_document(string status, int code)
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title>");
        site.Respond("/empty", status, null, "");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        var result = await session.NavigateLoadedAsync(site.Url("/empty"));

        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
        result.Value.Title.Should().Be("A");
        result.Value.Url.Should().Be(site.Url("/a"));
        result.Value.History.Should().Equal(site.Url("/a"));
        result.Value.HttpStatus.Should().Be(200);
        result.Value.Navigation.Should().Be(new NavigationResult.NoContent(code));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#read-text", "7.5.3")]
    public async Task A_plain_text_response_shows_as_text()
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/notes.txt", "200 OK", "text/plain; charset=utf-8", "<b>bold?</b> café");
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/notes.txt"))).IsOk.Should().BeTrue();

        (await session.QueryAsync("b")).Should().BeEmpty();
        (await session.QueryAsync("body > pre")).Single().Text.Should().Be("<b>bold?</b> café");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#read-text", "7.5.3")]
    public async Task A_json_response_shows_as_text()
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/data", "200 OK", "application/json", "{\"a\":\"<i>x</i>\"}");
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/data"))).IsOk.Should().BeTrue();

        (await session.QueryAsync("i")).Should().BeEmpty();
        (await session.QueryAsync("body > pre")).Single().Text.Should().Be("{\"a\":\"<i>x</i>\"}");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#read-text", "7.5.3")]
    public async Task A_text_response_decodes_with_its_charset()
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/latin.txt", "200 OK", "text/plain; charset=windows-1252", [0x63, 0x61, 0x66, 0xE9]);
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/latin.txt"))).IsOk.Should().BeTrue();

        (await session.QueryAsync("pre")).Single().Text.Should().Be("café");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#loading-a-document", "7.4.6")]
    public async Task A_binary_response_is_a_download_and_keeps_the_current_document()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title>");
        site.Respond("/file.bin", "200 OK", "application/octet-stream", [0x00, 0x01, 0x02, 0xFF]);
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        var result = await session.NavigateLoadedAsync(site.Url("/file.bin"));

        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
        result.Value.Title.Should().Be("A");
        result.Value.Url.Should().Be(site.Url("/a"));
        var download = result.Value.Navigation.Should().BeOfType<NavigationResult.Download>().Subject.Response;
        download.Url.Should().Be(site.Url("/file.bin"));
        download.MimeType.Should().Be("application/octet-stream");
        download.SuggestedFilename.Should().Be("file.bin");
        download.Content.ToArray().Should().Equal(0x00, 0x01, 0x02, 0xFF);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#loading-a-document", "7.4.6")]
    public async Task An_attachment_is_a_download_even_when_it_is_html()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title>");
        site.Respond("/report", "200 OK", "text/html", "<title>Report</title>", "Content-Disposition: attachment; filename=\"report.html\"\r\n");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        var result = await session.NavigateLoadedAsync(site.Url("/report"));

        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
        result.Value.Title.Should().Be("A");
        var download = result.Value.Navigation.Should().BeOfType<NavigationResult.Download>().Subject.Response;
        download.MimeType.Should().Be("text/html");
        download.SuggestedFilename.Should().Be("report.html");
        Encoding.UTF8.GetString(download.Content.Span).Should().Be("<title>Report</title>");
        await session.NavigateLoadedAsync(site.Url("/a"));
        (await session.GetStateAsync()).History.Should().Equal(site.Url("/a"), site.Url("/a"));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#read-media", "7.5.4")]
    public async Task An_image_response_shows_an_image_document()
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/dot.png", "200 OK", "image/png", Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg=="));
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/dot.png"))).IsOk.Should().BeTrue();

        var image = (await session.QueryAsync("body > img")).Single();
        image.Html.Should().Contain(site.Url("/dot.png"));
        await session.WaitForResourceFetchesAsync();
        site.RequestCount("/dot.png").Should().Be(1);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#read-media", "7.5.4")]
    [Spec("mimesniff", "https://mimesniff.spec.whatwg.org/#matching-an-audio-or-video-type-pattern", "6.2")]
    [DataRow("video/mp4", "", "video", 300d, 150d)]
    [DataRow("video/webm", "", "video", 300d, 150d)]
    [DataRow("audio/mpeg", "", "audio", 300d, 54d)]
    [DataRow("audio/ogg; codecs=opus", "", "audio", 300d, 54d)]
    [DataRow(null, "1A45DFA3010000000000001F4286810142F781014282847765626D4287", "video", 300d, 150d)]
    [DataRow(null, "494433030000", "audio", 300d, 54d)]
    public async Task An_audio_or_video_response_shows_a_media_document(string? contentType, string bodyHex, string element, double width, double height)
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/clip", "200 OK", contentType, Convert.FromHexString(bodyHex));
        await using var session = new PageSession();

        var result = await session.NavigateLoadedAsync(site.Url("/clip"));

        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
        result.Value.Url.Should().Be(site.Url("/clip"));
        result.Value.Navigation.Should().Be(new NavigationResult.Displayed());
        var media = (await session.QueryAsync("body > *")).Single();
        media.TagName.Should().BeEquivalentTo(element);
        media.Html.Should().Be($"<{element} src=\"{site.Url("/clip")}\" controls=\"\" autoplay=\"\"></{element}>");

        using var laidOut = (await new StarlingEngine().LayoutPageAsync(site.Url("/clip"), new RenderOptions(new ViewportSize(800, 600), 16), CancellationToken.None)).Value;
        laidOut.Document.Mode.Should().Be(Dom.QuirksMode.NoQuirks);
        var box = FindElementBox(laidOut.Root, element)!;
        box.Frame.Width.Should().Be(width);
        box.Frame.Height.Should().Be(height);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#loading-a-document", "7.4.6")]
    [Spec("mimesniff", "https://mimesniff.spec.whatwg.org/#matching-an-audio-or-video-type-pattern", "6.2")]
    [DataRow("video/x-msvideo", "52494646FFFF000041564920", "", "video/x-msvideo")]
    [DataRow("audio/midi", "4D546864000000060001", "", "audio/midi")]
    [DataRow(null, "52494646FFFF000041564920", "", "video/avi")]
    [DataRow(null, "4D546864000000060001", "", "audio/midi")]
    [DataRow("video/mp4", "", "Content-Disposition: attachment\r\n", "video/mp4")]
    public async Task An_unsupported_media_type_or_attachment_is_a_download(string? contentType, string bodyHex, string headers, string mimeType)
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title>");
        site.Respond("/clip", "200 OK", contentType, Convert.FromHexString(bodyHex), headers);
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        var result = await session.NavigateLoadedAsync(site.Url("/clip"));

        result.Value.Title.Should().Be("A");
        result.Value.Navigation.Should().BeOfType<NavigationResult.Download>().Subject.Response.MimeType.Should().Be(mimeType);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#read-media", "7.5.4")]
    public async Task An_image_document_is_in_no_quirks_mode()
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/dot.png", "200 OK", "image/png", Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg=="));

        using var laidOut = (await new StarlingEngine().LayoutPageAsync(site.Url("/dot.png"), new RenderOptions(new ViewportSize(800, 600), 16), CancellationToken.None)).Value;

        laidOut.Document.Mode.Should().Be(Dom.QuirksMode.NoQuirks);
    }

    private static global::Starling.Layout.Box.Box? FindElementBox(global::Starling.Layout.Box.Box box, string localName)
    {
        if (box.Element?.LocalName == localName)
        {
            return box;
        }

        foreach (var child in box.Children)
        {
            if (FindElementBox(child, localName) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#read-xml", "7.5.2")]
    public async Task An_xhtml_response_parses_as_xml()
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/page.xhtml", "200 OK", "application/xhtml+xml",
            "<html xmlns='http://www.w3.org/1999/xhtml'><head><title>X</title></head><body><p id='p'>x<![CDATA[<b>]]>y</p></body></html>");
        await using var session = new PageSession();

        var result = await session.NavigateLoadedAsync(site.Url("/page.xhtml"));

        result.Value.Title.Should().Be("X");
        (await session.QueryAsync("#p")).Single().Text.Should().Be("x<b>y");
    }

    [SpecFact]
    [Spec("mimesniff", "https://mimesniff.spec.whatwg.org/#rules-for-identifying-an-unknown-mime-type", "7.1")]
    public async Task A_response_without_a_type_is_sniffed()
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/page", "200 OK", null, "  <HTML><title>Sniffed</title></HTML>");
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/page"))).Value.Title.Should().Be("Sniffed");
    }

    [SpecFact]
    [Spec("mimesniff", "https://mimesniff.spec.whatwg.org/#rules-for-identifying-an-unknown-mime-type", "7.1")]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#x-content-type-options-header", "3.5")]
    [DataRow(null)]
    [DataRow("text/plain")]
    public async Task A_nosniff_response_that_looks_like_html_shows_as_text(string? contentType)
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/page", "200 OK", contentType, "<html><title>Sniffed</title><b>x</b></html>", "X-Content-Type-Options: nosniff\r\n");
        await using var session = new PageSession();

        var result = await session.NavigateLoadedAsync(site.Url("/page"));

        result.Value.Title.Should().BeNullOrEmpty();
        (await session.QueryAsync("b")).Should().BeEmpty();
        (await session.QueryAsync("body > pre")).Single().Text.Should().Be("<html><title>Sniffed</title><b>x</b></html>");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/system-state.html#dom-navigator-useragent", "8.10.1.1")]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#concept-fetch", "4.1")]
    public async Task Navigator_user_agent_matches_the_user_agent_header_in_pages_and_frames()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/frame", "<title>frame</title><script>parent.document.title += '|' + navigator.userAgent</script>");
        site.Html("/", "<title></title><script>document.title = navigator.userAgent + '|' + ('Mozilla/' + navigator.appVersion === navigator.userAgent)</script>"
            + "<iframe src=/frame></iframe>");
        await using var session = new PageSession();

        var result = await session.NavigateLoadedAsync(site.Url("/"));

        var header = site.Request("/").Header("User-Agent");
        header.Should().NotBeNullOrEmpty();
        site.Request("/frame").Header("User-Agent").Should().Be(header);
        result.Value.Title.Should().Be(header + "|true|" + header);
    }

    [SpecFact]
    [Spec("referrer-policy", "https://w3c.github.io/webappsec-referrer-policy/#referrer-policy-header", "4.1")]
    public async Task A_referrer_policy_header_governs_navigations_from_the_document()
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/a", "200 OK", "text/html", "<title>A</title><script>location.href = '/b'</script>", "Referrer-Policy: no-referrer\r\n");
        site.Html("/b", "<title></title><script>document.title = 'ref=' + document.referrer</script>");
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/a"))).Value.Title.Should().Be("ref=");

        site.Request("/b").Header("Referer").Should().BeNull();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics.html#meta-referrer", "4.2.5.2")]
    public async Task A_meta_referrer_governs_navigations_from_the_document()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/dir/a", "<meta name=referrer content=origin><title>A</title><script>location.href = '/b'</script>");
        site.Html("/b", "<title>B</title>");
        await using var session = new PageSession();

        await session.NavigateLoadedAsync(site.Url("/dir/a"));

        site.Request("/b").Header("Referer").Should().Be(site.Origin + "/");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/semantics.html#meta-referrer", "4.2.5.2")]
    [DataRow("var m = document.createElement('meta'); m.name = 'referrer'; document.body.append(m); m.content = 'origin';", "origin")]
    [DataRow("var m = document.createElement('meta'); m.content = 'no-referrer'; document.head.append(m); m.name = 'Referrer';", "none")]
    [DataRow("var m = document.querySelector('meta'); m.content = 'no-referrer';", "none")]
    [DataRow("var m = document.querySelector('meta'); m.content = 'bogus';", "origin")]
    [DataRow("var m = document.createElement('meta'); m.name = 'referrer'; m.content = 'no-referrer';", "url")]
    [DataRow("var h = document.createElement('div'); h.attachShadow({mode: 'open'}).innerHTML = '<meta name=referrer content=no-referrer>'; document.body.append(h);", "url")]
    public async Task A_meta_referrer_changed_after_insertion_updates_the_policy(string script, string expected)
    {
        using var site = await RecordingSite.StartAsync();
        var meta = script.Contains("querySelector", StringComparison.Ordinal) ? "<meta name=referrer content=origin>" : "";
        site.Html("/dir/a", $"{meta}<title>A</title><body><script>{script} location.href = '/b'</script>");
        site.Html("/b", "<title>B</title>");
        await using var session = new PageSession();

        await session.NavigateLoadedAsync(site.Url("/dir/a"));

        site.Request("/b").Header("Referer").Should().Be(expected switch
        {
            "origin" => site.Origin + "/",
            "url" => site.Url("/dir/a"),
            _ => null,
        });
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/links.html#link-type-noreferrer", "4.6.6.12")]
    public async Task A_noreferrer_link_sends_no_referrer()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title><a rel=noreferrer href=/b style='display:block;width:100px;height:40px'>next</a>");
        site.Html("/b", "<title>B</title>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        (await session.ClickAsync("a")).Value.Title.Should().Be("B");

        site.Request("/b").Header("Referer").Should().BeNull();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/urls-and-fetching.html#referrer-policy-attributes", "2.5.5")]
    public async Task A_link_referrerpolicy_attribute_overrides_the_document_policy()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/dir/a", "<title>A</title><a referrerpolicy=origin href=/b style='display:block;width:100px;height:40px'>next</a>");
        site.Html("/b", "<title>B</title>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/dir/a"));

        (await session.ClickAsync("a")).Value.Title.Should().Be("B");

        site.Request("/b").Header("Referer").Should().Be(site.Origin + "/");
    }

    [SpecFact]
    [Spec("referrer-policy", "https://w3c.github.io/webappsec-referrer-policy/#integration-with-fetch", "5")]
    public async Task A_document_referrer_policy_governs_its_image_requests()
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/dir/a", "200 OK", "text/html", "<title>A</title><img src=/dot.png>", "Referrer-Policy: origin\r\n");
        site.Respond("/dot.png", "200 OK", "image/png", Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg=="));
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/dir/a"))).IsOk.Should().BeTrue();

        site.Request("/dot.png").Header("Referer").Should().Be(site.Origin + "/");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/urls-and-fetching.html#referrer-policy-attributes", "2.5.6")]
    public async Task Referrerpolicy_attributes_govern_image_and_script_requests()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/dir/a", "<title>A</title><img src=/none.png referrerpolicy=no-referrer><img src=/doc.png><script src=/s.js referrerpolicy=origin></script>");
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg==");
        site.Respond("/none.png", "200 OK", "image/png", png);
        site.Respond("/doc.png", "200 OK", "image/png", png);
        site.Respond("/s.js", "200 OK", "text/javascript", "");
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/dir/a"))).IsOk.Should().BeTrue();

        site.Request("/none.png").Header("Referer").Should().BeNull();
        site.Request("/doc.png").Header("Referer").Should().Be(site.Url("/dir/a"));
        site.Request("/s.js").Header("Referer").Should().Be(site.Origin + "/");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/urls-and-fetching.html#referrer-policy-attributes", "2.5.6")]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#dom-request", "5.4")]
    public async Task Script_inserted_requests_use_their_own_referrer_policy_before_the_document_policy()
    {
        using var site = await RecordingSite.StartAsync();
        const string Insert = """
            function add(tag, attrs) { var e = document.createElement(tag); for (var k in attrs) e.setAttribute(k, attrs[k]); document.body.append(e); return e; }
            add('img', { src: '/i.png', referrerpolicy: 'no-referrer' });
            add('img', { src: '/plain.png' });
            add('script', { src: '/s.js', referrerpolicy: 'origin' });
            add('link', { rel: 'stylesheet', href: '/c.css', referrerpolicy: 'origin' });
            add('link', { rel: 'preload', as: 'image', href: '/p.png', referrerpolicy: 'no-referrer' });
            add('iframe', { src: '/f', referrerpolicy: 'origin' });
            fetch('/fetch-origin', { referrerPolicy: 'origin' });
            fetch(new Request('/request-none', { referrerPolicy: 'no-referrer' }));
            fetch('/fetch-referrer', { referrer: '/dir/other' });
            fetch('/fetch-empty', { referrer: '' });
            """;
        site.Respond("/dir/a", "200 OK", "text/html", $"<title>A</title><body><script>{Insert}</script>", "Referrer-Policy: unsafe-url\r\n");
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg==");
        foreach (var path in new[] { "/i.png", "/plain.png", "/p.png" })
        {
            site.Respond(path, "200 OK", "image/png", png);
        }

        site.Respond("/s.js", "200 OK", "text/javascript", "");
        site.Respond("/c.css", "200 OK", "text/css", "");
        site.Html("/f", "<title>F</title>");
        foreach (var path in new[] { "/fetch-origin", "/request-none", "/fetch-referrer", "/fetch-empty" })
        {
            site.Respond(path, "200 OK", "text/plain", "");
        }

        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(site.Url("/dir/a"))).IsOk.Should().BeTrue();
        for (var i = 0; i < 5; i++)
        {
            await session.WaitForResourceFetchesAsync();
            await session.AdvanceAsync();
        }

        var origin = site.Origin + "/";
        site.Request("/i.png").Header("Referer").Should().BeNull();
        site.Request("/plain.png").Header("Referer").Should().Be(site.Url("/dir/a"));
        site.Request("/s.js").Header("Referer").Should().Be(origin);
        site.Request("/c.css").Header("Referer").Should().Be(origin);
        site.Request("/p.png").Header("Referer").Should().BeNull();
        site.Request("/f").Header("Referer").Should().Be(origin);
        site.Request("/fetch-origin").Header("Referer").Should().Be(origin);
        site.Request("/request-none").Header("Referer").Should().BeNull();
        site.Request("/fetch-referrer").Header("Referer").Should().Be(site.Url("/dir/other"));
        site.Request("/fetch-empty").Header("Referer").Should().BeNull();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/links.html#following-hyperlinks-2", "4.6.4")]
    public async Task A_script_inserted_anchor_uses_its_referrerpolicy_when_clicked()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/dir/a", "<title>A</title><body><script>var a = document.createElement('a'); a.href = '/b'; a.referrerPolicy = 'origin'; document.body.append(a); a.click()</script>");
        site.Html("/b", "<title>B</title>");
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(site.Url("/dir/a"))).Value.Title.Should().Be("B");

        site.Request("/b").Header("Referer").Should().Be(site.Origin + "/");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/system-state.html#dom-navigator-languages", "8.10.1.4")]
    public async Task Embedder_languages_set_accept_language_and_navigator_languages()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/", "<title></title><script>document.title = navigator.language + '|' + navigator.languages.join(',')</script>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(800, 600), 16) { Languages = ["fr-CA", "fr", "en"] });

        var result = await session.NavigateLoadedAsync(site.Url("/"));

        result.Value.Title.Should().Be("fr-CA|fr-CA,fr,en");
        site.Request("/").Header("Accept-Language").Should().Be("fr-CA,fr;q=0.9,en;q=0.8");
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#http-redirect-fetch", "4.4")]
    [DataRow("303 See Other", "GET")]
    [DataRow("302 Found", "GET")]
    [DataRow("307 Temporary Redirect", "POST")]
    [DataRow("308 Permanent Redirect", "POST")]
    public async Task A_redirected_form_post_keeps_or_drops_the_method(string status, string method)
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/form", "<title>Form</title><form method=post action=/submit><input name=q value=x><button style='width:80px;height:30px'>go</button></form>");
        site.Respond("/submit", status, null, "", "Location: /done\r\n");
        site.Html("/done", "<title>Done</title>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/form"));

        (await session.ClickAsync("button")).Value.Title.Should().Be("Done");

        var done = site.Request("/done");
        done.Method.Should().Be(method);
        done.Header("Referer").Should().Be(site.Url("/form"));
        done.Header("Origin").Should().Be(method == "POST" ? site.Origin : null);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#create-navigation-params-by-fetching", "7.4.5")]
    public async Task A_page_stays_live_after_its_link_leads_to_no_content_or_a_download()
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/a", "<title>A</title><script>var n = 0; document.addEventListener('click', () => { document.title = 'A' + ++n })</script>"
            + "<a id=empty href=/empty style='display:block;height:30px'>e</a><a id=file href=/file.bin style='display:block;height:30px'>f</a>"
            + "<a id=next href=/b style='display:block;height:30px'>b</a>");
        site.Respond("/empty", "204 No Content", null, "");
        site.Respond("/file.bin", "200 OK", "application/octet-stream", [0x00, 0x01]);
        site.Html("/b", "<title>B</title>");
        await using var session = new PageSession();
        await session.NavigateLoadedAsync(site.Url("/a"));

        var empty = await session.ClickAsync("#empty");
        var file = await session.ClickAsync("#file");
        var next = await session.ClickAsync("#next");

        empty.Value.Title.Should().Be("A1");
        empty.Value.Navigation.Should().Be(new NavigationResult.NoContent(204));
        file.Value.Title.Should().Be("A2");
        file.Value.Navigation.Should().BeOfType<NavigationResult.Download>();
        next.Value.Title.Should().Be("B");
        next.Value.History.Should().Equal(site.Url("/a"), site.Url("/b"));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#read-xml", "7.5.2")]
    [DataRow("application/xml", "<root><item id='i'>text</item></root>", "#i", "text")]
    [DataRow("image/svg+xml", "<svg xmlns='http://www.w3.org/2000/svg' width='10' height='10'><title>Pic</title><rect id='r' width='5' height='5'/></svg>", "#r", "")]
    public async Task An_xml_document_without_html_elements_loads_and_renders(string type, string body, string selector, string text)
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/doc", "200 OK", type, body);
        await using var session = new PageSession();

        var result = await session.NavigateLoadedAsync(site.Url("/doc"));

        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
        (await session.QueryAsync(selector)).Single().Text.Should().Be(text);
        using var bitmap = await session.ExportFrameAsync(CancellationToken.None);
        bitmap.Width.Should().Be(800);
        await session.GetAccessibilityTreeAsync();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#read-xml", "7.5.2")]
    public async Task A_malformed_xml_document_still_loads()
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/bad", "200 OK", "application/xml", "<root><open></root>");
        await using var session = new PageSession();

        var result = await session.NavigateLoadedAsync(site.Url("/bad"));

        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
        result.Value.HttpStatus.Should().Be(200);
        using var bitmap = await session.ExportFrameAsync(CancellationToken.None);
    }

    [SpecFact]
    [Spec("referrer-policy", "https://w3c.github.io/webappsec-referrer-policy/#referrer-policy-strict-origin-when-cross-origin", "3.8")]
    public async Task The_default_policy_sends_only_the_origin_across_origins()
    {
        using var site = await RecordingSite.StartAsync();
        var port = site.Origin[(site.Origin.LastIndexOf(':') + 1)..];
        site.Html("/dir/a", $"<title>A</title><img src=http://localhost:{port}/dot.png>");
        site.Respond("/dot.png", "200 OK", "image/png", Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg=="));
        await using var session = new PageSession();

        await session.NavigateLoadedAsync(site.Url("/dir/a"));

        site.Request("/dot.png").Header("Referer").Should().Be(site.Origin + "/");
    }
}
