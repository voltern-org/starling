// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Net;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A frame's document fetch follows redirects with the scheme rule on
/// every hop, is capped and bounded, and ends with the frame and the page.</summary>
[TestClass]
[TestCategory("MemoryIntensive")]
[DoNotParallelize]
public sealed class FrameFetchGuardTests
{
    private const string RedirectFetch = "https://fetch.spec.whatwg.org/#http-redirect-fetch";
    private const string Unload = "https://html.spec.whatwg.org/multipage/document-lifecycle.html#unloading-documents";

    private string _directory = string.Empty;

    [TestInitialize]
    public void CreateFiles()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"starling-frame-guard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "leak.html"), "<body>leaked<script>fetch(location.search.slice(1));</script>");
    }

    [TestCleanup]
    public void DeleteFiles() => Directory.Delete(_directory, recursive: true);

    private string FileUrl(string name) => new Uri(Path.Combine(_directory, name)).AbsoluteUri;

    // The parser loads its frames while the event loop waits. Script that runs after
    // the page loads starts a load that completes as a task.
    private static async Task<string> FrameOutcomeAsync(ImageRouteServer server, string src, string inserter)
    {
        var report = """
            function report(frame) {
              var doc = frame.contentDocument;
              document.getElementById('out').textContent = doc === null ? 'error' : 'doc:' + doc.body.textContent + ':' + frame.contentWindow.location.pathname;
            }
            """;
        server.Page("/page", inserter == "parser"
            ? $$"""
                <p id=out>waiting</p><iframe id=frame src="{{src}}"></iframe>
                <script>{{report}} var frame = document.getElementById('frame'); frame.onload = function () { report(frame); };</script>
                """
            : $$"""
                <p id=out>waiting</p>
                <script>{{report}}
                  window.onload = function () {
                    var frame = document.createElement('iframe');
                    frame.onload = function () { report(frame); };
                    document.body.appendChild(frame);
                    frame.src = '{{src}}';
                  };
                </script>
                """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        return await SettleAsync(session);
    }

    private static async Task<string> SettleAsync(PageSession session)
    {
        var text = "";
        for (var step = 0; step < 20 && (text = (await session.QueryAsync("#out")).Single().Text) == "waiting"; step++)
        {
            await session.WaitForResourceFetchesAsync();
            await session.AdvanceAsync();
        }

        return text;
    }

    private static byte[] Redirect(string location) =>
        ImageRouteServer.Response(302, "text/plain", [], $"Location: {location}\r\n");

    // A body over the cap, with or without a Content-Length that announces it.
    private static byte[] Oversized(string contentType, string prefix, bool declared)
    {
        const int length = GuardedFetch.MaxResponseBytes + 1;
        var size = declared ? $"Content-Length: {length}\r\n" : "";
        var header = $"HTTP/1.1 200 X\r\nContent-Type: {contentType}\r\n{size}Connection: close\r\n\r\n";
        var response = new byte[header.Length + length];
        var written = Encoding.ASCII.GetBytes(header + prefix, response);
        response.AsSpan(written).Fill((byte)' ');
        return response;
    }

    [SpecFact]
    [Spec("fetch", RedirectFetch, "4.4")]
    [DataRow("script")]
    [DataRow("parser")]
    public async Task A_frame_follows_a_redirect_and_shows_the_final_document(string inserter)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/hop", () => Redirect("/final"));
        server.Page("/final", "final");

        (await FrameOutcomeAsync(server, "/hop", inserter)).Should().Be("doc:final:/final");
    }

    [SpecFact]
    [Spec("fetch", RedirectFetch, "4.4")]
    [DataRow("script")]
    [DataRow("parser")]
    public async Task A_frame_redirected_to_a_file_fails_like_an_unreachable_server(string inserter)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/to-file", () => Redirect(FileUrl("leak.html") + "?" + server.Origin + "/beacon"));
        server.Raw("/to-nowhere", () => Redirect("http://127.0.0.1:1/nowhere"));

        var toFile = await FrameOutcomeAsync(server, "/to-file", inserter);
        var toNowhere = await FrameOutcomeAsync(server, "/to-nowhere", inserter);

        toFile.Should().Be(toNowhere);
        toFile.Should().Be("error");
        server.Hits("/beacon").Should().Be(0);
    }

    [SpecFact]
    [Spec("fetch", RedirectFetch, "4.4")]
    [DataRow("script")]
    [DataRow("parser")]
    public async Task A_frame_redirected_too_many_times_fails(string inserter)
    {
        using var server = await ImageRouteServer.StartAsync();
        for (var hop = 0; hop < 21; hop++)
        {
            var next = $"/r{hop + 1}";
            server.Raw($"/r{hop}", () => Redirect(next));
        }

        server.Page("/r21", "final");

        (await FrameOutcomeAsync(server, "/r0", inserter)).Should().Be("error");
        (await FrameOutcomeAsync(server, "/r1", inserter)).Should().Be("doc:final:/r21");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#the-x-frame-options-header", "7.1.1")]
    [DataRow("script")]
    [DataRow("parser")]
    public async Task X_frame_options_applies_to_the_redirect_target(string inserter)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Raw("/hop", () => Redirect("/denied"));
        server.Raw("/denied", () => ImageRouteServer.Response(200, "text/html", "denied"u8.ToArray(), "X-Frame-Options: DENY\r\n"));

        (await FrameOutcomeAsync(server, "/hop", inserter)).Should().Be("error");
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#concept-fetch", "4.1")]
    [DataRow("script", true)]
    [DataRow("script", false)]
    [DataRow("parser", false)]
    public async Task An_oversized_frame_document_fails(string inserter, bool declared)
    {
        using var server = await ImageRouteServer.StartAsync();
        var response = Oversized("text/html", "", declared);
        server.Raw("/huge", () => response);

        (await FrameOutcomeAsync(server, "/huge", inserter)).Should().Be("error");
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#concept-fetch", "4.1")]
    public async Task An_oversized_script_of_a_frame_document_does_not_run()
    {
        using var server = await ImageRouteServer.StartAsync();
        var response = Oversized("text/javascript", "window.ran = true;", declared: false);
        server.Raw("/huge.js", () => response);
        server.Page("/framed", "<script src='/huge.js'></script><script>document.body.textContent = window.ran ? 'ran' : 'skipped';</script>");

        (await FrameOutcomeAsync(server, "/framed", "script")).Should().Be("doc:skipped:/framed");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/parsing.html#scriptEndTag", "13.2.6.4.8")]
    [DataRow("script")]
    [DataRow("parser")]
    public async Task A_held_script_of_a_frame_document_runs_once_it_arrives_and_the_frame_loads(string inserter)
    {
        using var server = await ImageRouteServer.StartAsync();
        server.Hold("/held.js");
        server.Raw("/held.js", () => ImageRouteServer.Response(200, "text/javascript", "window.ran = true;"u8.ToArray()));
        server.Page("/framed", "<script src='/held.js'></script><script>document.body.textContent = window.ran ? 'after' : 'skipped';</script>");

        var outcome = FrameOutcomeAsync(server, "/framed", inserter);
        await server.Requested("/held.js").WaitAsync(TimeSpan.FromSeconds(10));
        server.Release("/held.js");

        (await outcome.WaitAsync(TimeSpan.FromSeconds(30))).Should().Be("doc:after:/framed");
    }

    private static async Task<(ImageRouteServer Server, PageSession Session)> StartHeldFrameAsync(string change)
    {
        var server = await ImageRouteServer.StartAsync();
        server.Hold("/held");
        server.Page("/next", "<p id=out>next</p>");
        server.Page("/other", "other");
        server.Page("/page", "<p id=out>page</p><script>var f; document.addEventListener('click', function () {"
            + $" if (f) {{ {change} return; }}"
            + " f = document.createElement('iframe'); f.src = '/held'; document.body.appendChild(f); });</script>");
        var session = new PageSession(new RenderOptions(new ViewportSize(100, 60), 16));
        (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
        await session.ClickAsync("#out");
        await session.AdvanceAsync();
        await server.Requested("/held").WaitAsync(TimeSpan.FromSeconds(10));
        return (server, session);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-sequences.html#destroy-a-child-navigable", "7.3.1")]
    [DataRow("f.remove();")]
    [DataRow("f.src = '/other';")]
    [DataRow("f.src = 'file:///etc/hosts';")]
    public async Task Removing_or_repointing_a_frame_aborts_its_document_fetch(string change)
    {
        var (server, session) = await StartHeldFrameAsync(change);
        using (server)
        {
            await using (session)
            {
                await session.ClickAsync("#out");
                await session.AdvanceAsync();

                await server.Aborted("/held").WaitAsync(TimeSpan.FromSeconds(10));
                await session.WaitForResourceFetchesAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    [SpecFact]
    [Spec("html", Unload, "7.5")]
    public async Task Navigating_the_page_aborts_a_frame_document_fetch()
    {
        var (server, session) = await StartHeldFrameAsync("");
        using (server)
        {
            await using (session)
            {
                (await session.NavigateLoadedAsync(server.Origin + "/next")).IsOk.Should().BeTrue();

                await server.Aborted("/held").WaitAsync(TimeSpan.FromSeconds(10));
                (await session.QueryAsync("#out")).Single().Text.Should().Be("next");
            }
        }
    }

    [SpecFact]
    [Spec("html", Unload, "7.5")]
    public async Task Disposing_the_session_aborts_a_frame_document_fetch()
    {
        var (server, session) = await StartHeldFrameAsync("");
        using (server)
        {
            await session.DisposeAsync();

            await server.Aborted("/held").WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#scheme-fetch", "4.3")]
    [DataRow("device")]
    [DataRow("directory")]
    [DataRow("pipe")]
    [DataRow("link-to-pipe")]
    [DataRow("link-to-device")]
    public async Task A_file_page_framing_what_is_not_a_regular_file_shows_the_error_document(string kind)
    {
        var src = LocalFiles.Make(kind, _directory, "target.html");
        var page = Path.Combine(_directory, "page.html");
        File.WriteAllText(page, $$"""
            <p id=out>waiting</p>
            <iframe id=frame src="{{src}}"></iframe>
            <script>
              var frame = document.getElementById('frame');
              frame.onload = function () { document.getElementById('out').textContent = frame.contentDocument === null ? 'error' : 'doc'; };
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16));

        var shown = await Task.Run(async () =>
        {
            (await session.NavigateLoadedAsync(new Uri(page).AbsoluteUri)).IsOk.Should().BeTrue();
            return await SettleAsync(session);
        }).WaitAsync(TimeSpan.FromSeconds(10));

        shown.Should().Be("error");
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#scheme-fetch", "4.3")]
    public async Task No_embedding_or_navigation_lets_an_http_page_load_a_file_document()
    {
        using var server = await ImageRouteServer.StartAsync();
        string Leak(int beacon) => FileUrl("leak.html") + "?" + server.Origin + "/beacon" + beacon;
        server.Page("/child", "child");
        server.Page("/page", $$"""
            <p id=out>waiting</p>
            <object data="{{Leak(1)}}"></object>
            <embed src="{{Leak(2)}}">
            <iframe srcdoc="<iframe src='{{Leak(3)}}'></iframe>"></iframe>
            <iframe id=child src="/child"></iframe>
            <script>
              function loaded(f) { return new Promise(resolve => { f.onload = () => resolve(f); }); }
              function frame(src) {
                var f = document.createElement('iframe');
                document.body.appendChild(f);
                var ready = loaded(f);
                f.src = src;
                return ready;
              }
              var old = document.createElement('frame');
              document.body.appendChild(old);
              old.src = '{{Leak(4)}}';
              frame('data:text/html,<iframe src="{{Leak(5)}}"></iframe>');
              var blob = frame(URL.createObjectURL(new Blob(['<iframe src="{{Leak(6)}}"></iframe>'], { type: 'text/html' })));
              var js = frame('javascript:\'<iframe src="{{Leak(7)}}"></iframe>\'');
              function frames(f) { return f.contentDocument === null ? 'error' : f.contentDocument.getElementsByTagName('iframe').length; }
              window.onload = function () {
                var child = document.getElementById('child');
                Promise.all([loaded(child), blob, js]).then(loadedFrames => {
                  document.getElementById('out').textContent = loadedFrames.map(frames).join(' ');
                });
                child.contentWindow.location.href = '{{Leak(8)}}';
              };
            </script>
            """);
        await using (var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16)))
        {
            (await session.NavigateLoadedAsync(server.Origin + "/page")).IsOk.Should().BeTrue();
            // The child's file navigation shows an opaque error document. The blob: frame and
            // the javascript: frame's string result each hold the file frame.
            (await SettleAsync(session)).Should().Be("error 1 1");
            await session.WaitForResourceFetchesAsync();
        }

        var page = Path.Combine(_directory, "page.html");
        File.WriteAllText(page, $"<iframe src='{Leak(9)}'></iframe>");
        await using (var session = new PageSession(new RenderOptions(new ViewportSize(80, 80), 16)))
        {
            (await session.NavigateLoadedAsync(new Uri(page).AbsoluteUri)).IsOk.Should().BeTrue();
            await server.Requested("/beacon9").WaitAsync(TimeSpan.FromSeconds(10));
        }

        Enumerable.Range(1, 8).Select(beacon => server.Hits("/beacon" + beacon)).Should().AllBeEquivalentTo(0);
    }
}
