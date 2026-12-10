// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>The iframe <c>sandbox</c> attribute. The framed document is the
/// adversary: each test has it, or a script acting through it, try what the
/// sandbox forbids, and checks that the forbidden thing did not happen.</summary>
[TestClass]
public sealed class PageSessionFrameSandboxTests
{
    private const string Sandboxing = "https://html.spec.whatwg.org/multipage/browsers.html#sandboxing";
    private const string SandboxAttribute = "https://html.spec.whatwg.org/multipage/iframe-embed-object.html#attr-iframe-sandbox";
    private const string AllowedToNavigate = "https://html.spec.whatwg.org/multipage/browsing-the-web.html#allowed-by-sandboxing-to-navigate";

    // Runs each probe and joins "name:result" with "|". A probe that throws reports
    // its exception name.
    private const string Probe = """
        function probe(cases) {
          return Object.keys(cases).map(function (name) {
            try { return name + ':' + cases[name](); } catch (e) { return name + ':' + e.name; }
          }).join('|');
        }
        """;

    // Shows every message the page receives as the title, sorted.
    private const string Messages = """
        <script>
        var seen = [];
        addEventListener('message', function (e) { seen.push(String(e.data)); seen.sort(); document.title = seen.join(' '); });
        </script>
        """;

    [SpecFact]
    [Spec("html", Sandboxing, "7.1.5")]
    public async Task No_script_runs_in_a_frame_sandboxed_without_allow_scripts()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/beacon.js", "parent.ran.push('external');");
        origins.OnA("/injected.js", "parent.ran.push('injected-external');");
        origins.OnA("/child.html", """
            <body onload="parent.ran.push('onload')">
            <script>parent.ran.push('inline');</script>
            <script src="/beacon.js"></script>
            <script type="module">parent.ran.push('module');</script>
            <noscript><p id="n">no script</p></noscript>
            <p id="c" onclick="parent.ran.push('onclick')">c</p>
            </body>
            """);
        var parent = origins.OnA("/parent.html", $$"""
            <script>{{Probe}} var ran = [];</script>
            <iframe sandbox="allow-same-origin" src="/child.html"></iframe>
            <script>
            addEventListener('load', function () {
              var f = document.querySelector('iframe'), d = f.contentDocument, w = f.contentWindow;
              var noscript = !!d.querySelector('noscript p');
              d.getElementById('c').addEventListener('click', function () { ran.push('parent-listener'); });
              var steps = probe({
                inject: function () { var s = d.createElement('script'); s.textContent = "parent.ran.push('injected')"; d.body.appendChild(s); return 'ok'; },
                injectSrc: function () { var s = d.createElement('script'); s.src = '/injected.js'; d.body.appendChild(s); return 'ok'; },
                injectModule: function () { var s = d.createElement('script'); s.type = 'module'; s.textContent = "parent.ran.push('injected-module')"; d.body.appendChild(s); return 'ok'; },
                click: function () { d.getElementById('c').click(); return 'ok'; },
                timer: function () { w.setTimeout("parent.ran.push('timer')", 0); return 'ok'; },
                functionTimer: function () { w.setTimeout(w.eval, 0, "parent.ran.push('eval-timer')"); return 'ok'; },
                parentTimer: function () { w.setTimeout(function () { ran.push('parent-timer'); }, 0); return 'ok'; },
                javascriptUrl: function () { w.location.href = "javascript:parent.ran.push('javascript-url')"; return 'ok'; },
                write: function () { d.open(); d.write("<script>parent.ran.push('written')<\/script>"); d.close(); return 'ok'; }
              });
              setTimeout(function () { document.title = noscript + '#' + ran.join() + '#' + steps; }, 200);
            });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));

        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 250);
        var state = await session.AdvanceAsync(clock, 500);

        state.Title.Should().Be(
            "true#parent-listener#inject:ok|injectSrc:ok|injectModule:ok|click:ok|timer:ok|functionTimer:ok|parentTimer:ok|javascriptUrl:ok|write:ok");
        origins.Requests.Should().NotContain(["/beacon.js", "/injected.js"]);
    }

    [SpecFact]
    [Spec("html", Sandboxing, "7.1.5")]
    public async Task A_fully_sandboxed_frame_runs_no_script_and_fetches_no_script()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/beacon.js", "parent.postMessage('external', '*');");
        origins.OnA("/child.html", """
            <script>parent.postMessage('inline', '*');</script>
            <script src="/beacon.js"></script>
            <iframe src="/nested.html"></iframe>
            <iframe src="data:text/html,<script>top.postMessage('data', '*')</script>"></iframe>
            """);
        origins.OnA("/nested.html", "<script>top.postMessage('nested', '*');</script>");
        var parent = origins.OnA("/parent.html", Messages + """
            <iframe sandbox src="/child.html"></iframe>
            <script>addEventListener('load', function () { setTimeout(function () { parent.postMessage('done', '*'); }, 100); });</script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock, new RenderOptions(new ViewportSize(200, 200), 16));

