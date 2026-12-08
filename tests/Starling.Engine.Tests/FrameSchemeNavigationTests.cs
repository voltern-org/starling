// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Frames at about:blank, data:, blob: and javascript: URLs: the document each
/// shows, its origin and policies, and the load events. The parent page reports what it
/// saw as its title.</summary>
[TestClass]
public sealed class FrameSchemeNavigationTests
{
    private const string IframeAttributes = "https://html.spec.whatwg.org/multipage/iframe-embed-object.html#process-the-iframe-attributes";
    private const string DetermineOrigin = "https://html.spec.whatwg.org/multipage/document-sequences.html#determining-the-origin";
    private const string PolicyContainer = "https://html.spec.whatwg.org/multipage/browsers.html#determining-navigation-params-policy-container";
    private const string JavaScriptUrl = "https://html.spec.whatwg.org/multipage/browsing-the-web.html#evaluate-a-javascript:-url";

    private const string Messages = """
        <script nonce="n1">
        var seen = [];
        function note(m) { seen.push(String(m)); seen.sort(); document.title = seen.join(' '); }
        addEventListener('message', function (e) { note(e.data); });
        </script>
        """;

    private static PageSession NewSession() => new(new RenderOptions(new ViewportSize(200, 200), 16));

    private static async Task<string> TitleAfterTasksAsync(PageSession session)
    {
        for (var i = 0; i < 3; i++)
        {
            await session.WaitForResourceFetchesAsync();
            await session.AdvanceAsync();
        }

        return (await session.QueryAsync("title")).Single().Text;
    }

    [SpecFact]
    [Spec("html", DetermineOrigin, "7.3.1.1")]
    public async Task A_data_frame_document_has_an_opaque_origin()
    {
        using var origins = await FrameOrigins.StartAsync();
        var parent = origins.OnA("/parent.html", Messages + """
            <iframe src="data:text/html,%3Cp%3Edata%3C/p%3E%3Cscript%3Eparent.postMessage(self.origin, '*')%3C/script%3E"></iframe>
            <script>
            document.querySelector('iframe').onload = function () { note('load:' + this.contentDocument); };
            </script>
            """);
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);

