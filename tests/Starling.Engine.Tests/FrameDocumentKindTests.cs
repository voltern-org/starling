// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A frame's response becomes the same kind of document a top-level navigation makes of it.</summary>
[TestClass]
public sealed class FrameDocumentKindTests
{
    private const string Describe = """
        <script>
        function describe(frame) {
          var doc = frame.contentDocument;
          document.title = [doc.URL.replace(location.origin, ''), doc.contentType,
            doc.body ? doc.body.innerHTML : doc.documentElement.localName].join('|');
        }
        </script>
        """;

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg==");

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#loading-a-document", "7.5")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#read-text", "7.5.3")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#read-xml", "7.5.2")]
    [Spec("mimesniff", "https://mimesniff.spec.whatwg.org/#rules-for-identifying-an-unknown-mime-type", "7.1")]
    [DataRow("200 OK", "text/plain", "<b>x</b>", "", "text/plain|<pre>&lt;b&gt;x&lt;/b&gt;</pre>")]
    [DataRow("200 OK", "application/json", "{\"a\":1}", "", "application/json|<pre>{\"a\":1}</pre>")]
    [DataRow("200 OK", null, "<html><b>x</b>", "X-Content-Type-Options: nosniff\r\n", "text/plain|<pre>&lt;html&gt;&lt;b&gt;x&lt;/b&gt;</pre>")]
    [DataRow("200 OK", null, "<html><b>x</b>", "", "text/html|<b>x</b>")]
    [DataRow("200 OK", "application/xml", "<root/>", "", "application/xml|root")]
    [DataRow("404 Not Found", "text/html", "<!doctype html><p>gone</p>", "", "text/html|<p>gone</p>")]
    [DataRow("500 Internal Server Error", "text/html", "<!doctype html><p>broken</p>", "", "text/html|<p>broken</p>")]
    public async Task A_frame_response_becomes_the_document_its_type_calls_for(string status, string? contentType, string body, string headers, string expected)
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/doc", status, contentType, body, headers);
        site.Html("/", "<title></title>" + Describe + "<iframe src=/doc onload='describe(this)'></iframe>");
        await using var session = new PageSession();

        var result = await session.NavigateLoadedAsync(site.Url("/"));

        result.Value.Title.Should().Be("/doc|" + expected);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#read-media", "7.5.4")]
    [DataRow("image/png", "img", "")]
    [DataRow("video/mp4", "video", " controls=\"\" autoplay=\"\"")]
    [DataRow("audio/mpeg", "audio", " controls=\"\" autoplay=\"\"")]
    public async Task A_frame_image_audio_or_video_response_shows_a_media_document(string contentType, string element, string attributes)
    {
        using var site = await RecordingSite.StartAsync();
        site.Respond("/media", "200 OK", contentType, contentType == "image/png" ? Png : []);
        site.Html("/", "<title></title>" + Describe + "<iframe src=/media onload='describe(this)'></iframe>");
        await using var session = new PageSession();

        var result = await session.NavigateLoadedAsync(site.Url("/"));

        var close = element == "img" ? "" : $"</{element}>";
        result.Value.Title.Should().Be($"/media|{contentType}|<{element} src=\"{site.Url("/media")}\"{attributes}>{close}");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#attempt-to-populate-the-history-entry's-document", "7.4.5")]
    [DataRow("204 No Content", null, "", "")]
    [DataRow("205 Reset Content", null, "", "")]
    [DataRow("200 OK", "application/octet-stream", "\u0000\u0001", "")]
    [DataRow("200 OK", "text/html", "<p>file", "Content-Disposition: attachment\r\n")]
    public async Task A_frame_keeps_its_document_and_fires_no_load_for_no_content_or_a_download(
        string status, string? contentType, string body, string headers)
    {
        using var site = await RecordingSite.StartAsync();
        site.Html("/first", "<p>first</p>");
        site.Respond("/second", status, contentType, body, headers);
        site.Html("/", "<title></title>" + Describe + """
            <iframe src=/first></iframe>
            <script>
            var frame = document.querySelector('iframe'), loads = 0;
            frame.onload = function () {
              loads++;
              describe(frame);
              document.title += '|' + loads;
              if (loads === 1) { frame.src = '/second'; }
            };
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);

        await session.NavigateLoadedAsync(site.Url("/"));
        await session.WaitForResourceFetchesAsync();
        var state = await session.AdvanceAsync(clock, 1000);

        site.RequestCount("/second").Should().Be(1);
        state.Title.Should().Be("/first|text/html|<p>first</p>|1");
    }
}
