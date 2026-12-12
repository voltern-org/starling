// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Starling.Spec;

namespace Starling.Engine.Tests;

[TestClass]
public sealed class PageSessionScriptNavigationTests
{
    private const string Html = "https://html.spec.whatwg.org/multipage/";

    [SpecFact]
    [Spec("html", Html + "nav-history-apis.html#window-open-steps", "7.2.2.1")]
    public async Task Window_open_resolves_relative_urls_and_consumes_one_activation()
    {
        using var server = RoutedHttpServer.Start();
        var url = server.Page("/source", """
            <base href="/docs/"><button id=open>Read</button>
            <script>
            window.open('uninvited');
            document.querySelector('button').onclick = () => {
              window.open('guide', 'notes');
              window.open('extra');
              document.title = `${navigator.userActivation.isActive}:${navigator.userActivation.hasBeenActive}`;
            };
            </script>
            """);
        List<TabNavigation> tabs = [];
        await using var session = new PageSession(new RenderOptions(new ViewportSize(640, 480)) { OpenTab = tabs.Add });
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        tabs.Should().BeEmpty();

        var source = (await session.ClickAsync("#open")).Value;

        source.History.Should().Equal(url);
        source.Title.Should().Be("false:true");
        var tab = tabs.Should().ContainSingle().Which;
        tab.Url.Should().Be(server.Url("/docs/guide"));
        tab.Name.Should().Be("notes");
        tab.Background.Should().BeFalse();
    }

    [SpecFact]
    [Spec("html", Html + "nav-history-apis.html#window-open-steps", "7.2.2.1")]
    public async Task Window_open_can_target_self_without_opening_a_tab_and_rejects_invalid_urls()
    {
        using var server = RoutedHttpServer.Start();
        var url = server.Page("/source", """
            <script>
            try { window.open('http://[', '_self'); } catch (e) { document.title = e.name; }
            document.title += ':' + (window.open('#read', '_self') === window);
            </script>
            """);
        await using var session = new PageSession();
        var source = (await session.NavigateLoadedAsync(url)).Value;

        source.Title.Should().Be("SyntaxError:true");
        source.Url.Should().Be(url + "#read");
    }

    [SpecFact]
    [Spec("html", Html + "nav-history-apis.html#window-open-steps", "7.2.2.1")]
    public async Task Window_open_noreferrer_discards_the_target_name_and_referrer()
    {
        using var server = RoutedHttpServer.Start();
        var url = server.Page("/source", """
            <button onclick="window.open('/report', 'notes', 'width=480, NOREFERRER = yes, noopener=0')">Report</button>
            """);
        server.Page("/report", "<script>document.title = 'from:' + document.referrer</script>");
        List<TabNavigation> tabs = [];
        await using var session = new PageSession(new RenderOptions(new ViewportSize(640, 480)) { OpenTab = tabs.Add });
        (await session.NavigateLoadedAsync(url)).IsOk.Should().BeTrue();
        (await session.ClickAsync("button")).Value.History.Should().Equal(url);
        var request = tabs.Should().ContainSingle().Which;
        request.Name.Should().BeNull();
        await using var destination = new PageSession();
        (await destination.OpenTabAsync(request, CancellationToken.None)).Value.Title.Should().Be("from:");
    }

    // rec() appends to a log in sessionStorage, which same-origin documents of one session share, and shows the log
    // as the title.
    private const string Log = """
        <title></title><script>
        function rec(x) { sessionStorage.log = (sessionStorage.log ? sessionStorage.log + ',' : '') + x; document.title = sessionStorage.log; }
        </script>
        """;

