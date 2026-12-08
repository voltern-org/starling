// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using System.Text;
using AwesomeAssertions;
using Starling.Bindings;
using Starling.Common;
using Starling.Css.FontLoading;
using Starling.Dom;
using Starling.Js.Runtime;
using Starling.Paint;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>A session that navigates away from a document keeps nothing of it: the document, its elements,
/// windows, style, boxes and resources can be collected once the new document is shown.</summary>
[TestClass]
public sealed class NavigationRetentionTests
{
    private const string DestroyDocument = "https://html.spec.whatwg.org/multipage/document-lifecycle.html#destroying-documents";
    private const string UnloadDocument = "https://html.spec.whatwg.org/multipage/document-lifecycle.html#unloading-documents";
    private const string HistoryStep = "https://html.spec.whatwg.org/multipage/browsing-the-web.html#apply-the-history-step";
    private const string PageParts = "document,page,box tree,style engine,scroll state,images,style sheets,web fonts,font face set";
    private const string ScriptParts = PageParts + ",window,scripting";

    // Run by the host in a page that opened without script, so the page creates its realm for it. The host reads a
    // frame's own globals, so the frame carries the probes.
    private const string LazyRealmProbe = "javascript:void((function () {"
        + " document.body.appendChild(document.createElement('iframe'));"
        + " frames[0].probeTop = window;"
        + " frames[0].probeFn = function () { return document.title.length; };"
        + " frames[0].probeClosure = (function () { var n = 0; return function () { return ++n; }; })();"
        + " })())";
    private static readonly RenderOptions Options = new(new ViewportSize(320, 240), 16f);

