// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Same-origin policy between a page and its frames, with the page and the
/// frames served by two loopback origins.</summary>
[TestClass]
public sealed class PageSessionFrameOriginTests
{
    private const string CrossOriginObjects = "https://html.spec.whatwg.org/multipage/nav-history-apis.html#crossoriginproperties-(-o-)";

    // Runs each probe and joins "name:result" with "|". A probe that throws reports
    // its exception name.
    private const string Probe = """
        function probe(cases) {
          return Object.keys(cases).map(function (name) {
            try { return name + ':' + cases[name](); } catch (e) { return name + ':' + e.name; }
          }).join('|');
        }
        """;

    [SpecFact]
    [Spec("html", CrossOriginObjects, "7.2.3")]
    public async Task A_parent_cannot_read_or_change_a_cross_origin_frame()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnB("/secret.html", "<p>secret</p><script>window.secret = 42;</script>");
        var parent = origins.OnA("/parent.html", $$"""
            <iframe name="n" src="{{origins.B}}/secret.html"></iframe>
            <script>{{Probe}}
            window.addEventListener('load', function () {
              var frame = document.querySelector('iframe'), w = frame.contentWindow;
              document.title = probe({
                contentDocument: function () { return frame.contentDocument; },
                document: function () { return w.document; },
                secret: function () { return w.secret; },
                set: function () { w.secret = 1; return 'set'; },
                define: function () { Object.defineProperty(w, 'x', { value: 1 }); return 'defined'; },
                remove: function () { return delete w.secret; },
                has: function () { return 'secret' in w; },
                proto: function () { return Object.getPrototypeOf(w); },
                constructor: function () { return w.constructor; },
                keysOfOwnGetter: function () { return Object.getOwnPropertyDescriptor(w, 'document'); },
                self: function () { return w.window === w && w.self === w && w.frames === w; },
                up: function () { return w.parent === window && w.top === window; },
                length: function () { return w.length; },
                closed: function () { return w.closed; },
                post: function () { return typeof w.postMessage; },
                then: function () { return w.then; },
                stable: function () { return frame.contentWindow === w; },
                byIndex: function () { return window[0] === w && frames[0] === w && window.length; },
                byName: function () { return (window.n === w) + '/' + (document.n === w); }
              });
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title!.Split('|').Should().Equal(
            "contentDocument:null", "document:SecurityError", "secret:SecurityError", "set:SecurityError",
            "define:SecurityError", "remove:SecurityError", "has:SecurityError", "proto:null",
            "constructor:SecurityError", "keysOfOwnGetter:SecurityError", "self:true", "up:true", "length:0",
            "closed:false", "post:function", "then:undefined", "stable:true", "byIndex:1", "byName:false/true");
    }

    [SpecFact]
    [Spec("html", CrossOriginObjects, "7.2.3")]
    public async Task A_cross_origin_frame_cannot_read_its_parent()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnB("/child.html", $$"""
            <script>{{Probe}}
            parent.postMessage(probe({
              document: function () { return parent.document; },
              secret: function () { return parent.secret; },
              topDocument: function () { return top.document; },
              frameElement: function () { return frameElement; },
              same: function () { return parent === top && parent.length; },
              proto: function () { return Object.getPrototypeOf(parent); }
            }), '*');
            </script>
            """);
        var parent = origins.OnA("/parent.html", $$"""
            <script>window.secret = 7;
            window.addEventListener('message', function (e) { document.title = e.data; });</script>
            <iframe src="{{origins.B}}/child.html"></iframe>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title!.Split('|').Should().Equal(
            "document:SecurityError", "secret:SecurityError", "topDocument:SecurityError", "frameElement:null",
            "same:1", "proto:null");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/iframe-embed-object.html#dom-iframe-contentdocument", "4.8.5")]
    public async Task A_same_origin_frame_and_its_parent_reach_each_other()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnA("/child.html", "<p>child</p><script>window.childValue = parent.parentValue + 1;</script>");
        var parent = origins.OnA("/parent.html", """
            <script>window.parentValue = 1;</script>
            <iframe src="/child.html"></iframe>
            <script>
            window.addEventListener('load', function () {
              var frame = document.querySelector('iframe'), w = frame.contentWindow;
              document.title = [frame.contentDocument.querySelector('p').textContent, w.childValue,
                w.document === frame.contentDocument, w.frameElement === frame, w.parent === window].join();
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("child,2,true,true,true");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/web-messaging.html#window-post-message-steps", "9.4.3")]
    public async Task PostMessage_checks_the_target_origin_and_reports_the_sender()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnB("/child.html", """
            <script>
            window.addEventListener('message', function (e) {
              var reach;
              try { reach = e.source.document ? 'read' : 'none'; } catch (err) { reach = err.name; }
              e.source.postMessage([e.data, e.origin, e.source === parent, reach].join(), e.origin);
            });
            </script>
            """);
        var parent = origins.OnA("/parent.html", $$"""
            <iframe src="{{origins.B}}/child.html"></iframe>
            <script>
            var replies = [];
            window.addEventListener('message', function (e) {
              replies.push(e.data + ';' + (e.origin === '{{origins.B}}') + ';' + (e.source === frames[0]));
              document.title = replies.join(' ');
            });
            window.addEventListener('load', function () {
              var w = frames[0];
              w.postMessage('wrong', '{{origins.A}}');
              w.postMessage('right', '{{origins.B}}/any/path');
              w.postMessage('any', '*');
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be(
            $"right,{origins.A},true,SecurityError;true;true any,{origins.A},true,SecurityError;true;true");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsers.html#relaxing-the-same-origin-restriction", "7.1.3.1")]
    public async Task Setting_document_domain_does_not_open_a_frame_on_another_port()
    {
        using var origins = await FrameOrigins.StartAsync();
        origins.OnB("/child.html", "<script>document.domain = document.domain;</script>");
        var parent = origins.OnA("/parent.html", $$"""
            <iframe src="{{origins.B}}/child.html"></iframe>
            <script>
            document.domain = document.domain;
            window.addEventListener('load', function () {
              var w = frames[0];
              try { document.title = w.document ? 'read' : 'none'; } catch (e) { document.title = e.name; }
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("SecurityError");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/document-lifecycle.html#the-x-frame-options-header", "7.1.7")]
    public async Task X_frame_options_keeps_a_document_out_of_frames_it_forbids()
    {
        using var origins = await FrameOrigins.StartAsync();
        const string Child = "<script>parent.postMessage(location.pathname, '*');</script>";
        origins.OnB("/deny.html", Child, "X-Frame-Options: DENY\r\n");
        origins.OnB("/same-b.html", Child, "X-Frame-Options: sameorigin\r\n");
        origins.OnA("/same-a.html", Child, "X-Frame-Options: SAMEORIGIN\r\n");
        origins.OnB("/conflict.html", Child, "X-Frame-Options: deny, allowall\r\n");
        origins.OnB("/unknown.html", Child, "X-Frame-Options: allow-from https://example.com\r\n");
        var parent = origins.OnA("/parent.html", $$"""
            <script>
            var seen = [];
            addEventListener('message', function (e) { seen.push(e.data); seen.sort(); document.title = seen.join(' '); });
            </script>
            <iframe src="{{origins.B}}/deny.html"></iframe>
            <iframe src="{{origins.B}}/same-b.html"></iframe>
            <iframe src="/same-a.html"></iframe>
            <iframe src="{{origins.B}}/conflict.html"></iframe>
            <iframe src="{{origins.B}}/unknown.html"></iframe>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(200, 200), 16));

        var loaded = await session.NavigateLoadedAsync(parent);

        loaded.Value.Title.Should().Be("/same-a.html /unknown.html");
    }
}
