// SPDX-License-Identifier: Apache-2.0
using System.Net;
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>An iframe <c>srcdoc</c> document: its URL, origin, sandbox, inherited
/// policies and loading. The parent page reports what it and the frame saw as its title.</summary>
[TestClass]
public sealed class SrcdocFrameTests
{
    private const string IframeAttributes = "https://html.spec.whatwg.org/multipage/iframe-embed-object.html#process-the-iframe-attributes";
    private const string DetermineOrigin = "https://html.spec.whatwg.org/multipage/document-sequences.html#determining-the-origin";
    private const string PolicyContainer = "https://html.spec.whatwg.org/multipage/browsers.html#determining-navigation-params-policy-container";
    private const string Sandboxing = "https://html.spec.whatwg.org/multipage/browsers.html#sandboxing";

    // Shows every message the page receives as the title, sorted.
    private const string Messages = """
        <script>
        var seen = [];
        addEventListener('message', function (e) { seen.push(String(e.data)); seen.sort(); document.title = seen.join(' '); });
        </script>
        """;

    private static string Srcdoc(string html) => WebUtility.HtmlEncode(html);

    private static PageSession NewSession() => new(new RenderOptions(new ViewportSize(200, 200), 16));

    [SpecFact]
    [Spec("html", DetermineOrigin, "7.3.1.1")]
    public async Task A_srcdoc_document_shares_its_parents_origin()
    {
        using var origins = await FrameOrigins.StartAsync();
        var parent = origins.OnA("/parent.html", $$"""
            <title>parent</title>
            <iframe srcdoc="{{Srcdoc("<p id=p>child</p><script>window.saw = [self.origin, parent.document.title].join();</script>")}}"></iframe>
            <script>
            addEventListener('load', function () {
              var f = document.querySelector('iframe');
              document.title = [f.contentWindow.saw, f.contentDocument.getElementById('p').textContent, self.origin].join('|');
            });
            </script>
            """);
        await using var session = NewSession();

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be($"{origins.A},parent|child|{origins.A}");
    }

    [SpecFact]
    [Spec("html", Sandboxing, "7.1.5")]
    public async Task A_srcdoc_frame_sandboxed_without_allow_same_origin_is_opaque()
    {
        using var origins = await FrameOrigins.StartAsync();
        const string Child = """
            <script>
            var r;
            try { r = parent.document.title; } catch (e) { r = e.name; }
            parent.postMessage(self.origin + ',' + r, '*');
            </script>
            """;
        var parent = origins.OnA("/parent.html", Messages + $$"""
            <iframe sandbox="allow-scripts" srcdoc="{{Srcdoc(Child)}}"></iframe>
            <script>
            addEventListener('load', function () {
              seen.push('contentDocument:' + document.querySelector('iframe').contentDocument);
              seen.sort();
              document.title = seen.join(' ');
            });
            </script>
            """);
        await using var session = NewSession();

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("contentDocument:null null,SecurityError");
    }