        (await TitleAfterTasksAsync(session)).Should().Be("load:null null");
    }

    [SpecFact]
    [Spec("html", PolicyContainer, "7.4.2.2")]
    public async Task A_data_frame_document_has_a_copy_of_its_parents_policies()
    {
        using var origins = await FrameOrigins.StartAsync();
        var parent = origins.OnA("/parent.html", Messages + """
            <iframe src="data:text/html,%3Cscript nonce=n1%3Eparent.postMessage('nonced', '*')%3C/script%3E%3Cscript%3Eparent.postMessage('ran', '*')%3C/script%3E"></iframe>
            <script nonce="n1">
            document.querySelector('iframe').onload = function () { note('load'); };
            </script>
            """, "Content-Security-Policy: script-src 'nonce-n1'\r\n");
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);

        (await TitleAfterTasksAsync(session)).Should().Be("load nonced");
    }

    [SpecFact]
    [Spec("html", IframeAttributes, "4.8.5")]
    [Spec("html", DetermineOrigin, "7.3.1.1")]
    public async Task About_blank_on_a_loaded_frame_shows_a_new_document_of_the_parents_origin_and_base_url()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", "<p>child</p>");
        var parent = origins.OnA("/dir/parent.html", Messages + """
            <base href="/base/">
            <iframe src="/child.html"></iframe>
            <script>
            var f = document.querySelector('iframe');
            var loads = 0;
            f.onload = function () {
              loads++;
              if (loads == 1) { f.src = 'about:blank'; return; }
              note([loads, f.contentDocument.URL, f.contentWindow.origin, f.contentDocument.body.innerHTML,
                new URL(f.contentDocument.baseURI).pathname].join('|'));
            };
            </script>
            """);
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);

        (await TitleAfterTasksAsync(session)).Should().Be($"2|about:blank|{origins.A}||/base/");
    }

    [SpecFact]
    [Spec("html", JavaScriptUrl, "7.4.2.3.2")]
    public async Task A_javascript_src_runs_in_the_initial_document_and_its_string_result_replaces_it()
    {
        using var origins = await FrameOrigins.StartAsync();
        var parent = origins.OnA("/parent.html", Messages + """
            <title>parent</title>
            <iframe src="javascript:'<p id=r>' + parent.location.pathname + '</p>'"></iframe>
            <script>
            var f = document.querySelector('iframe');
            f.onload = function () {
              note([f.contentDocument.getElementById('r').textContent, f.contentDocument.URL, f.contentWindow.origin].join('|'));
            };
            </script>
            """);
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);

        (await TitleAfterTasksAsync(session)).Should().Be($"/parent.html|about:blank|{origins.A}");
    }

    [SpecFact]
    [Spec("csp", "https://w3c.github.io/webappsec-csp/#should-block-navigation-request", "4.2.4")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsers.html#sandboxing", "7.1.5")]
    public async Task A_javascript_src_does_not_run_under_the_parents_csp_or_a_frame_sandbox()
    {
        using var origins = await FrameOrigins.StartAsync();
        var csp = origins.OnA("/csp.html", Messages + """
            <iframe src="javascript:void(parent.note('ran'))"></iframe>
            <script nonce="n1">note('parent');</script>
            """, "Content-Security-Policy: script-src 'nonce-n1'\r\n");
        var sandboxed = origins.OnA("/sandboxed.html", Messages + """
            <iframe sandbox="allow-scripts" src="javascript:void(parent.note('opaque ran'))"></iframe>
            <iframe sandbox="allow-same-origin" src="javascript:void(parent.note('scriptless ran'))"></iframe>
            <iframe src="javascript:void(parent.note('plain ran'))"></iframe>
            """);
        await using var session = NewSession();

        await session.NavigateLoadedAsync(csp);
        var cspTitle = await TitleAfterTasksAsync(session);
        await session.NavigateLoadedAsync(sandboxed);
        var sandboxTitle = await TitleAfterTasksAsync(session);

        cspTitle.Should().Be("parent");
        sandboxTitle.Should().Be("plain ran");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#navigate", "7.4.2.2")]
    public async Task Script_navigates_a_frame_through_its_location_and_its_links()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/a.html", "<a id=l href=/c.html>c</a><script>parent.postMessage('a', '*');</script>");
        origins.OnA("/b.html", "<script>parent.postMessage('b', '*');</script>");
        origins.OnA("/c.html", "<script>parent.postMessage('c', '*');</script>");
        origins.OnA("/d.html", """
            <script>
            parent.postMessage('d', '*');
            location.href = "data:text/html,%3Cscript%3Eparent.postMessage('data:' + self.origin, '*')%3C/script%3E";
            </script>
            """);
        var parent = origins.OnA("/parent.html", Messages + """
            <iframe id="x" src="/a.html"></iframe><iframe id="y"></iframe><iframe id="z" src="/d.html"></iframe>
            <script>
            addEventListener('load', function () {
              document.getElementById('x').contentDocument.getElementById('l').click();
              document.getElementById('y').contentWindow.location = '/b.html';
            });
            </script>
            """);
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);

        (await TitleAfterTasksAsync(session)).Should().Be("a b c d data:null");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#create-a-document-for-inline-content", "7.4.6")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#cross-origin-objects", "7.2.3")]
    public async Task An_error_document_is_cross_origin_to_its_parent_and_a_real_about_blank_is_not()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", "<p>child</p>");
        var parent = origins.OnA("/parent.html", Messages + """
            <iframe id="refused" src="/child.html"></iframe><iframe id="blank" src="about:blank"></iframe>
            <script nonce="n1">
            function probe(f) {
              var r = [f.contentDocument === null ? 'null' : 'document'];
              try { r.push(f.contentWindow.location.href); } catch (e) { r.push(e.name); }
              try { r.push(f.contentWindow.document.body.localName); } catch (e) { r.push(e.name); }
              return r.join(',');
            }
            addEventListener('load', function () {
              note('refused=' + probe(document.getElementById('refused')));
              note('blank=' + probe(document.getElementById('blank')));
            });
            </script>
            """, "Content-Security-Policy: frame-src 'none'; script-src 'nonce-n1'\r\n");
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);

        (await TitleAfterTasksAsync(session)).Should().Be(
            "blank=document,about:blank,body refused=null,SecurityError,SecurityError");
    }

    [SpecFact]
    [Spec("url", "https://url.spec.whatwg.org/#concept-url-blob-entry", "4.4")]
    public async Task A_blob_frame_loads_its_entry_after_the_url_is_revoked()
    {
        using var origins = await FrameOrigins.StartAsync();
        var parent = origins.OnA("/parent.html", Messages + """
            <iframe></iframe>
            <script>
            addEventListener('load', function () {
              var f = document.querySelector('iframe');
              var url = URL.createObjectURL(new Blob(['<p id=b>blob</p>'], { type: 'text/html' }));
              f.onload = function () { note([f.contentDocument.getElementById('b').textContent, f.contentWindow.origin].join('|')); };
              f.src = url;
              URL.revokeObjectURL(url);
            });
            </script>
            """);
        await using var session = NewSession();

        await session.NavigateLoadedAsync(parent);

        (await TitleAfterTasksAsync(session)).Should().Be($"blob|{origins.A}");
    }
}