    [TestMethod]
    [DataRow("/static.html", PageParts, DisplayName = "static page")]
    [DataRow("/script.html", ScriptParts + ",layout session", DisplayName = "script, timers and observers")]
    [DataRow("/frames.html", ScriptParts + ",frame document,frame window", DisplayName = "frames")]
    [DataRow("/media.html", ScriptParts, DisplayName = "images and web fonts")]
    [DataRow("/worker.html", ScriptParts, DisplayName = "worker")]
    [DataRow("/network.html", ScriptParts, DisplayName = "fetch, WebSocket and EventSource")]
    [DataRow("/animated.html", ScriptParts + ",<svg>", DisplayName = "animations, SVG, channels, locks and IndexedDB")]
    [DataRow("/realm.html", ScriptParts + ",top window,page function,realm,page closure", DisplayName = "script realm and a script the next page shares")]
    [DataRow("/lazy.html", ScriptParts + ",frame window,top window,page function,realm,page closure", DisplayName = "script realm the page created when the host first ran script")]
    [Spec("html", DestroyDocument, "7.5.10")]
    public async Task A_page_session_keeps_nothing_of_a_document_it_navigated_away_from(string path, string parts)
    {
        using var site = await Site.StartAsync();
        await using var session = new PageSession(Options);
        (await session.NavigateLoadedAsync(site.Url(path))).IsOk.Should().BeTrue();
        await StartAsync(session, site);
        var held = await TrackAsync(session);
        Names(held).Should().Contain(parts.Split(','));

        (await session.NavigateLoadedAsync(site.Url("/shared.html"))).IsOk.Should().BeTrue();
        (await session.QueryAsync("#out")).Single().Text.Should().Be("12");
        await SettleAsync(session);

        (await AliveAfterCollectionAsync(held)).Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", DestroyDocument, "7.5.10")]
    public async Task A_page_session_keeps_no_input_state_of_a_document_it_navigated_away_from()
    {
        using var site = await Site.StartAsync();
        await using var session = new PageSession(Options);
        (await session.NavigateLoadedAsync(site.Url("/input.html"))).IsOk.Should().BeTrue();
        await SettleAsync(session);
        await session.RenderAsync();
        await session.MoveAsync(20, 100);
        await session.FocusAsync("#field");
        await session.TypeTextAsync("typed text");
        await session.PressKeyAsync("ArrowLeft", shift: true);
        await session.UpdateCompositionAsync("ka");
        await session.MouseDownAsync(20, 100, MouseButton.Primary);
        await session.RenderAsync();
        var held = await TrackAsync(session);

        (await session.NavigateLoadedAsync(site.Url("/b.html"))).IsOk.Should().BeTrue();
        await SettleAsync(session);

        (await AliveAfterCollectionAsync(held)).Should().BeEmpty();
    }

    [TestMethod]
    [DataRow("#link", DisplayName = "link click")]
    [DataRow("#location", DisplayName = "location.href")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#navigate", "7.4.2.2")]
    public async Task A_document_the_page_navigates_away_from_can_be_collected(string control)
    {
        using var site = await Site.StartAsync();
        await using var session = new PageSession(Options);
        (await session.NavigateLoadedAsync(site.Url("/script.html"))).IsOk.Should().BeTrue();
        await StartAsync(session, site);
        var held = await TrackAsync(session);

        var clicked = await session.ClickAsync(control);

        clicked.Value.Url.Should().Be(site.Url("/b.html"));
        await SettleAsync(session);
        (await AliveAfterCollectionAsync(held)).Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", HistoryStep, "7.4.6")]
    public async Task Documents_left_by_back_and_forward_can_be_collected()
    {
        using var site = await Site.StartAsync();
        await using var session = new PageSession(Options);
        (await session.NavigateLoadedAsync(site.Url("/script.html"))).IsOk.Should().BeTrue();
        await StartAsync(session, site);
        var first = await TrackAsync(session);
        (await session.NavigateLoadedAsync(site.Url("/frames.html"))).IsOk.Should().BeTrue();
        await StartAsync(session, site);
        var second = await TrackAsync(session);

        (await session.BackLoadedAsync()).Value.Url.Should().Be(site.Url("/script.html"));
        await StartAsync(session, site);
        var back = await TrackAsync(session);
        (await AliveAfterCollectionAsync([.. first, .. second])).Should().BeEmpty();

        (await session.ForwardLoadedAsync()).Value.Url.Should().Be(site.Url("/frames.html"));
        await SettleAsync(session);
        (await AliveAfterCollectionAsync(back)).Should().BeEmpty();
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/browsing-the-web.html#scroll-to-fragid", "7.4.2.3.3")]
    public async Task A_fragment_navigation_keeps_the_document()
    {
        using var site = await Site.StartAsync();
        await using var session = new PageSession(Options);
        (await session.NavigateLoadedAsync(site.Url("/script.html"))).IsOk.Should().BeTrue();
        await StartAsync(session, site);
        var held = await TrackAsync(session);

        (await session.NavigateLoadedAsync(site.Url("/script.html#end"))).Value.Url.Should().Be(site.Url("/script.html#end"));
        await SettleAsync(session);

        (await IsShownAsync(session, held[0].Ref)).Should().BeTrue();
        (await session.QueryAsync("#out")).Single().Text.Should().Be("ticking");
    }

    [TestMethod]
    [DataRow("/static.html", DisplayName = "static page")]
    [DataRow("/script.html", DisplayName = "script, timers and observers")]
    [DataRow("/frames.html", DisplayName = "frames")]
    [DataRow("/media.html", DisplayName = "images and web fonts")]
    [DataRow("/worker.html", DisplayName = "worker")]
    [DataRow("/network.html", DisplayName = "fetch, WebSocket and EventSource")]
    [DataRow("/animated.html", DisplayName = "animations, SVG, channels, locks and IndexedDB")]
    [DataRow("/realm.html", DisplayName = "script realm and a script the next page shares")]
    [DataRow("/lazy.html", DisplayName = "script realm the page created when the host first ran script")]
    [Spec("html", DestroyDocument, "7.5.10")]
    public async Task A_browser_session_keeps_nothing_of_a_page_it_navigated_away_from(string path)
    {
        using var site = await Site.StartAsync();
        using var session = new BrowserSession();
        var page = (await session.NavigateInteractiveAsync(site.Url(path), Options)).Value;
        await StartAsync(page);
        var held = Track(page);

        var next = (await session.NavigateInteractiveAsync(site.Url("/shared.html"), Options)).Value;
        page.Dispose();
        page = next;
        await PumpAsync(page);

        (await AliveAfterCollectionAsync(held)).Should().BeEmpty();
        page.Dispose();
    }

    [SpecFact]
    [Spec("html", HistoryStep, "7.4.6")]
    public async Task A_browser_session_keeps_nothing_of_pages_left_by_back_and_forward()
    {
        using var site = await Site.StartAsync();
        using var session = new BrowserSession();
        var page = (await session.NavigateInteractiveAsync(site.Url("/script.html"), Options)).Value;
        await PumpAsync(page);
        var first = Track(page);
        page = await ShowAsync(page, session.NavigateInteractiveAsync(site.Url("/frames.html"), Options));
        var second = Track(page);

        page = await ShowAsync(page, session.BackInteractiveAsync(Options));
        var back = Track(page);
        (await AliveAfterCollectionAsync([.. first, .. second])).Should().BeEmpty();

        page = await ShowAsync(page, session.ForwardInteractiveAsync(Options));
        page.Url.Should().Be(site.Url("/frames.html"));
        (await AliveAfterCollectionAsync(back)).Should().BeEmpty();
        page.Dispose();
    }

    [SpecFact]
    [Spec("html", UnloadDocument, "7.5.9")]
    public async Task A_browser_session_keeps_nothing_of_a_page_that_navigated_itself_away()
    {
        using var site = await Site.StartAsync();
        using var session = new BrowserSession();
        var page = (await session.NavigateInteractiveAsync(site.Url("/leave.html"), Options)).Value;
        var held = Track(page);
        await PumpAsync(page);

        var next = (await session.FollowPageNavigationsAsync(page, Options, CancellationToken.None))!.Value.Value;
        page.Dispose();
        page = next;
        await PumpAsync(page);

        page.Url.Should().Be(site.Url("/b.html"));
        (await AliveAfterCollectionAsync(held)).Should().BeEmpty();
        page.Dispose();
    }

    [SpecFact]
    [Spec("html", UnloadDocument, "7.5.9")]
    public async Task Navigating_away_aborts_the_documents_requests_and_closes_its_connections()
    {
        using var site = await Site.StartAsync();
        await using var session = new PageSession(Options);
        (await session.NavigateLoadedAsync(site.Url("/network.html"))).IsOk.Should().BeTrue();
        await StartAsync(session, site);

        (await session.NavigateLoadedAsync(site.Url("/b.html"))).IsOk.Should().BeTrue();

        await Task.WhenAll(site.Server.Aborted("/held-fetch"), site.Server.Aborted("/held-socket"), site.Server.Aborted("/held-events"),
            site.Streams.Closed("/socket"), site.Streams.Closed("/events")).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/workers.html#the-worker's-lifetime", "10.2.3")]
    public async Task Navigating_away_stops_the_documents_workers()
    {
        using var site = await Site.StartAsync();
        await using var session = new PageSession(Options);
        (await session.NavigateLoadedAsync(site.Url("/worker.html"))).IsOk.Should().BeTrue();
        await StartAsync(session, site);

        (await session.NavigateLoadedAsync(site.Url("/b.html"))).IsOk.Should().BeTrue();
        await SettleAsync(session);
        var ticks = site.Server.Hits("/tick");
        await Task.Delay(300);
        await session.AdvanceAsync();

        site.Server.Hits("/tick").Should().Be(ticks);
    }

    // Pages whose work never settles start it after load, which would otherwise wait for it. The page then runs
    // for a while and paints, so the session holds a frame of it.
    private static async Task StartAsync(PageSession session, Site site)
    {
        if ((await session.GetStateAsync()).Url!.EndsWith("/lazy.html", StringComparison.Ordinal))
        {
            (await session.NavigateLoadedAsync(LazyRealmProbe)).IsOk.Should().BeTrue();
            await session.AdvanceAsync();
        }

        if ((await session.QueryAsync("#start")).Count > 0)
        {
            (await session.ClickAsync("#start")).IsOk.Should().BeTrue();
            await site.StartedAsync((await session.GetStateAsync()).Url!);
        }

        await SettleAsync(session);
        await session.RenderAsync();
    }

    private static async Task StartAsync(LaidOutPage page)
    {
        if (page.Url.EndsWith("/lazy.html", StringComparison.Ordinal))
        {
            page.Scripting!.TryNavigateToJavaScriptUrl(LazyRealmProbe).Should().BeTrue();
        }

        page.Document.GetElementById("start")?.Click();
        await PumpAsync(page);
    }

    // Lets the page run its timers, frames and fetch completions for a while.
    private static async Task SettleAsync(PageSession session)
    {
        for (var i = 0; i < 5; i++)
        {
            await session.AdvanceAsync();
            await Task.Delay(20);
        }
    }

    private static async Task PumpAsync(LaidOutPage page)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
        {
            page.Scripting?.PumpFrame(clock.ElapsedMilliseconds, page.Viewport.Height);
            await Task.Delay(20);
        }
    }

    private static async Task<LaidOutPage> ShowAsync(LaidOutPage shown, Task<Result<LaidOutPage, RenderError>> navigation)
    {
        var next = (await navigation).Value;
        shown.Dispose();
        await PumpAsync(next);
        return next;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<List<Held>> TrackAsync(PageSession session) => Track(await session.PageAsync());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<bool> IsShownAsync(PageSession session, WeakReference<object> document)
        => document.TryGetTarget(out var target) && ReferenceEquals(target, (await session.PageAsync()).Document);

    // The document first, then what the page and its frames own.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<Held> Track(LaidOutPage page)
    {
        var held = new List<Held>();
        void Add(string name, object? target)
        {
            if (target is not null)
            {
                held.Add(new Held(name, new WeakReference<object>(target)));
            }
        }

        Add("document", page.Document);
        Add("window", page.Document.WindowTarget);
        Add("page", page);
        Add("box tree", page.Root);
        Add("style engine", page.Style);
        Add("layout session", page.LayoutSessionIfAny);
        Add("scroll state", page.ScrollState);
        Add("images", page.Images);
        Add("style sheets", page.Stylesheets);
        Add("web fonts", page.WebFonts);
        Add("font face set", page.Document.Fonts);
        Add("scripting", page.Scripting);
        Add("layout host", page.Scripting?.LayoutHost);
        foreach (var element in page.Document.DescendantElements())
        {
            Add("<" + element.LocalName + ">", element);
            if (element.LocalName == "iframe" && IFrameBinding.TryGetContext(element) is { } frame)
            {
                Add("frame context", frame);
                Add("frame document", frame.Document);
                Add("frame runtime", frame.Runtime);
                Add("frame window", frame.WindowObject);
                if (frame.WindowObject?.Get("probeTop") is { IsObject: true } top)
                {
                    Add("top window", top.AsObject);
                }

                if (frame.WindowObject?.Get("probeFn") is { IsObject: true } function && function.AsObject is JsFunction probe)
                {
                    Add("page function", probe);
                    Add("realm", probe.Realm);
                }

                if (frame.WindowObject?.Get("probeClosure") is { IsObject: true } closure)
                {
                    Add("page closure", closure.AsObject);
                }
            }
        }

        return held;
    }

    private static IEnumerable<string> Names(List<Held> held) => held.Select(static h => h.Name);

    // The names of the tracked objects still alive once what the navigation left running has stopped.
    private static async Task<List<string>> AliveAfterCollectionAsync(List<Held> held)
    {
        var settle = System.Diagnostics.Stopwatch.StartNew();
        Collect();
        while (AnyAlive(held) && settle.ElapsedMilliseconds < 2_000)
        {
            await Task.Delay(20);
            Collect();
        }

        return held.Where(static h => h.Ref.TryGetTarget(out _)).Select(static h => h.Name).Distinct().ToList();
    }

    private static bool AnyAlive(List<Held> held) => held.Any(static h => h.Ref.TryGetTarget(out _));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Collect()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    private sealed record Held(string Name, WeakReference<object> Ref);

    private sealed class Site : IDisposable
    {
        private Site(ImageRouteServer server, OpenStreams streams)
        {
            Server = server;
            Streams = streams;
        }

        public ImageRouteServer Server { get; }

        public OpenStreams Streams { get; }

        public string Url(string path) => Server.Origin + path;

        // Completes when the work that the page at url starts has begun.
        public Task StartedAsync(string url)
        {
            var started = new Uri(url).AbsolutePath switch
            {
                "/worker.html" => Server.Requested("/tick"),
                "/network.html" => Task.WhenAll(Server.Requested("/held-fetch"), Server.Requested("/held-socket"),
                    Server.Requested("/held-events"), Streams.Opened("/socket"), Streams.Opened("/events")),
                _ => Task.CompletedTask,
            };
            return started.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public static async Task<Site> StartAsync()
        {
            var server = await ImageRouteServer.StartAsync();
            var streams = new OpenStreams();
            server.Page("/b.html", "<p>b</p>");
            server.Page("/lazy.html", "<h1>lazy</h1><p>text</p>");
            server.Page("/static.html", "<h1>static</h1><p>text <b>bold</b></p><ul><li>one<li>two</ul>");
            server.Page("/script.html", """
                <p id=out>start</p>
                <a id=link href="/b.html">link</a>
                <button id=location onclick="location.href = '/b.html'">go</button>
                <div id=end style="margin-top: 400px">end</div>
                <script>
                const out = document.getElementById('out');
                setInterval(function () { out.dataset.n = String(Date.now()); out.offsetHeight; }, 5);
                setTimeout(function later() { setTimeout(later, 50); }, 50);
                requestAnimationFrame(function frame() { requestAnimationFrame(frame); });
                new MutationObserver(function () {}).observe(document.body, { subtree: true, attributes: true });
                new ResizeObserver(function () {}).observe(out);
                new IntersectionObserver(function () {}).observe(out);
                document.addEventListener('click', function () {});
                window.addEventListener('message', function () {});
                window.keep = { doc: document, out: out };
                Promise.resolve().then(function () { out.textContent = 'ticking'; });
                </script>
                """);
            const string sharedScript = """
                function sharedWork(n) { var sum = 0; for (var i = 0; i < n; i++) { sum += i * 2; } return sum; }
                function makeCounter() { var count = 0; return function () { count++; return sharedWork(3) + count; }; }
                """;
            server.Raw("/shared.js", static () => ImageRouteServer.Response(200, "text/javascript", Encoding.UTF8.GetBytes(sharedScript)));
            server.Page("/realm.html", """
                <iframe srcdoc="<p>frame</p>"></iframe>
                <p id=out></p>
                <script src="/shared.js"></script>
                <script>
                var probeFn = function () { return sharedWork(4) + document.title.length; };
                var probeClosure = makeCounter();
                for (var i = 0; i < 50; i++) { probeFn(); probeClosure(); }
                document.getElementById('out').textContent = String(probeFn());
                // The host reads a frame's own globals, so the frame carries the probes.
                addEventListener('load', function () {
                  frames[0].probeTop = window;
                  frames[0].probeFn = probeFn;
                  frames[0].probeClosure = probeClosure;
                });
                </script>
                """);
            server.Page("/shared.html", """
                <p id=out></p>
                <script src="/shared.js"></script>
                <script>
                var next = makeCounter();
                for (var i = 0; i < 50; i++) { next(); }
                document.getElementById('out').textContent = String(sharedWork(4));
                </script>
                """);
            server.Page("/leave.html", """
                <p>leaving</p>
                <script>setTimeout(function () { location.href = '/b.html'; }, 20);</script>
                """);
            server.Page("/child.html", """
                <p>child</p>
                <script>
                setInterval(function () { document.title = String(Date.now()); }, 5);
                parent.addEventListener('message', function () {});
                </script>
                """);
            server.Page("/frames.html", """
                <iframe src="/child.html"></iframe>
                <iframe srcdoc="<p>srcdoc</p><script>setInterval(function () {}, 5)</script>"></iframe>
                <iframe></iframe>
                <script>
                frames[2].document.body.textContent = 'blank';
                frames[0].addEventListener('message', function () {});
                </script>
                """);
            server.Svg("/image.svg", 40, 30, "red");
            server.Svg("/background.svg", 20, 20, "blue");
            server.Raw("/font.ttf", static () => ImageRouteServer.Response(200, "font/ttf", FontBytes()));
            server.Page("/media.html", """
                <style>
                @font-face { font-family: Probe; src: url(/font.ttf); }
                p { font-family: Probe; }
                div { width: 40px; height: 40px; background-image: url(/background.svg); }
                </style>
                <p>web font text</p>
                <img src="/image.svg">
                <div></div>
                <script>
                const image = new Image();
                image.src = '/image.svg';
                document.fonts.load('16px Probe');
                </script>
                """);
            server.Raw("/worker.js", static () => ImageRouteServer.Response(200, "text/javascript", Encoding.UTF8.GetBytes("""
                setInterval(function () { fetch('/tick'); }, 20);
                onmessage = function (e) { postMessage(e.data); };
                """)));
            server.Raw("/tick", static () => ImageRouteServer.Response(200, "text/plain", "tick"u8.ToArray()));
            server.Page("/worker.html", """
                <button id=start>start</button>
                <script>
                start.onclick = function () {
                  const worker = new Worker('/worker.js');
                  worker.onmessage = function (e) { worker.postMessage(e.data); };
                  worker.postMessage('ping');
                };
                </script>
                """);
            server.Hold("/held-fetch");
            server.Hold("/held-socket");
            server.Hold("/held-events");
            server.Page("/network.html", $$"""
                <button id=start>start</button>
                <script>
                start.onclick = function () {
                  fetch('/held-fetch').then(function (r) { return r.text(); });
                  new WebSocket('ws://' + location.host + '/held-socket').onmessage = function () {};
                  new EventSource('/held-events').onmessage = function () {};
                  new WebSocket('{{streams.WebSocketUrl("/socket")}}').onmessage = function (e) { document.body.dataset.socket = e.data; };
                  new EventSource('{{streams.Url("/events")}}').onmessage = function (e) { document.body.dataset.events = e.data; };
                };
                </script>
                """);
            server.Page("/animated.html", """
                <style>
                @keyframes spin { to { transform: rotate(360deg); } }
                #spin { width: 20px; height: 20px; background: red; animation: spin 1s linear infinite; }
                #fade { width: 20px; height: 20px; background: blue; transition: opacity 10s; }
                </style>
                <div id=spin></div>
                <div id=fade></div>
                <svg width=60 height=40><rect width=30 height=20 fill=green><animate attributeName=width from=10 to=50 dur=1s repeatCount=indefinite /></rect><circle cx=45 cy=20 r=10 /></svg>
                <script>
                requestAnimationFrame(function () { document.getElementById('fade').style.opacity = '0'; });
                document.getElementById('spin').animate([{ opacity: 1 }, { opacity: 0 }], { duration: 1000, iterations: Infinity });
                const channel = new BroadcastChannel('retention');
                channel.onmessage = function () {};
                navigator.locks.request('retention', function () { return new Promise(function () {}); });
                indexedDB.open('retention').onsuccess = function (e) { window.db = e.target.result; };
                </script>
                """);
            server.Page("/input.html", """
                <div id=hover style="height: 200px" onmouseover="this.dataset.hovered = 1">hover</div>
                <input id=field>
                <script>document.addEventListener('keydown', function () {});</script>
                """);
            return new Site(server, streams);
        }

        private static byte[] FontBytes()
        {
            var assembly = typeof(FontFaceRegistry).Assembly;
            var resource = assembly.GetManifestResourceNames()
                .First(static name => name.EndsWith("GeistMono-Variable.ttf", StringComparison.OrdinalIgnoreCase));
            using var stream = assembly.GetManifestResourceStream(resource)!;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }

        public void Dispose()
        {
            Server.Dispose();
            Streams.Dispose();
        }
    }
}