    [SpecFact]
    [Spec("html", Sandboxing, "7.1.5")]
    public async Task A_srcdoc_frame_follows_its_sandbox_flags()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/landed.html", "<title>landed</title>");
        const string Scripted = "<script>parent.postMessage('ran', '*');</script>";
        const string Form = """
            <form action="/submitted"></form>
            <script>
            document.forms[0].submit();
            var nav;
            try { window.top.location.href = '/landed.html'; nav = 'navigated'; } catch (e) { nav = e.name; }
            parent.postMessage('form-frame,' + nav, '*');
            </script>
            """;
        var parent = origins.OnA("/parent.html", Messages + $$"""
            <iframe sandbox="allow-same-origin" srcdoc="{{Srcdoc(Scripted)}}"></iframe>
            <iframe sandbox="allow-scripts" srcdoc="{{Srcdoc(Form)}}"></iframe>
            """);
        await using var session = NewSession();

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Url.Should().Be(parent);
        loaded.Value.Title.Should().Be("form-frame,SecurityError");
        origins.Requests.Should().NotContain(path => path.StartsWith("/submitted", StringComparison.Ordinal) || path == "/landed.html");
    }

    [SpecFact]
    [Spec("html", PolicyContainer, "7.4.2.2")]
    [Spec("csp", "https://w3c.github.io/webappsec-csp/#directive-frame-src", "6.1.6")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#the-x-frame-options-header", "7.6.1")]
    public async Task A_srcdoc_document_inherits_its_parents_content_security_policy()
    {
        using var origins = await FrameOrigins.StartAsync();
        const string Child = """
            <script>parent.postMessage('unnonced', '*');</script>
            <script nonce="n1">
            var tt;
            try { document.body.innerHTML = '<b>x</b>'; tt = 'assigned'; } catch (e) { tt = e.name; }
            parent.postMessage('nonced,' + tt, '*');
            </script>
            """;
        var parent = origins.OnA("/parent.html", $$"""
            <script nonce="n1">
            var seen = [];
            addEventListener('message', function (e) { seen.push(String(e.data)); seen.sort(); document.title = seen.join(' '); });
            </script>
            <iframe srcdoc="{{Srcdoc(Child)}}"></iframe>
            """, "Content-Security-Policy: script-src 'nonce-n1'; frame-src 'none'; child-src 'none'; require-trusted-types-for 'script'\r\nX-Frame-Options: DENY\r\n");
        await using var session = NewSession();

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("nonced,TypeError");
    }

    [SpecFact]
    [Spec("html", PolicyContainer, "7.4.2.2")]
    [Spec("referrer-policy", "https://w3c.github.io/webappsec-referrer-policy/#determine-requests-referrer", "8.3")]
    public async Task A_srcdoc_document_inherits_its_parents_referrer_policy()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/echo", "echo");
        var parent = origins.OnA("/parent.html", $$"""
            <iframe srcdoc="{{Srcdoc("<script>fetch('/echo').then(function () { parent.document.title = 'fetched'; });</script>")}}"></iframe>
            """, "Referrer-Policy: no-referrer\r\n");
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);
        await session.AdvanceAsync();

        (await session.QueryAsync("title")).Single().Text.Should().Be("fetched");
        origins.RefererHeaders["/echo"].Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", IframeAttributes, "4.8.5")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/iframe-embed-object.html#an-iframe-srcdoc-document", "4.8.5")]
    public async Task A_srcdoc_document_has_the_about_srcdoc_url_its_parent_as_referrer_and_no_quirks_mode()
    {
        using var origins = await FrameOrigins.StartAsync();
        var parent = origins.OnA("/parent.html", $$"""
            <iframe srcdoc="{{Srcdoc("<p>no doctype</p>")}}"></iframe>
            <script>
            addEventListener('load', function () {
              var w = document.querySelector('iframe').contentWindow;
              document.title = [w.document.URL, w.location.href, w.document.referrer, w.document.compatMode].join('|');
            });
            </script>
            """);
        await using var session = NewSession();

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be($"about:srcdoc|about:srcdoc|{parent}|CSS1Compat");
    }

    [SpecFact]
    [Spec("html", IframeAttributes, "4.8.5")]
    public async Task Removing_srcdoc_loads_src_and_setting_it_mid_load_cancels_the_src_load()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", "<script>parent.postMessage('child', '*');</script>");
        origins.OnA("/late.html", "<script>parent.postMessage('late', '*');</script>");
        var parent = origins.OnA("/parent.html", Messages + $$"""
            <iframe id="a" src="/child.html" srcdoc="{{Srcdoc("<script>parent.postMessage('srcdoc', '*');</script>")}}"></iframe>
            <iframe id="b"></iframe>
            <script>
            addEventListener('load', function () {
              document.getElementById('a').removeAttribute('srcdoc');
              var b = document.getElementById('b');
              b.src = '/late.html';
              b.srcdoc = "<script>parent.postMessage('replaced', '*');<\/script>";
            });
            </script>
            """);
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);
        await session.WaitForResourceFetchesAsync();
        await session.AdvanceAsync();
        await session.WaitForResourceFetchesAsync();
        await session.AdvanceAsync();

        (await session.QueryAsync("title")).Single().Text.Should().Be("child replaced srcdoc");
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#scheme-fetch", "4.2")]
    public async Task A_srcdoc_frame_of_an_http_page_reads_no_file_urls()
    {
        using var origins = await FrameOrigins.StartAsync();
        var file = Path.Combine(Path.GetTempPath(), "starling-srcdoc-" + Guid.NewGuid() + ".txt");
        File.WriteAllText(file, "secret");
        try
        {
            var fileUrl = new Uri(file).AbsoluteUri;
            var child = $$"""
                <script>
                fetch('{{fileUrl}}').then(function (r) { return r.text(); }).then(
                  function (t) { parent.postMessage('read:' + t, '*'); }, function (e) { parent.postMessage('fetch:' + e.name, '*'); });
                </script>
                """;
            var parent = origins.OnA("/parent.html", Messages + $$"""<iframe srcdoc="{{Srcdoc(child)}}"></iframe>""");
            await using var session = NewSession();

            await session.NavigateLoadedAsync(parent);
            await session.AdvanceAsync();

            (await session.QueryAsync("title")).Single().Text.Should().Be("fetch:TypeError");
        }
        finally
        {
            File.Delete(file);
        }
    }
}