        (await session.NavigateLoadedAsync(parent)).IsOk.Should().BeTrue();
        await session.AdvanceAsync(clock, 150);
        var state = await session.AdvanceAsync(clock, 300);

        state.Title.Should().Be("done");
        origins.Requests.Should().Contain("/nested.html").And.NotContain("/beacon.js");
    }

    [SpecFact]
    [Spec("html", Sandboxing, "7.1.5")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/dom.html#dom-document-cookie", "3.1.4")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsers.html#dom-document-domain", "7.1.1.2")]
    public async Task A_frame_sandboxed_without_allow_same_origin_has_an_opaque_origin()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/echo", "echo");
        origins.OnA("/child.html", $$"""
            <script>{{Probe}}
            var r = probe({
              parentDocument: function () { return parent.document; },
              frameElement: function () { return frameElement; },
              origin: function () { return self.origin; },
              domain: function () { return JSON.stringify(document.domain); },
              setDomain: function () { document.domain = document.domain; return 'set'; },
              cookie: function () { return document.cookie; },
              setCookie: function () { document.cookie = 'stolen=1'; return 'set'; },
              local: function () { return localStorage.getItem('k'); },
              session: function () { return sessionStorage.getItem('k'); },
              navigationEntries: function () { return navigation.entries().length; }
            });
            fetch('/echo').then(function () { return 'fetched'; }, function (e) { return e.name; })
              .then(function (f) { parent.postMessage(r + '|fetch:' + f, '*'); });
            </script>
            """);
        var parent = origins.OnA("/parent.html", $$"""
            <script>{{Probe}}
            localStorage.setItem('k', 'parent-secret');
            sessionStorage.setItem('k', 'parent-secret');
            var mine, theirs;
            function show() { if (mine && theirs) { document.title = mine + '#' + theirs; } }
            addEventListener('message', function (e) { theirs = e.data; show(); });
            </script>
            <iframe sandbox="allow-scripts" src="/child.html"></iframe>
            <iframe sandbox="allow-scripts"></iframe>
            <script>
            addEventListener('load', function () {
              var f = document.querySelectorAll('iframe');
              mine = probe({
                contentDocument: function () { return f[0].contentDocument; },
                document: function () { return f[0].contentWindow.document; },
                blankContentDocument: function () { return f[1].contentDocument; }
              });
              show();
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        var (mine, child) = (loaded.Value.Title!.Split('#')[0], loaded.Value.Title.Split('#')[1]);
        mine.Split('|').Should().Equal("contentDocument:null", "document:SecurityError", "blankContentDocument:null");
        child.Split('|').Should().Equal(
            "parentDocument:SecurityError", "frameElement:null", "origin:null", "domain:\"\"", "setDomain:SecurityError",
            "cookie:SecurityError", "setCookie:SecurityError", "local:null", "session:null", "navigationEntries:0", "fetch:TypeError");
        origins.OriginHeaders["/echo"].Should().Be("null");
    }

    [SpecFact]
    [Spec("html", SandboxAttribute, "4.8.5")]
    public async Task A_srcless_frame_with_allow_same_origin_keeps_its_container_origin()
    {
        using var origins = await FrameOrigins.StartAsync();
        var parent = origins.OnA("/parent.html", """
            <iframe sandbox="allow-same-origin"></iframe>
            <script>
            addEventListener('load', function () {
              var d = document.querySelector('iframe').contentDocument;
              document.title = String(d !== null && d.defaultView.document === d);
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("true");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#form-submission-algorithm", "4.10.22.3")]
    public async Task A_form_in_a_frame_sandboxed_without_allow_forms_does_not_submit()
    {
        using var origins = await FrameOrigins.StartAsync();
        const string Child = """
            <form action="/submitted"><button>go</button></form>
            <script>
            var f = document.forms[0], submits = 0;
            f.addEventListener('submit', function (e) { submits++; e.preventDefault(); });
            f.requestSubmit();
            f.querySelector('button').click();
            parent.postMessage(location.pathname + ':' + submits, '*');
            </script>
            """;
        origins.OnA("/blocked.html", Child);
        origins.OnA("/allowed.html", Child);
        var parent = origins.OnA("/parent.html", Messages + """
            <iframe sandbox="allow-scripts" src="/blocked.html"></iframe>
            <iframe sandbox="allow-scripts allow-forms" src="/allowed.html"></iframe>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("/allowed.html:2 /blocked.html:0");
        origins.Requests.Should().NotContain(path => path.StartsWith("/submitted", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("allow-scripts", false)]
    [DataRow("allow-scripts allow-same-origin", false)]
    [DataRow("allow-scripts allow-top-navigation-by-user-activation", false)]
    [DataRow("allow-scripts allow-same-origin allow-top-navigation-by-user-activation", false)]
    [DataRow("allow-scripts allow-top-navigation", true)]
    [DataRow("allow-scripts allow-same-origin allow-top-navigation", true)]
    [Spec("html", AllowedToNavigate, "7.4.2.4")]
    public async Task A_sandboxed_frame_navigates_the_top_window_only_with_allow_top_navigation(string sandbox, bool navigates)
    {
        using var origins = await FrameOrigins.StartAsync();
        var landed = origins.OnA("/landed.html", "<title>landed</title>");
        origins.OnA("/child.html", """
            <script>
            var r = [function () { top.location.href = '/landed.html'; }, function () { top.location = '/landed.html'; },
              function () { top.location.assign('/landed.html'); }, function () { top.location.replace('/landed.html'); }
            ].map(function (go) { try { go(); return 'navigated'; } catch (e) { return e.name; } });
            parent.postMessage(r.join(), '*');
            </script>
            """);
        var parent = origins.OnA("/parent.html", Messages + $"<iframe sandbox=\"{sandbox}\" src=\"/child.html\"></iframe>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var state = (await session.NavigateLoadedAsync(parent)).Value;

        if (navigates)
        {
            state.Url.Should().Be(landed);
            state.Title.Should().Be("landed");
        }
        else
        {
            state.Url.Should().Be(parent);
            state.Title.Should().Be("SecurityError,SecurityError,SecurityError,SecurityError");
            origins.Requests.Should().NotContain("/landed.html");
        }
    }

    [SpecFact]
    [Spec("html", AllowedToNavigate, "7.4.2.4")]
    public async Task A_sandboxed_frame_cannot_navigate_a_parent_that_is_not_the_top_window()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/inner.html", """
            <script>
            var r;
            try { parent.location.href = '/moved.html'; r = 'navigated'; } catch (e) { r = e.name; }
            top.postMessage(r, '*');
            </script>
            """);
        origins.OnA("/middle.html", "<iframe src=\"/inner.html\"></iframe>");
        origins.OnA("/moved.html", "<p>moved</p>");
        var parent = origins.OnA("/parent.html", Messages + "<iframe sandbox=\"allow-scripts allow-same-origin\" src=\"/middle.html\"></iframe>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var state = (await session.NavigateLoadedAsync(parent)).Value;

        state.Title.Should().Be("SecurityError");
        state.Url.Should().Be(parent);
        origins.Requests.Should().NotContain("/moved.html");
    }

    [SpecFact]
    [Spec("html", AllowedToNavigate, "7.4.2.4")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/interaction.html#activation-notification", "6.4.1")]
    public async Task Allow_top_navigation_by_user_activation_lets_a_frame_navigate_the_top_window_during_a_click()
    {
        using var origins = await FrameOrigins.StartAsync();
        var landed = origins.OnA("/landed.html", "<title>landed</title>");
        origins.OnA("/child.html", """
            <script>
            window.go = function () { try { top.location.href = '/landed.html'; return 'navigated'; } catch (e) { return e.name; } };
            parent.postMessage(go(), '*');
            </script>
            """);
        var parent = origins.OnA("/parent.html", Messages + """
            <iframe sandbox="allow-scripts allow-same-origin allow-top-navigation-by-user-activation" src="/child.html"></iframe>
            <button onclick="document.querySelector('iframe').contentWindow.go()">go</button>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var before = (await session.NavigateLoadedAsync(parent)).Value;
        await session.ClickAsync("button");
        var after = await session.GetStateAsync();

        before.Title.Should().Be("SecurityError");
        after.Url.Should().Be(landed);
    }

    [TestMethod]
    [DataRow("allow-scripts")]
    [DataRow("allow-scripts allow-same-origin")]
    [Spec("html", AllowedToNavigate, "7.4.2.4")]
    public async Task A_sandboxed_frame_cannot_navigate_a_sibling_frame(string sandbox)
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/sibling.html", "<p>sibling</p>");
        origins.OnA("/child.html", """
            <script>
            var r;
            try { parent.frames[1].location.href = new URL('/moved.html', location.href).href; r = 'navigated'; } catch (e) { r = e.name; }
            parent.postMessage(r, '*');
            </script>
            """);
        var parent = origins.OnA("/parent.html", Messages + $"""
            <iframe sandbox="{sandbox}" src="/child.html"></iframe>
            <iframe src="/sibling.html"></iframe>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("SecurityError");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsers.html#determining-the-creation-sandboxing-flags", "7.1.5")]
    public async Task Frames_nested_in_a_sandboxed_frame_inherit_its_flags()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/beacon.js", "top.postMessage('ran', '*');");
        origins.OnA("/scripted.html", "<script src=\"/beacon.js\"></script>");
        origins.OnA("/no-scripts.html", "<iframe src=\"/scripted.html\"></iframe>");
        origins.OnA("/inner.html", "<script>top.postMessage('inner:' + self.origin, '*');</script>");
        origins.OnA("/opaque.html", """
            <iframe src="/inner.html"></iframe>
            <script>
            var blank = document.createElement('iframe');
            document.body.appendChild(blank);
            var r;
            try { r = blank.contentDocument; } catch (e) { r = e.name; }
            top.postMessage('blank:' + r, '*');
            </script>
            """);
        var parent = origins.OnA("/parent.html", Messages + """
            <iframe sandbox="allow-same-origin" src="/no-scripts.html"></iframe>
            <iframe sandbox="allow-scripts" src="/opaque.html"></iframe>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("blank:null inner:null");
        origins.Requests.Should().Contain("/scripted.html").And.NotContain("/beacon.js");
    }

    [SpecFact]
    [Spec("html", SandboxAttribute, "4.8.5")]
    public async Task A_sandbox_change_applies_only_to_the_next_navigation_of_the_frame()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", "<p>child</p>");
        var parent = origins.OnA("/parent.html", """
            <iframe src="/child.html"></iframe>
            <script>
            var steps = [];
            addEventListener('load', function () {
              var f = document.querySelector('iframe');
              f.sandbox = '';
              steps.push(f.contentDocument !== null);
              f.onload = function () { steps.push(f.contentDocument); document.title = steps.join(); };
              f.src = '/child.html?again';
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("true,");
    }

    [SpecFact]
    [Spec("html", Sandboxing, "7.1.5")]
    public async Task Rewriting_its_own_document_does_not_lift_a_frame_sandbox()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", """
            <script>
            document.open();
            document.write('<p>rewritten</p>');
            document.close();
            var r;
            try { r = parent.document.title; } catch (e) { r = e.name; }
            parent.postMessage(self.origin + ':' + r, '*');
            </script>
            """);
        var parent = origins.OnA("/parent.html", Messages + "<iframe sandbox=\"allow-scripts\" src=\"/child.html\"></iframe>");
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("null:SecurityError");
    }

    [SpecFact]
    [Spec("html", SandboxAttribute, "4.8.5")]
    public async Task A_same_origin_frame_with_scripts_and_same_origin_allowed_reaches_its_parent()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", """
            <script>
            parent.postMessage(parent.document.title + ':' + frameElement.getAttribute('sandbox'), '*');
            frameElement.removeAttribute('sandbox');
            </script>
            """);
        var parent = origins.OnA("/parent.html", Messages + """
            <title>parent</title>
            <iframe sandbox="allow-scripts allow-same-origin" src="/child.html"></iframe>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("parent:allow-scripts allow-same-origin");
    }
}