    [SpecFact]
    [Spec("html", Html + "nav-history-apis.html#dom-location-href", "7.2.4")]
    public async Task Setting_location_href_loads_the_document_after_the_old_one_unloads()
    {
        using var server = RoutedHttpServer.Start();
        var first = server.Page("/first", Log + """
            <button id=go onclick="location.href = 'second'">Go</button>
            <script>
            addEventListener('beforeunload', () => rec('beforeunload'));
            addEventListener('pagehide', () => rec('pagehide'));
            addEventListener('unload', () => rec('unload'));
            navigation.addEventListener('navigate', e => rec('navigate ' + e.navigationType + ' ' + e.destination.sameDocument));
            </script>
            """);
        var second = server.Page("/second", Log + "<script>rec('second script')</script>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(first)).IsOk.Should().BeTrue();

        var state = (await session.ClickAsync("#go")).Value;

        state.Url.Should().Be(second);
        state.History.Should().Equal(first, second);
        state.Title.Should().Be("navigate push false,beforeunload,pagehide,unload,second script");
    }

    [SpecFact]
    [Spec("html", Html + "nav-history-apis.html#dom-location-replace", "7.2.4")]
    public async Task Assign_adds_an_entry_and_replace_reuses_it()
    {
        using var server = RoutedHttpServer.Start();
        var first = server.Page("/first", "<button id=assign onclick=\"location.assign('/second')\">A</button>");
        var second = server.Page("/second", "<button id=replace onclick=\"location.replace('/third')\">R</button>");
        var third = server.Page("/third", "<p>third</p>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(first)).IsOk.Should().BeTrue();

        var assigned = (await session.ClickAsync("#assign")).Value;
        var replaced = (await session.ClickAsync("#replace")).Value;

        assigned.History.Should().Equal(first, second);
        replaced.History.Should().Equal(first, third);
        replaced.HistoryIndex.Should().Be(1);
    }

    [SpecFact]
    [Spec("html", Html + "nav-history-apis.html#location-object-navigate", "7.2.4")]
    public async Task A_location_change_before_the_document_loads_replaces_its_entry()
    {
        using var server = RoutedHttpServer.Start();
        var start = server.Page("/start", "<p>start</p>");
        var moving = server.Page("/moving", "<script>location.href = '/moved'</script>");
        var moved = server.Page("/moved", "<title>moved</title>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(start)).IsOk.Should().BeTrue();

        var state = (await session.NavigateLoadedAsync(moving)).Value;

        state.Url.Should().Be(moved);
        state.Title.Should().Be("moved");
        state.History.Should().Equal(start, moved);
        server.Hits("/moving").Should().Be(1);
    }

    [SpecFact]
    [Spec("html", Html + "nav-history-apis.html#dom-location-reload", "7.2.4")]
    public async Task Location_reload_loads_the_document_again_in_the_same_entry()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", Log + """
            <button id=reload onclick="location.reload()">Reload</button>
            <script>rec('loaded ' + navigation.activation.navigationType)</script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        var state = (await session.ClickAsync("#reload")).Value;

        state.Title.Should().Be("loaded push,loaded reload");
        state.History.Should().Equal(page);
        server.Hits("/page").Should().Be(2);
    }

    [SpecFact]
    [Spec("html", Html + "nav-history-apis.html#dom-navigation-navigate", "7.2.6.4")]
    public async Task Navigation_navigate_and_reload_load_documents()
    {
        using var server = RoutedHttpServer.Start();
        var first = server.Page("/first", """
            <button id=push onclick="navigation.navigate('/second', { history: 'push' })">Push</button>
            """);
        var second = server.Page("/second", Log + """
            <button id=reload onclick="navigation.reload()">Reload</button>
            <script>rec(navigation.activation.navigationType)</script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(first)).IsOk.Should().BeTrue();

        var pushed = (await session.ClickAsync("#push")).Value;
        var reloaded = (await session.ClickAsync("#reload")).Value;

        pushed.Url.Should().Be(second);
        reloaded.Title.Should().Be("push,reload");
        reloaded.History.Should().Equal(first, second);
    }

    [SpecFact]
    [Spec("html", Html + "nav-history-apis.html#dom-history-go", "7.2.3")]
    public async Task History_traversal_from_script_loads_other_documents()
    {
        using var server = RoutedHttpServer.Start();
        var controls = """
            <button id=back onclick="history.back()">B</button>
            <button id=forward onclick="history.forward()">F</button>
            <button id=go2 onclick="history.go(-2)">G</button>
            <button id=go0 onclick="history.go(0)">R</button>
            <button id=navback onclick="navigation.back()">NB</button>
            <button id=navforward onclick="navigation.forward()">NF</button>
            <button id=first onclick="navigation.traverseTo(navigation.entries()[0].key)">T</button>
            """;
        var one = server.Page("/one", controls);
        var two = server.Page("/two", controls);
        var three = server.Page("/three", controls);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(one)).IsOk.Should().BeTrue();
        (await session.NavigateLoadedAsync(two)).IsOk.Should().BeTrue();
        (await session.NavigateLoadedAsync(three)).IsOk.Should().BeTrue();

        (await session.ClickAsync("#back")).Value.Url.Should().Be(two);
        (await session.ClickAsync("#forward")).Value.Url.Should().Be(three);
        (await session.ClickAsync("#go2")).Value.Url.Should().Be(one);
        // Navigation API traversals run in a later task.
        (await TraverseAsync(session, "#navforward")).Url.Should().Be(two);
        (await TraverseAsync(session, "#navforward")).Url.Should().Be(three);
        (await TraverseAsync(session, "#navback")).Url.Should().Be(two);
        var traversed = await TraverseAsync(session, "#first");
        var reloaded = (await session.ClickAsync("#go0")).Value;

        traversed.Url.Should().Be(one);
        traversed.History.Should().Equal(one, two, three);
        reloaded.Url.Should().Be(one);
        server.Hits("/one").Should().Be(4);
    }

    // The session moves the page clock by at most one second per frame.
    private static async Task<PageState> StepClockAsync(PageSession session, ManualPageClock clock, long fromMs, long toMs)
    {
        PageState? state = null;
        for (var time = fromMs; time <= toMs; time += 1000)
        {
            state = await session.AdvanceAsync(clock, time);
        }

        return state!;
    }

    private static async Task<PageState> TraverseAsync(PageSession session, string selector)
    {
        (await session.ClickAsync(selector)).IsOk.Should().BeTrue();
        return await session.AdvanceAsync();
    }

    [SpecFact]
    [Spec("html", Html + "form-control-infrastructure.html#form-submission-algorithm", "4.10.21.3")]
    public async Task A_GET_form_loads_the_action_with_the_entries_as_its_query()
    {
        using var server = RoutedHttpServer.Start();
        var form = server.Page("/form", """
            <form action="/echo"><input name=q value="a b&c"><button id=send>Send</button></form>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(form)).IsOk.Should().BeTrue();

        var state = (await session.ClickAsync("#send")).Value;

        state.Url.Should().Be(server.Url("/echo?q=a+b%26c"));
        (await session.QueryAsync("#line")).Single().Text.Should().Be("GET /echo?q=a+b%26c");
        state.History.Should().Equal(form, state.Url);
    }

    [TestMethod]
    [DataRow("", "application/x-www-form-urlencoded", "q=a+b&n=1")]
    [DataRow("multipart/form-data", "multipart/form-data; boundary=", "name=\"q\"")]
    // The echo page's parser turns each CR LF of the body into LF.
    [DataRow("text/plain", "text/plain", "q=a b\nn=1\n")]
    [Spec("html", Html + "form-control-infrastructure.html#form-submission-algorithm", "4.10.21.3")]
    public async Task A_POST_form_sends_its_entries_in_the_enctype_body(string enctype, string contentType, string bodyPart)
    {
        using var server = RoutedHttpServer.Start();
        var form = server.Page("/form", $"""
            <form method=post action="/echo" enctype="{enctype}"><input name=q value="a b"><input name=n value=1>
            <button id=send>Send</button></form>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(form)).IsOk.Should().BeTrue();

        var state = (await session.ClickAsync("#send")).Value;

        state.Url.Should().Be(server.Url("/echo"));
        (await session.QueryAsync("#line")).Single().Text.Should().Be("POST /echo");
        (await session.QueryAsync("#type")).Single().Text.Should().StartWith(contentType);
        (await session.QueryAsync("#body")).Single().Text.Should().Contain(bodyPart);
    }

    [SpecFact]
    [Spec("html", Html + "form-control-infrastructure.html#form-submission-attributes", "4.10.19.6")]
    public async Task Submitter_attributes_override_the_form_and_script_submits_navigate()
    {
        using var server = RoutedHttpServer.Start();
        server.Page("/elsewhere", "<p>elsewhere</p>");
        var form = server.Page("/form", """
            <form id=f action="/elsewhere" method=get target=_self><input name=q value=x>
            <button id=send formaction="/echo" formmethod=post formenctype="text/plain">Send</button></form>
            <button id=script onclick="document.getElementById('f').submit()">Script</button>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(form)).IsOk.Should().BeTrue();

        (await session.ClickAsync("#send")).IsOk.Should().BeTrue();
        var sent = (await session.QueryAsync("#line")).Single().Text;
        var type = (await session.QueryAsync("#type")).Single().Text;
        (await session.NavigateLoadedAsync(form)).IsOk.Should().BeTrue();
        var scripted = (await session.ClickAsync("#script")).Value;

        sent.Should().Be("POST /echo");
        type.Should().Be("text/plain");
        scripted.Url.Should().Be(server.Url("/elsewhere?q=x"));
    }

    [SpecFact]
    [Spec("html", Html + "document-sequences.html#the-rules-for-choosing-a-navigable", "7.3.1.7")]
    public async Task Link_targets_follow_only_the_navigables_that_exist()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", """
            <a id=blank target=_blank href="/next">Blank</a>
            <a id=named target=other href="/next">Named</a>
            <a id=top target=_top href="/next">Top</a>
            """);
        var next = server.Page("/next", "<p>next</p>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        var blank = (await session.ClickAsync("#blank")).Value;
        var named = (await session.ClickAsync("#named")).Value;
        var top = (await session.ClickAsync("#top")).Value;

        blank.Url.Should().Be(page);
        named.Url.Should().Be(page);
        top.Url.Should().Be(next);
        server.Hits("/next").Should().Be(1);
    }

    [SpecFact]
    [Spec("html", Html + "form-control-infrastructure.html#form-submission-algorithm", "4.10.21.3")]
    public async Task A_named_form_target_sends_the_POST_only_in_the_destination_tab()
    {
        using var server = RoutedHttpServer.Start();
        var form = server.Page("/form", """
            <form action="/echo" method=post><input name=q value="a b">
            <button id=send formtarget=results>Send</button></form>
            """);
        List<TabNavigation> requests = [];
        await using var source = new PageSession(new RenderOptions(new ViewportSize(640, 480)) { OpenTab = requests.Add });
        (await source.NavigateLoadedAsync(form)).IsOk.Should().BeTrue();

        (await source.ClickAsync("#send")).Value.History.Should().Equal(form);
        var request = requests.Should().ContainSingle().Which;
        request.Name.Should().Be("results");
        await using var destination = new PageSession();
        var result = await destination.OpenTabAsync(request, CancellationToken.None);

        result.Value.History.Should().Equal(server.Url("/echo"));
        (await destination.QueryAsync("#line")).Single().Text.Should().Be("POST /echo");
        (await destination.QueryAsync("#body")).Single().Text.Should().Be("q=a+b");
        server.Hits("/echo").Should().Be(1);
    }

    [SpecFact]
    [Spec("html", Html + "document-sequences.html#the-rules-for-choosing-a-navigable", "7.3.1.7")]
    public async Task Only_an_allowed_uncanceled_activation_requests_a_tab()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", """
            <a id=blocked target=_blank href="file:///private.html">Local</a>
            <a id=cancel target=_blank href="/other" onclick="event.preventDefault()">Cancel</a>
            <a id=open target=report rel="external NOOPENER" href="/report">Report</a>
            <script>document.getElementById('open').click()</script>
            """);
        List<TabNavigation> requests = [];
        await using var source = new PageSession(new RenderOptions(new ViewportSize(640, 480)) { OpenTab = requests.Add });
        (await source.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        (await source.ClickAsync("#blocked")).Value.Url.Should().Be(page);
        (await source.ClickAsync("#cancel")).Value.Url.Should().Be(page);
        requests.Should().BeEmpty();

        (await source.ClickAsync("#open")).Value.Url.Should().Be(page);

        var request = requests.Should().ContainSingle().Which;
        request.Name.Should().BeNull();
        request.Url.Should().Be(server.Url("/report"));
    }

    [SpecFact]
    [Spec("html", Html + "dom.html#dom-document-cookie", "3.1.5")]
    public async Task Tabs_share_cookies_only_within_the_same_store()
    {
        using var server = RoutedHttpServer.Start();
        var set = server.Page("/set", "<script>document.cookie='theme=dark; Path=/'</script>");
        var read = server.Page("/read", "<script>document.title=document.cookie || 'empty'</script>");
        var options = new RenderOptions(new ViewportSize(640, 480)) { Cookies = new Net.Http.Cookies.CookieJar() };
        await using var source = new PageSession(options);
        await using var sibling = new PageSession(options);
        await using var separate = new PageSession();

        (await source.NavigateLoadedAsync(set)).IsOk.Should().BeTrue();

        (await sibling.NavigateLoadedAsync(read)).Value.Title.Should().Be("theme=dark");
        (await separate.NavigateLoadedAsync(read)).Value.Title.Should().Be("empty");
    }

    [SpecFact]
    [Spec("html", Html + "semantics.html#shared-declarative-refresh-steps", "4.2.5.3")]
    public async Task A_meta_refresh_replaces_the_entry_after_its_delay()
    {
        using var server = RoutedHttpServer.Start();
        var start = server.Page("/start", "<p>start</p>");
        var waiting = server.Page("/waiting", "<meta http-equiv=refresh content=\"10; url='/done'\"><p>waiting</p>");
        var done = server.Page("/done", "<title>done</title>");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(start)).IsOk.Should().BeTrue();
        (await session.NavigateLoadedAsync(waiting)).IsOk.Should().BeTrue();

        var early = await StepClockAsync(session, clock, 1000, 4000);
        var late = await StepClockAsync(session, clock, 5000, 15000);

        early.Url.Should().Be(waiting);
        late.Url.Should().Be(done);
        late.History.Should().Equal(start, done);
    }

    // The URL parser strips tabs anywhere in the input, so "java&#9;script:" is a javascript: URL too.
    [TestMethod]
    [DataRow("javascript:")]
    [DataRow("java&#9;script:")]
    [Spec("html", Html + "browsing-the-web.html#navigate-to-a-javascript:-url", "7.4.2.3.3")]
    public async Task A_javascript_link_runs_in_its_own_document_and_keeps_the_url(string scheme)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", $"<title>before</title><a id=run href=\"{scheme}void(document.title='ran%20it')\">Run</a>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        (await session.ClickAsync("#run")).IsOk.Should().BeTrue();
        var state = await session.AdvanceAsync();

        state.Title.Should().Be("ran it");
        state.Url.Should().Be(page);
        state.History.Should().Equal(page);
    }

    [TestMethod]
    [DataRow("127.0.0.1", "ran")]
    [DataRow("localhost", "parent")]
    [Spec("html", Html + "browsing-the-web.html#navigate-to-a-javascript:-url", "7.4.2.3.3")]
    public async Task A_javascript_url_runs_only_for_a_same_origin_initiator(string frameHost, string title)
    {
        using var server = RoutedHttpServer.Start();
        server.Page("/frame", """
            <script>try { parent.location.href = "javascript:void(document.title='ran')"; } catch (e) { }</script>
            """);
        var page = server.Page("/parent", $"<title>parent</title><iframe src=\"http://{frameHost}:{server.Port}/frame\"></iframe>");
        await using var session = new PageSession();

        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();
        var state = await session.AdvanceAsync();

        state.Title.Should().Be(title);
        state.Url.Should().Be(page);
    }

    [SpecFact]
    [Spec("html", Html + "browsing-the-web.html#navigate", "7.4.2.2")]
    public async Task An_http_page_cannot_navigate_to_a_file_url()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", "<button id=go onclick=\"location.href = 'file:///etc/hosts'\">Go</button>");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        var state = (await session.ClickAsync("#go")).Value;

        state.Url.Should().Be(page);
        (await session.GetConsoleAsync()).Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("file:"));
    }

    [SpecFact]
    [Spec("html", Html + "browsing-the-web.html#navigate", "7.4.2.2")]
    public async Task A_page_cannot_put_a_data_url_in_the_top_level_document()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", """
            <title></title>
            <button id=go onclick="navigation.navigate('data:text/html,<title>data</title>').finished.catch(e => document.title = e.name)">Go</button>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        var state = (await session.ClickAsync("#go")).Value;

        state.Url.Should().Be(page);
        state.Title.Should().Be("AbortError");
        (await session.GetConsoleAsync()).Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("data:"));
    }

