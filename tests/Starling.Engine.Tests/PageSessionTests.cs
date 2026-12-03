// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

[TestClass]
public sealed class PageSessionTests
{
    [TestMethod]
    [DataRow("localStorage", false, "null")]
    [DataRow("sessionStorage", true, "written")]
    [DataRow("sessionStorage", false, "null")]
    [DataRow("localStorage", true, "written")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webstorage.html#webstorage", "12")]
    public async Task Host_storage_respects_page_session_lifetime(string store, bool sameSession, string expected)
    {
        using var files = new Pages();
        files.Write("write.html", $"<script>{store}.setItem('key', 'written')</script>");
        files.Write("read.html", $"<title></title><script>document.querySelector('title').textContent = String({store}.getItem('key'))</script>");
        using var server = await SnapshotHttpServer.StartAsync(files.Directory);
        var origin = $"http://127.0.0.1:{server.Port}";
        await using var first = new PageSession();
        await using var second = new PageSession();
        (await first.NavigateAsync(origin + "/write.html")).IsOk.Should().BeTrue();
        var read = await (sameSession ? first : second).NavigateAsync(origin + "/read.html");
        read.Value.Title.Should().Be(expected);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#dom-history-length", "7.2.3")]
    public async Task Host_history_length_includes_previous_documents_and_script_entries()
    {
        using var files = new Pages();
        var one = files.Write("one.html", """
            <title></title><script>
            if (!history.state) { history.pushState(null, '', '#one'); history.pushState({tag:'saved'}, '', '#two'); }
            document.querySelector('title').textContent = history.state.tag;
            </script>
            """);
        var two = files.Write("two.html", "<title></title><script>history.go(-2); document.querySelector('title').textContent = String(history.length)</script>");
        await using var session = new PageSession();
        (await session.NavigateAsync(one)).IsOk.Should().BeTrue();
        var loaded = (await session.NavigateAsync(two)).Value;
        loaded.Title.Should().Be("4");
        loaded.Url.Should().Be(two);
        var restored = (await session.BackAsync()).Value;
        restored.Url.Should().Be(one + "#two");
        restored.Title.Should().Be("saved");
        restored.History.Should().HaveCount(4);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/nav-history-apis.html#shared-history-push/replace-state-steps", "7.2.3")]
    public async Task Host_history_traverses_script_entries()
    {
        using var files = new Pages();
        var one = files.Write("one.html", """
            <p>initial</p><script>
            history.pushState({n:2}, '', '#two'); history.replaceState({n:3}, '', '#three');
            window.addEventListener('popstate', function(e){document.querySelector('p').textContent = e.state ? String(e.state.n) : 'back';});
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateAsync(one)).Value.History.Should().Equal(one, one + "#three");
        (await session.BackAsync()).Value.Url.Should().Be(one);
        (await session.QueryAsync("p")).Single().Text.Should().Be("back");
        (await session.ForwardAsync()).Value.Url.Should().Be(one + "#three");
        (await session.QueryAsync("p")).Single().Text.Should().Be("3");
    }

    [TestMethod]
    public async Task History_commits_only_successful_loads_and_new_navigation_truncates_forward_entries()
    {
        using var files = new Pages();
        var first = files.Write("one.html", """
            <title>One</title><p>one</p><div id=old style="width:80px"></div>
            <script>window.addEventListener('unload', function(){
              var old = document.getElementById('old'); old.setAttribute('class','leaving');
              console.log('old width ' + old.offsetWidth);
            });</script>
            """);
        var second = files.Write("two.html", "<title>Two</title><p>two</p>");
        var third = files.Write("three.html", "<p>three</p>");
        await using var session = new PageSession();
        (await session.NavigateAsync(first)).IsOk.Should().BeTrue();
        (await session.NavigateAsync(second)).IsOk.Should().BeTrue();
        (await session.GetConsoleAsync()).Should().Contain(e => e.Message.Contains("old width 80"));
        (await session.BackAsync()).Value.Url.Should().Be(first);
        File.Delete(new Uri(second).LocalPath);
        (await session.ForwardAsync()).IsErr.Should().BeTrue();
        var state = await session.GetStateAsync();
        state.Url.Should().Be(first);
        state.HistoryIndex.Should().Be(0);
        state.CanGoForward.Should().BeTrue();
        (await session.QueryAsync("p")).Single().Text.Should().Be("one");
        (await session.NavigateAsync(third)).IsOk.Should().BeTrue();
        (await session.GetStateAsync()).History.Should().Equal(first, third);
        (await session.ReloadAsync()).IsOk.Should().BeTrue();
        (await session.GetStateAsync()).History.Should().HaveCount(2);
    }

    [SpecFact]
    [Spec("cssom-view", "https://drafts.csswg.org/cssom-view/#dom-htmlelement-offsetwidth", "7")]
    [Spec("ui-events", "https://w3c.github.io/uievents/#event-type-keydown", "3.7.4.1")]
    public async Task Input_runs_scripts_and_honors_cancellation_without_a_window()
    {
        using var files = new Pages();
        var url = files.Write("input.html", """
            <input id=q value=ab><button id=button>Go</button><p id=out>none</p><div id=width style="width:50vw"></div>
            <script>
            var q = document.getElementById('q');
            q.addEventListener('input', function () { document.getElementById('out').textContent = q.value; });
            q.addEventListener('keydown', function (e) { if (e.key === 'Backspace') e.preventDefault(); });
            q.addEventListener('beforeinput', function (e) { if (e.data === '!') e.preventDefault(); });
            window.addEventListener('resize', function () {
              q.setAttribute('data-viewport', innerWidth + ':' + innerHeight);
              q.setAttribute('data-width', document.getElementById('width').offsetWidth);
            });
            document.getElementById('button').addEventListener('click', function () {
              document.getElementById('out').textContent = 'clicked'; console.log('button clicked');
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(240, 120), 16));
        using var navigation = new CancellationTokenSource();
        (await session.NavigateAsync(url, navigation.Token)).IsOk.Should().BeTrue();
        navigation.Cancel();
        await session.FocusAsync("#q");
        await session.TypeTextAsync("cd");
        await session.PressKeyAsync("Backspace");
        await session.TypeTextAsync("!");
        (await session.QueryAsync("#q")).Single().Value.Should().Be("abcd");
        (await session.QueryAsync("#out")).Single().Text.Should().Be("abcd");
        await session.ResizeAsync(new ViewportSize(320, 160));
        (await session.QueryAsync("#q[data-viewport='320:160']")).Should().HaveCount(1);
        (await session.QueryAsync("#q[data-width='160']")).Should().HaveCount(1);
        await session.ClickAsync("#button");
        (await session.QueryAsync("#out")).Single().Text.Should().Be("clicked");
        (await session.GetConsoleAsync()).Should().Contain(e => e.Message.Contains("button clicked"));
    }

    [TestMethod]
    public async Task Cpu_frame_and_hit_testing_use_the_same_scrolled_viewport()
    {
        using var files = new Pages();
        var url = files.Write("scroll.html", """
            <style>html,body{margin:0}div{height:100px}#red{background:#ff0000}#blue{background:#0000ff}</style>
            <div id=red></div><div id=blue></div>
            <script>document.getElementById('blue').addEventListener('click', function(){this.setAttribute('data-hit','yes');});</script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(80, 60), 16));
        (await session.NavigateAsync(url)).IsOk.Should().BeTrue();
        (await session.GetStateAsync()).Viewport.Should().Be(new ViewportSize(80, 60));
        using var before = await session.RenderAsync();
        before.GetPixel(20, 20).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
        await session.ScrollToAsync(0, 100);
        using var after = await session.RenderAsync();
        after.Width.Should().Be(80);
        after.Height.Should().Be(60);
        after.GetPixel(20, 20).Should().Be(((byte)0, (byte)0, (byte)255, (byte)255));
        await session.ClickAsync(20, 20);
        (await session.QueryAsync("#blue[data-hit=yes]")).Should().HaveCount(1);
        (await session.ResizeAsync(new ViewportSize(110, 70))).Viewport.Should().Be(new ViewportSize(110, 70));
        (await session.GetStateAsync()).Viewport.Should().Be(new ViewportSize(110, 70));
        using var resized = await session.RenderAsync();
        resized.Width.Should().Be(110);
        resized.Height.Should().Be(70);
    }

    [TestMethod]
    public async Task Cancelled_navigation_keeps_the_current_page_and_disposal_rejects_new_calls()
    {
        using var files = new Pages();
        var url = files.Write("page.html", "<p>keep me</p>");
        var session = new PageSession();
        try
        {
            (await session.NavigateAsync(url)).IsOk.Should().BeTrue();
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Func<Task> navigate = () => session.NavigateAsync(url, cancelled.Token);
            await navigate.Should().ThrowAsync<OperationCanceledException>();
            (await session.QueryAsync("p")).Single().Text.Should().Be("keep me");
        }
        finally
        {
            await session.DisposeAsync();
        }
        await session.DisposeAsync();
        Func<Task> query = () => session.QueryAsync("p");
        await query.Should().ThrowAsync<ObjectDisposedException>();
    }

    [TestMethod]
    public async Task Console_and_network_logs_are_isolated_between_sessions()
    {
        using var files = new Pages();
        files.Write("one.html", "<script>console.warn('only one')</script>");
        files.Write("two.html", "<script>console.log('only two')</script>");
        using var server = await SnapshotHttpServer.StartAsync(files.Directory);
        await using var first = new PageSession();
        await using var second = new PageSession();
        var one = $"http://127.0.0.1:{server.Port}/one.html";
        var two = $"http://127.0.0.1:{server.Port}/two.html";
        var results = await Task.WhenAll(first.NavigateAsync(one), second.NavigateAsync(two));
        results.Should().OnlyContain(r => r.IsOk);
        (await first.GetConsoleAsync()).Should().Contain(e => e.Message.Contains("only one"))
            .And.NotContain(e => e.Message.Contains("only two"));
        (await second.GetConsoleAsync()).Should().Contain(e => e.Message.Contains("only two"))
            .And.NotContain(e => e.Message.Contains("only one"));
        (await first.GetNetworkAsync()).Should().Contain(e => e.Url == one && e.StatusCode == 200)
            .And.NotContain(e => e.Url == two);
        (await second.GetNetworkAsync()).Should().Contain(e => e.Url == two && e.StatusCode == 200)
            .And.NotContain(e => e.Url == one);
    }

    [SpecFact]
    [Spec("selectors-4", "https://www.w3.org/TR/selectors-4/#the-hover-pseudo", "9.1")]
    public async Task Hover_reflows_the_page_and_the_frame_clock_runs_timers_and_css_animations()
    {
        using var files = new Pages();
        var url = files.Write("frames.html", """
            <style>
            html,body{margin:0}#hover{width:20px;height:20px;background:red}
            #hover:hover{width:60px;background:blue}
            @keyframes color{from{background-color:rgb(255,0,0)}to{background-color:rgb(0,0,255)}}
            #animated{width:80px;height:40px;animation:color 1000ms linear forwards}
            </style>
            <div id=hover></div><div id=animated></div><p id=timer>waiting</p>
            <script>
            document.getElementById('hover').addEventListener('click',function(){
              setTimeout(function(){document.getElementById('timer').textContent='fired';},50);
            });
            </script>
            """);
        await using var session = new PageSession(new RenderOptions(new ViewportSize(120, 100), 16));
        (await session.NavigateAsync(url)).IsOk.Should().BeTrue();
        await session.MoveAsync(10, 10);
        (await session.GetComputedStyleAsync("#hover", Starling.Css.Properties.PropertyId.Width)).Should().Be("60px");
        using var hover = await session.RenderAsync();
        hover.GetPixel(50, 10).Should().Be(((byte)0, (byte)0, (byte)255, (byte)255));
        await session.ClickAsync("#hover");
        (await session.QueryAsync("#timer")).Single().Text.Should().Be("waiting");
        await session.AdvanceAsync(100);
        (await session.QueryAsync("#timer")).Single().Text.Should().Be("fired");
        using var early = await session.RenderAsync();
        await session.AdvanceAsync(900);
        using var late = await session.RenderAsync();
        early.GetPixel(30, 40).R.Should().BeGreaterThan(early.GetPixel(30, 40).B);
        late.GetPixel(30, 40).B.Should().BeGreaterThan(late.GetPixel(30, 40).R);
    }

    [TestMethod]
    public async Task Cancelling_an_in_flight_load_releases_waiters_and_keeps_the_previous_document()
    {
        using var files = new Pages();
        var original = files.Write("original.html", "<p>original</p>");
        using var server = new ConcurrencyTrackingServer(new Dictionary<string, Route>
        {
            ["/slow"] = new("text/html", "<p>must not commit</p><script defer src='/wait.js'></script>", 0),
            ["/wait.js"] = new("text/javascript", "document.body.textContent = 'too late';", 10_000),
        });
        await using var session = new PageSession();
        (await session.NavigateAsync(original)).IsOk.Should().BeTrue();
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = session.NavigateAsync($"http://127.0.0.1:{server.Port}/slow", cancellation.Token);
        while (server.RequestsServed < 2)
        {
            await Task.Delay(10, deadline.Token);
        }
        var query = session.QueryAsync("p");
        query.IsCompleted.Should().BeFalse("page access waits for navigation to release the session");
        cancellation.Cancel();
        Func<Task> navigate = () => pending;
        await navigate.Should().ThrowAsync<OperationCanceledException>();
        (await query).Single().Text.Should().Be("original");
        (await session.GetStateAsync()).History.Should().Equal(original);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/links.html#following-hyperlinks", "4.6.4")]
    public async Task Links_resolve_relative_urls_unless_the_click_is_cancelled()
    {
        using var files = new Pages();
        var first = files.Write("links.html", """
            <a id=blocked href=next.html>Stay</a><a id=go href=next.html><span id=label>Go</span></a>
            <script>document.getElementById('blocked').addEventListener('click', function(e){e.preventDefault();});</script>
            """);
        var next = files.Write("next.html", "<p>destination</p>");
        await using var session = new PageSession();
        (await session.NavigateAsync(first)).IsOk.Should().BeTrue();
        (await session.ClickAsync("#blocked")).Value.Url.Should().Be(first);
        (await session.GetStateAsync()).History.Should().Equal(first);
        (await session.ClickAsync("#label")).Value.Url.Should().Be(next);
        (await session.QueryAsync("p")).Single().Text.Should().Be("destination");
        (await session.BackAsync()).Value.Url.Should().Be(first);
    }

    private sealed class Pages : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "starling-page-session-" + Guid.NewGuid());

        public Pages() => System.IO.Directory.CreateDirectory(Directory);

        public string Write(string name, string html)
        {
            var path = Path.Combine(Directory, name);
            File.WriteAllText(path, "<!doctype html><html><body>" + html + "</body></html>");
            return new Uri(path).AbsoluteUri;
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
