// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Css.Properties;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A document's <c>base</c> element sets the base URL that every relative URL
/// in the document resolves against. Each page here sits at a deep route, and its
/// <c>base</c> points at <c>/assets/</c>, where the resources are.</summary>
[TestClass]
public sealed class DocumentBaseUrlTests
{
    private const string DocumentBaseUrl = "https://html.spec.whatwg.org/multipage/urls-and-fetching.html#document-base-url";
    private const string FrozenBaseUrl = "https://html.spec.whatwg.org/multipage/semantics.html#set-the-frozen-base-url";
    private const string FollowHyperlinks = "https://html.spec.whatwg.org/multipage/links.html#following-hyperlinks-2";
    private const string FormSubmission = "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#form-submission-algorithm";
    private const string ElementTarget = "https://html.spec.whatwg.org/multipage/links.html#get-an-element's-target";
    private const string FallbackBaseUrl = "https://html.spec.whatwg.org/multipage/urls-and-fetching.html#fallback-base-url";
    private const string CssImport = "https://drafts.csswg.org/css-cascade-5/#at-import";

    [SpecFact]
    [Spec("html", DocumentBaseUrl, "2.4.1")]
    [Spec("html", FrozenBaseUrl, "4.2.3")]
    [Spec("css-cascade-5", CssImport, "6.4")]
    public async Task Parsed_and_script_added_resources_resolve_against_the_base_element()
    {
        using var site = new Site();
        site.Write("assets/main.js", "document.getElementById('classic').textContent = 'loaded';");
        site.Write("assets/dyn.js", "document.getElementById('dynamic').textContent = 'loaded';");
        site.Write("assets/mod.js", "import { tag } from './dep.js'; document.getElementById('module').textContent = tag;");
        site.Write("assets/dep.js", "export const tag = 'dep';");
        site.Write("assets/inline-dep.js", "export const tag = 'inline-dep';");
        site.Write("assets/css/site.css", "@import 'more.css'; #linked { width: 31px }");
        site.Write("assets/css/more.css", "#imported { width: 47px }");
        site.Write("assets/data.json", "{\"from\": \"assets\"}");
        site.Write("assets/frame.html", "<script>parent.document.getElementById('frame').textContent = 'loaded';</script>");
        site.Write("app/deep/route/index.html", """
            <!doctype html><html><head>
            <base href="/assets/">
            <link rel="stylesheet" href="css/site.css">
            <script src="main.js"></script>
            <script type="module" src="mod.js"></script>
            <script type="module">import { tag } from './inline-dep.js'; document.getElementById('inline-module').textContent = tag;</script>
            </head><body>
            <p id="classic"></p><p id="module"></p><p id="inline-module"></p><p id="dynamic"></p><p id="frame"></p><p id="fetch"></p>
            <div id="linked"></div><div id="imported"></div>
            <a id="link" href="next.html">next</a>
            <form id="form" action="submit.html"></form>
            <img id="img" src="pic.png">
            <p id="reflected"></p>
            <iframe src="frame.html"></iframe>
            <script>
                var dynamic = document.createElement('script');
                dynamic.src = 'dyn.js';
                document.body.appendChild(dynamic);
                fetch('data.json').then(function (r) { return r.json(); }).then(function (d) {
                    document.getElementById('fetch').textContent = d.from;
                });
                document.getElementById('reflected').textContent = [
                    document.baseURI,
                    document.getElementById('link').href,
                    document.getElementById('form').action,
                    document.getElementById('img').src,
                ].join(' ');
            </script>
            </body></html>
            """);
        using var server = await SnapshotHttpServer.StartAsync(site.Directory);
        var origin = $"http://127.0.0.1:{server.Port}";
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(origin + "/app/deep/route/index.html")).IsOk.Should().BeTrue();
        await session.WaitForResourceFetchesAsync();
        await session.AdvanceAsync();