    [SpecFact]
    [Spec("html", Html + "browsing-the-web.html#navigate", "7.4.2.2")]
    public async Task A_host_that_refuses_page_navigations_keeps_the_page_and_still_navigates_itself()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", """
            <title></title>
            <a id=link href="/next">Next</a>
            <button id=go onclick="navigation.navigate('/next').finished.catch(e => document.title = e.name)">Go</button>
            """);
        var next = server.Page("/next", "<title>next</title>");
        await using var session = new PageSession { RefusePageNavigations = true };
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        var clicked = (await session.ClickAsync("#link")).Value;
        var refused = (await session.ClickAsync("#go")).Value;
        var hosted = (await session.NavigateLoadedAsync(next)).Value;

        clicked.Url.Should().Be(page);
        refused.Url.Should().Be(page);
        refused.Title.Should().Be("AbortError");
        server.Hits("/next").Should().Be(1);
        hosted.Title.Should().Be("next");
        (await session.GetConsoleAsync()).Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("refuses"));
    }

    [SpecFact]
    [Spec("html", Html + "document-lifecycle.html#unload-a-document", "7.5")]
    public async Task A_page_that_navigates_itself_releases_its_locks_and_channels()
    {
        using var server = RoutedHttpServer.Start();
        var old = server.Page("/old", """
            <button id=go onclick="location.href = '/new'">Go</button>
            <script>
            navigator.locks.request('held', () => new Promise(() => { }));
            new BroadcastChannel('c').onmessage = () => sessionStorage.channel = 'old';
            </script>
            """);
        server.Page("/new", """
            <title></title>
            <script>
            new BroadcastChannel('c').postMessage('hello');
            navigator.locks.request('held', { ifAvailable: true }, lock => { document.title = lock ? 'free' : 'held'; });
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(old)).IsOk.Should().BeTrue();

        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();
        var state = await session.WhenLoadedAsync();
        await StepClockAsync(session, clock, 1000, 3000);
        server.Page("/report", "<title></title><script>document.title = String(sessionStorage.channel)</script>");
        var report = (await session.NavigateLoadedAsync(server.Url("/report"))).Value;

        state.Title.Should().Be("free");
        report.Title.Should().Be("undefined");
    }

    [SpecFact]
    [Spec("navigation-timing", "https://w3c.github.io/navigation-timing/#dom-performancenavigationtiming-type", "5")]
    public async Task Navigation_timing_reports_the_type_of_each_page_navigation()
    {
        using var server = RoutedHttpServer.Start();
        var controls = Log + """
            <button id=reload onclick="location.reload()">R</button>
            <button id=next onclick="location.href = '/two'">N</button>
            <button id=back onclick="history.back()">B</button>
            <button id=replace onclick="location.replace('/two')">P</button>
            <script>addEventListener('load', () => setTimeout(() => rec(performance.getEntriesByType('navigation')[0].type)));</script>
            """;
        var one = server.Page("/one", controls);
        server.Page("/two", controls);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(one)).IsOk.Should().BeTrue();

        foreach (var button in new[] { "#reload", "#next", "#back", "#replace" })
        {
            (await session.ClickAsync(button)).IsOk.Should().BeTrue();
            await session.WhenLoadedAsync();
        }

        var state = await session.WhenLoadedAsync();

        state.Title.Should().Be("navigate,reload,navigate,back_forward,navigate");
    }

    [SpecFact]
    [Spec("html", Html + "nav-history-apis.html#dom-location-reload", "7.2.4")]
    public async Task A_page_that_reloads_itself_while_loading_stops_at_the_navigation_budget()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/loop", "<script>location.reload()</script>");
        await using var session = new PageSession();

        var state = await session.NavigateLoadedAsync(page);
        var again = await session.AdvanceAsync();

        state.IsOk.Should().BeTrue();
        server.Hits("/loop").Should().Be(PageSession.MaxPageNavigationsPerCall + 1);
        again.History.Should().Equal(page);
        (await session.GetConsoleAsync()).Should().Contain(entry => entry.Message.Contains("stopped following page navigations"));
    }

    [SpecFact]
    [Spec("html", Html + "nav-history-apis.html#dom-location-href", "7.2.4")]
    public async Task Pages_that_send_each_other_back_and_forth_stop_at_the_navigation_budget()
    {
        using var server = RoutedHttpServer.Start();
        var a = server.Page("/a", "<script>location.href = '/b'</script>");
        server.Page("/b", "<script>location.href = '/a'</script>");
        await using var session = new PageSession();

        var state = (await session.NavigateLoadedAsync(a)).Value;

        (server.Hits("/a") + server.Hits("/b")).Should().Be(PageSession.MaxPageNavigationsPerCall + 1);
        state.History.Should().HaveCount(1);
    }

    [SpecFact]
    [Spec("fetch", "https://fetch.spec.whatwg.org/#http-redirect-fetch", "4.4")]
    public async Task A_page_navigation_follows_redirects_and_stops_a_redirect_loop()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", """
            <button id=moved onclick="location.href = '/moved'">Moved</button>
            <button id=loop onclick="location.href = '/a'">Loop</button>
            """);
        var final = server.Page("/final", "<title>final</title>");
        server.Redirect("/moved", "/final");
        server.Redirect("/a", "/b");
        server.Redirect("/b", "/a");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        var looped = (await session.ClickAsync("#loop")).Value;
        var moved = (await session.ClickAsync("#moved")).Value;

        looped.Url.Should().Be(page);
        (server.Hits("/a") + server.Hits("/b")).Should().BeLessThan(25);
        (await session.GetConsoleAsync()).Should().Contain(entry => entry.Message.StartsWith("Page navigation not loaded"));
        moved.Title.Should().Be("final");
        moved.Url.Should().Be(final);
    }

    [SpecFact]
    [Spec("html", Html + "browsing-the-web.html#navigate", "7.4.2.2")]
    public async Task Navigation_api_results_reject_when_the_other_document_cannot_load()
    {
        using var server = RoutedHttpServer.Start();
        var buttons = """
            <title></title>
            <button id=navigate onclick="navigation.navigate('/loop').finished.catch(e => document.title += 'navigate ' + e.name)">N</button>
            <button id=back onclick="navigation.back().finished.catch(e => document.title += ' back ' + e.name)">B</button>
            """;
        var one = server.Page("/one", buttons);
        var two = server.Page("/two", buttons);
        server.Redirect("/loop", "/loop");
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(one)).IsOk.Should().BeTrue();
        (await session.NavigateLoadedAsync(two)).IsOk.Should().BeTrue();
        server.Redirect("/one", "/loop");

        (await session.ClickAsync("#navigate")).IsOk.Should().BeTrue();
        (await session.ClickAsync("#back")).IsOk.Should().BeTrue();
        var state = await session.AdvanceAsync();

        state.Url.Should().Be(two);
        state.Title.Should().Be("navigate AbortError back AbortError");
    }

    [TestMethod]
    [DataRow("99999999999999999999; url=/next")]
    [DataRow("0; url=javascript:document.title='ran'")]
    [Spec("html", Html + "semantics.html#shared-declarative-refresh-steps", "4.2.5.3")]
    public async Task A_meta_refresh_with_a_huge_delay_or_a_javascript_url_does_not_navigate(string content)
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", $"<title>page</title><meta http-equiv=refresh content=\"{content}\">");
        server.Page("/next", "<title>next</title>");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        var state = await StepClockAsync(session, clock, 1000, 5000);

        state.Url.Should().Be(page);
        state.Title.Should().Be("page");
        server.Hits("/next").Should().Be(0);
    }

    [SpecFact]
    [Spec("html", Html + "browsing-the-web.html#checking-if-unloading-is-canceled", "7.4.2.4")]
    public async Task A_page_whose_navigation_fails_stays_live_and_fires_beforeunload_again()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", """
            <title></title>
            <button id=loop onclick="location.href = '/loop'">Loop</button>
            <button id=next onclick="location.href = '/next'">Next</button>
            <script>
            var ticks = 0;
            sessionStorage.beforeunload = 0;
            addEventListener('beforeunload', () => sessionStorage.beforeunload = Number(sessionStorage.beforeunload) + 1);
            setInterval(() => document.title = String(++ticks), 1000);
            </script>
            """);
        server.Page("/next", "<title></title><script>document.title = sessionStorage.beforeunload</script>");
        server.Redirect("/loop", "/loop");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        (await session.ClickAsync("#loop")).Value.Url.Should().Be(page);
        var before = (await session.GetStateAsync()).Title;
        var ticking = await StepClockAsync(session, clock, 1000, 3000);
        var next = (await session.ClickAsync("#next")).Value;

        int.Parse(ticking.Title!).Should().BeGreaterThan(int.Parse(before!));
        next.Url.Should().Be(server.Url("/next"));
        next.Title.Should().Be("2");
    }

    [SpecFact]
    [Spec("html", Html + "document-lifecycle.html#unload-a-document", "7.5")]
    public async Task The_outgoing_documents_fetches_and_workers_deliver_nothing_after_it_unloads()
    {
        using var server = RoutedHttpServer.Start();
        var release = server.Hold("/held");
        server.Page("/held", "late");
        var old = server.Page("/old", """
            <title></title>
            <button id=go onclick="fetch('/held').then(r => r.text()).then(t => sessionStorage.fetched = t); location.href = '/new'">Go</button>
            <script>
            // The worker posts before it fetches the marker, so the message is queued once the server sees it.
            var source = 'postMessage("tick"); fetch("' + location.origin + '/worker-ran"); setInterval(() => postMessage("tick"), 10)';
            var worker = new Worker(URL.createObjectURL(new Blob([source], { type: 'text/javascript' })));
            worker.onmessage = () => { sessionStorage.worker = 'old'; document.title = 'worker'; };
            </script>
            """);
        server.Page("/new", "<title></title><script>sessionStorage.removeItem('worker')</script>");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(old)).IsOk.Should().BeTrue();
        await server.FirstHit("/worker-ran").WaitAsync(TimeSpan.FromSeconds(30));
        var working = await session.AdvanceAsync(clock, 1000);

        (await session.ClickAsync("#go")).Value.Url.Should().Be(server.Url("/new"));
        release.SetResult();
        await StepClockAsync(session, clock, 3000, 6000);
        server.Page("/report", "<title></title><script>document.title = [sessionStorage.fetched, sessionStorage.worker].join(',')</script>");
        var report = (await session.NavigateLoadedAsync(server.Url("/report"))).Value;

        working.Title.Should().Be("worker");
        report.Title.Should().Be(",");
    }

    [SpecFact]
    [Spec("html", Html + "document-lifecycle.html#unload-a-document", "7.5")]
    public async Task The_outgoing_document_runs_no_callbacks_after_it_unloads()
    {
        using var server = RoutedHttpServer.Start();
        var old = server.Page("/old", """
            <button id=go onclick="location.href = '/new'">Go</button>
            <script>
            sessionStorage.ticks = 0;
            setInterval(() => sessionStorage.ticks = Number(sessionStorage.ticks) + 1, 10);
            setTimeout(() => sessionStorage.late = 'timeout', 5000);
            requestAnimationFrame(function frame() { sessionStorage.frames = 'old'; requestAnimationFrame(frame); });
            new IntersectionObserver(() => sessionStorage.observed = 'old').observe(document.body);
            </script>
            """);
        server.Page("/new", "<title></title><script>sessionStorage.removeItem('frames'); sessionStorage.removeItem('observed'); sessionStorage.atLoad = sessionStorage.ticks;</script>");
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        (await session.NavigateLoadedAsync(old)).IsOk.Should().BeTrue();
        (await session.ClickAsync("#go")).IsOk.Should().BeTrue();

        await StepClockAsync(session, clock, 1000, 3000);
        await session.ScrollToAsync(0, 10);
        await StepClockAsync(session, clock, 4000, 10000);
        server.Page("/report", "<title></title><script>document.title = [sessionStorage.ticks === sessionStorage.atLoad, sessionStorage.late, sessionStorage.frames, sessionStorage.observed].join(' ')</script>");
        var report = (await session.NavigateLoadedAsync(server.Url("/report"))).Value;

        report.Title.Should().Be("true   ");
    }

    [SpecFact]
    [Spec("html", Html + "browsing-the-web.html#navigate-fragid", "7.4.2.3.3")]
    public async Task A_host_navigation_to_a_fragment_stays_in_the_live_document()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", """
            <title></title><p id=part>part</p>
            <script>navigation.addEventListener('navigate', e => document.title = e.navigationType + ' ' + e.userInitiated + ' ' + e.cancelable);</script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        var state = (await session.NavigateLoadedAsync(page + "#part")).Value;

        state.Title.Should().Be("push true true");
        state.History.Should().Equal(page, page + "#part");
        server.Hits("/page").Should().Be(1);
    }

    [SpecFact]
    [Spec("html", Html + "browsing-the-web.html#scroll-to-fragid")]
    public async Task A_page_without_script_follows_fragment_links_and_host_fragments_in_place()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", """
            <a id=down href="#part">down</a>
            <p id=part style="margin-top: 2000px">part</p>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        var linked = (await session.ClickAsync("#down")).Value;
        var top = (await session.NavigateLoadedAsync(page + "#")).Value;

        linked.History.Should().Equal(page, page + "#part");
        linked.ScrollY.Should().BeGreaterThan(1000);
        top.History.Should().Equal(page, page + "#part", page + "#");
        top.ScrollY.Should().Be(0);
        server.Hits("/page").Should().Be(1);
    }

    [SpecFact]
    [Spec("html", Html + "browsing-the-web.html#navigate", "7.4.2.2")]
    public async Task Host_navigation_and_reload_to_a_document_fire_no_navigate_event()
    {
        using var server = RoutedHttpServer.Start();
        var page = server.Page("/page", Log + """
            <script>
            navigation.addEventListener('navigate', () => rec('navigate'));
            addEventListener('beforeunload', () => rec('beforeunload'));
            rec('loaded');
            </script>
            """);
        await using var session = new PageSession();
        (await session.NavigateLoadedAsync(page)).IsOk.Should().BeTrue();

        var reloaded = (await session.ReloadLoadedAsync()).Value;

        reloaded.Title.Should().Be("loaded,beforeunload,loaded");
    }
}