        (await TextAsync(session, "#classic")).Should().Be("loaded");
        (await TextAsync(session, "#module")).Should().Be("dep");
        (await TextAsync(session, "#inline-module")).Should().Be("inline-dep");
        (await TextAsync(session, "#dynamic")).Should().Be("loaded");
        (await TextAsync(session, "#frame")).Should().Be("loaded");
        (await TextAsync(session, "#fetch")).Should().Be("assets");
        (await session.GetComputedStyleAsync("#linked", PropertyId.Width)).Should().Be("31px");
        (await session.GetComputedStyleAsync("#imported", PropertyId.Width)).Should().Be("47px");
        (await TextAsync(session, "#reflected")).Should().Be(
            $"{origin}/assets/ {origin}/assets/next.html {origin}/assets/submit.html {origin}/assets/pic.png");
    }

    [SpecFact]
    [Spec("html", FollowHyperlinks, "4.6.4")]
    public async Task A_followed_link_navigates_to_its_url_against_the_base_element()
    {
        using var site = new Site();
        site.Write("assets/next.html", "<title>next</title>");
        site.Write("app/deep/index.html", """
            <!doctype html><html><head><base href="/assets/"></head><body>
            <a id="link" href="next.html">next</a>
            <script>document.getElementById('link').click();</script>
            </body></html>
            """);
        using var server = await SnapshotHttpServer.StartAsync(site.Directory);
        var origin = $"http://127.0.0.1:{server.Port}";
        await using var session = new PageSession();

        var loaded = (await session.NavigateLoadedAsync(origin + "/app/deep/index.html")).Value;

        loaded.Url.Should().Be(origin + "/assets/next.html");
        loaded.Title.Should().Be("next");
    }

    [SpecFact]
    [Spec("html", FormSubmission, "4.10.21.3")]
    public async Task A_submitted_form_navigates_to_its_action_against_the_base_element()
    {
        using var site = new Site();
        site.Write("assets/submit.html", "<title>submitted</title>");
        site.Write("app/deep/index.html", """
            <!doctype html><html><head><base href="/assets/"></head><body>
            <form id="form" action="submit.html"><input name="q" value="1"></form>
            <script>document.getElementById('form').submit();</script>
            </body></html>
            """);
        using var server = await SnapshotHttpServer.StartAsync(site.Directory);
        var origin = $"http://127.0.0.1:{server.Port}";
        await using var session = new PageSession();

        var loaded = (await session.NavigateLoadedAsync(origin + "/app/deep/index.html")).Value;

        loaded.Url.Should().Be(origin + "/assets/submit.html?q=1");
        loaded.Title.Should().Be("submitted");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#dom-location-assign", "7.2.4")]
    public async Task Location_assign_resolves_against_the_base_element()
    {
        using var site = new Site();
        site.Write("assets/next.html", "<title>next</title>");
        site.Write("app/deep/index.html", """
            <!doctype html><html><head><base href="/assets/"></head><body>
            <script>location.assign('next.html');</script>
            </body></html>
            """);
        using var server = await SnapshotHttpServer.StartAsync(site.Directory);
        var origin = $"http://127.0.0.1:{server.Port}";
        await using var session = new PageSession();

        var loaded = (await session.NavigateLoadedAsync(origin + "/app/deep/index.html")).Value;

        loaded.Url.Should().Be(origin + "/assets/next.html");
    }

    [SpecFact]
    [Spec("html", FrozenBaseUrl, "4.2.3")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#dom-history-pushstate", "7.2.3")]
    public async Task The_base_url_follows_base_element_changes_and_push_state()
    {
        using var site = new Site();
        site.Write("app/deep/index.html", """
            <!doctype html><html><head></head><body>
            <a id="link" href="x.html"></a><p id="out"></p>
            <script>
                var link = document.getElementById('link');
                var seen = [link.href];
                history.pushState(null, '', '/other/page.html');
                seen.push(link.href);
                var base = document.createElement('base');
                base.href = 'sub/';
                document.head.appendChild(base);
                seen.push(link.href);
                history.pushState(null, '', '/third/page.html');
                seen.push(link.href);
                base.href = '/changed/';
                seen.push(link.href);
                base.removeAttribute('href');
                seen.push(link.href);
                base.href = 'data:text/html,x';
                seen.push(link.href);
                base.remove();
                seen.push(link.href);
                document.getElementById('out').textContent = seen.map(function (u) { return new URL(u).pathname; }).join(' ');
            </script>
            </body></html>
            """);
        using var server = await SnapshotHttpServer.StartAsync(site.Directory);
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync($"http://127.0.0.1:{server.Port}/app/deep/index.html")).IsOk.Should().BeTrue();

        (await TextAsync(session, "#out")).Should().Be(
            "/app/deep/x.html /other/x.html /other/sub/x.html /other/sub/x.html /changed/x.html /third/x.html /third/x.html /third/x.html");
    }

    [SpecFact]
    [Spec("html", ElementTarget, "4.6.4")]
    public async Task Links_and_forms_without_a_target_use_the_base_target()
    {
        using var site = new Site();
        site.Write("next.html", "<title>next</title>");
        site.Write("index.html", """
            <!doctype html><html><head><title>start</title><base target="other"></head><body>
            <a id="link" href="next.html">next</a>
            <form id="form" action="next.html"></form>
            <script>
                document.getElementById('link').click();
                document.getElementById('form').submit();
            </script>
            </body></html>
            """);
        using var server = await SnapshotHttpServer.StartAsync(site.Directory);
        var origin = $"http://127.0.0.1:{server.Port}";
        await using var session = new PageSession();

        var loaded = (await session.NavigateLoadedAsync(origin + "/index.html")).Value;

        loaded.Url.Should().Be(origin + "/index.html");
        loaded.Title.Should().Be("start");
    }

    [SpecFact]
    [Spec("html", ElementTarget, "4.6.4")]
    public async Task An_explicit_target_wins_over_the_base_target()
    {
        using var site = new Site();
        site.Write("next.html", "<title>next</title>");
        site.Write("index.html", """
            <!doctype html><html><head><base target="other"></head><body>
            <a id="link" href="next.html" target="_self">next</a>
            <script>document.getElementById('link').click();</script>
            </body></html>
            """);
        using var server = await SnapshotHttpServer.StartAsync(site.Directory);
        var origin = $"http://127.0.0.1:{server.Port}";
        await using var session = new PageSession();

        var loaded = (await session.NavigateLoadedAsync(origin + "/index.html")).Value;

        loaded.Url.Should().Be(origin + "/next.html");
    }

    [SpecFact]
    [Spec("html", ElementTarget, "4.6.4")]
    public async Task The_base_target_is_read_when_a_form_submits()
    {
        using var site = new Site();
        site.Write("next.html", "<title>next</title>");
        site.Write("index.html", """
            <!doctype html><html><head><base id="base" target="other"></head><body>
            <form id="form" action="next.html"></form>
            <script>
                document.getElementById('base').target = '_self';
                document.getElementById('form').submit();
            </script>
            </body></html>
            """);
        using var server = await SnapshotHttpServer.StartAsync(site.Directory);
        var origin = $"http://127.0.0.1:{server.Port}";
        await using var session = new PageSession();

        var loaded = (await session.NavigateLoadedAsync(origin + "/index.html")).Value;

        loaded.Url.Should().Be(origin + "/next.html?");
    }

    [SpecFact]
    [Spec("html", FallbackBaseUrl, "2.4.1")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-sequences.html#creating-a-new-browsing-context", "7.3.1.2")]
    public async Task About_blank_and_srcdoc_frames_inherit_their_creators_base_url()
    {
        using var site = new Site();
        site.Write("app/deep/index.html", """
            <!doctype html><html><head><base href="/assets/"></head><body>
            <iframe id="blank"></iframe>
            <iframe id="srcdoc" srcdoc="<a id=l href='x.html'></a><script>parent.document.getElementById('srcdoc-out').textContent = new URL(document.baseURI).pathname + ' ' + new URL(document.getElementById('l').href).pathname;</script>"></iframe>
            <p id="blank-out"></p><p id="srcdoc-out"></p>
            <script>
                var doc = document.getElementById('blank').contentDocument;
                var a = doc.createElement('a');
                a.href = 'x.html';
                document.getElementById('blank-out').textContent = new URL(doc.baseURI).pathname + ' ' + new URL(a.href).pathname;
            </script>
            </body></html>
            """);
        using var server = await SnapshotHttpServer.StartAsync(site.Directory);
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync($"http://127.0.0.1:{server.Port}/app/deep/index.html")).IsOk.Should().BeTrue();
        await session.WaitForResourceFetchesAsync();
        await session.AdvanceAsync();

        (await TextAsync(session, "#blank-out")).Should().Be("/assets/ /assets/x.html");
        (await TextAsync(session, "#srcdoc-out")).Should().Be("/assets/ /assets/x.html");
    }

    private static async Task<string> TextAsync(PageSession session, string selector) =>
        (await session.QueryAsync(selector)).Single().Text;

    private sealed class Site : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-base-url-" + Guid.NewGuid());

        public void Write(string path, string content)
        {
            var full = Path.Combine(Directory, path);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
