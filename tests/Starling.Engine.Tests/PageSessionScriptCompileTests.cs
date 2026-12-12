// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Starling.Spec;

namespace Starling.Engine.Tests;

/// <summary>Scripts compile apart from the page's script thread. What a page observes stays the same: order,
/// results and the errors of scripts that do not parse.</summary>
[TestClass]
public sealed class PageSessionScriptCompileTests
{
    private const string Scripting = "https://html.spec.whatwg.org/multipage/scripting.html";
    private const string Webappapis = "https://html.spec.whatwg.org/multipage/webappapis.html";

    private const string Log = """
        <title></title><script>
        var log = [];
        function note(tag) { log.push(tag); document.title = log.join(' '); }
        </script>
        """;

    // Long enough that every engine path treats the script as a large one.
    private static string Large(string statement) =>
        "var padding = '" + new string('x', 300 * 1024) + "';\n" + statement;

    [SpecFact]
    [Spec("html", Scripting + "#prepare-the-script-element", "4.12.1.1")]
    public async Task Large_scripts_of_every_kind_run_in_order_with_their_results()
    {
        using var server = RoutedHttpServer.Start();
        server.Script("/a.js", Large("var a = 1; note('a');"));
        server.Script("/b.js", Large("note('b' + (a + 1));"));
        server.Script("/c.js", Large("note('c' + typeof a);"));
        // A dynamically inserted script can otherwise finish before the module graph.
        server.Script("/m.js", Large("""
            import { k } from '/k.js'; note('m' + k);
            var s = document.createElement('script'); s.src = '/d.js'; document.head.appendChild(s);
            """));
        server.Script("/k.js", Large("export const k = 'K';"));
        server.Script("/d.js", Large("note('dynamic');"));
        var page = server.Page("/page", Log + """
            <script defer src="/c.js"></script>
            <script type="module" src="/m.js"></script>
            <script src="/a.js"></script>
            <script src="/b.js"></script>
            """);
        await using var session = new PageSession();

        var loaded = await session.NavigateLoadedAsync(page);

        loaded.IsOk.Should().BeTrue();
        loaded.Value.Title.Should().Be("a b2 cnumber mK dynamic");
    }

    [SpecFact]
    [Spec("html", Scripting + "#prepare-the-script-element", "4.12.1.1")]
    [Spec("html", Webappapis + "#creating-a-classic-script", "8.1.4.2")]
    public async Task A_script_that_does_not_parse_stops_only_itself_and_keeps_its_events()
    {
        using var server = RoutedHttpServer.Start();
        server.Script("/bad-blocking.js", Large("note('never';"));
        server.Script("/bad-defer.js", "note('never' +);");
        server.Script("/after.js", Large("note('after');"));
        var page = server.Page("/page", Log + """
            <script src="/bad-blocking.js" onload="note('blocking-load')" onerror="note('blocking-error')"></script>
            <script>note('inline' ;</script>
            <script defer src="/bad-defer.js" onload="note('defer-load')"></script>
            <script src="/after.js"></script>
            <script>note('end');</script>
            """);
        var logs = new RecordingLoggerFactory();
        await using var session = new PageSession(loggerFactory: logs);

        var loaded = await session.NavigateLoadedAsync(page);

        loaded.IsOk.Should().BeTrue();
        loaded.Value.Title.Should().Be("blocking-load after end defer-load");
        logs.Warnings().Should().Equal(
            "Uncaught script error (" + server.Url("/bad-blocking.js") + "): SyntaxError: expected ')' after call args (got Semicolon ';') (at 2:13)",
            "Uncaught script error (<inline>): SyntaxError: expected ')' after call args (got Semicolon ';') (at 1:15)",
            "Uncaught script error (" + server.Url("/bad-defer.js") + "): SyntaxError: unexpected token RParen ')' (at 1:15)");
    }

    [SpecFact]
    [Spec("html", Scripting + "#prepare-the-script-element", "4.12.1.1")]
    public async Task Large_frame_scripts_run_in_order_and_a_changed_src_runs_its_new_script()
    {
        using var server = RoutedHttpServer.Start();
        server.Script("/fa.js", Large("note('fa'); document.getElementById('later').src = '/fc2.js';"));
        server.Script("/fc.js", Large("note('fc');"));
        server.Script("/fc2.js", Large("note('fc2');"));
        server.Page("/frame", """
            <script>var log = []; function note(tag) { log.push(tag); parent.document.title = log.join(' '); }</script>
            <script src="/fa.js"></script>
            <script>
            """ + Large("note('fi' + typeof padding);") + """
            </script>
            <script id="later" src="/fc.js"></script>
            """);
        var page = server.Page("/page", "<title></title><iframe src=\"/frame\"></iframe>");
        await using var session = new PageSession();

        var loaded = await session.NavigateLoadedAsync(page);

        loaded.IsOk.Should().BeTrue();
        loaded.Value.Title.Should().Be("fa fistring fc2");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/workers.html#run-a-worker", "10.2.4")]
    public async Task A_large_worker_script_runs_with_its_result()
    {
        using var server = RoutedHttpServer.Start();
        server.Script("/worker.js", Large("postMessage('worker ' + typeof padding);"));
        var page = server.Page("/page", """
            <title></title><script>
            new Worker('/worker.js').onmessage = function (e) { document.title = e.data; };
            </script>
            """);
        var clock = new ManualPageClock();
        await using var session = new PageSession(clock);
        await session.NavigateLoadedAsync(page);

        var title = "";
        for (var frame = 1; frame <= 400 && title.Length == 0; frame++)
        {
            await session.WaitForResourceFetchesAsync();
            title = (await session.AdvanceAsync(clock, frame * 16)).Title ?? "";
        }

        title.Should().Be("worker string");
    }

    [SpecFact]
    [Spec("html", Scripting + "#prepare-the-script-element", "4.12.1.1")]
    public async Task A_reload_runs_cached_scripts_with_the_same_results()
    {
        using var server = RoutedHttpServer.Start();
        server.Script("/a.js", Large("var runs = (window.name = String(Number(window.name || 0) + 1)); note('a' + typeof runs);"));
        server.Script("/b.js", Large("note('b');"));
        var page = server.Page("/page", Log + """
            <script src="/a.js"></script>
            <script defer src="/b.js"></script>
            """);
        await using var session = new PageSession();

        var first = await session.NavigateLoadedAsync(page);
        var reload = await session.ReloadLoadedAsync();

        first.Value.Title.Should().Be("astring b");
        reload.Value.Title.Should().Be("astring b");
    }

    [SpecFact]
    [Spec("html", Scripting + "#attr-script-defer", "4.12.1")]
    [Spec("html", Scripting + "#attr-script-async", "4.12.1")]
    public async Task A_page_with_only_deferred_module_and_async_scripts_paints_before_they_arrive()
    {
        using var server = RoutedHttpServer.Start();
        var releases = new[] { server.Hold("/defer.js"), server.Hold("/module.js"), server.Hold("/async.js") };
        server.Script("/defer.js", Large("note('defer');"));
        server.Script("/module.js", Large("note('module');"));
        server.Script("/async.js", Large("note('async');"));
        var page = server.Page("/page", Log + """
            <p id="content">Content</p>
            <script defer src="/defer.js"></script>
            <script type="module" src="/module.js"></script>
            <script async src="/async.js"></script>
            """);
        var engine = new StarlingEngine();
        string? titleAtPaint = null;
        string? contentAtPaint = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var releaseOnTimeout = timeout.Token.Register(() => Array.ForEach(releases, r => r.TrySetResult()));

        var loaded = await engine.LayoutPageAsync(page, new RenderOptions(new ViewportSize(320, 240)), onFirstPaint: painted =>
        {
            titleAtPaint = timeout.IsCancellationRequested ? "timed out" : painted.Document.GetElementsByTagName("title")[0].TextContent;
            contentAtPaint = painted.Document.GetElementById("content")?.TextContent;
            Array.ForEach(releases, r => r.TrySetResult());
        });

        loaded.IsOk.Should().BeTrue();
        using var finished = loaded.Value;
        titleAtPaint.Should().BeEmpty();
        contentAtPaint.Should().Be("Content");
        finished.Document.GetElementsByTagName("title")[0].TextContent.Split(' ').Should().BeEquivalentTo("defer", "module", "async");
    }

    [TestMethod]
    public async Task A_cancelled_navigation_drops_its_compiles_without_running_or_reporting_them()
    {
        using var server = RoutedHttpServer.Start();
        var held = server.Hold("/held.js");
        server.Script("/big.js", Large("note('big');"));
        server.Script("/held.js", "note('held');");
        var page = server.Page("/page", Log + """
            <script src="/big.js"></script>
            <script defer src="/big.js"></script>
            <script src="/held.js"></script>
            """);
        var logs = new RecordingLoggerFactory();
        var engine = new StarlingEngine(logs);
        using var cancel = new CancellationTokenSource();
        _ = server.FirstHit("/held.js").ContinueWith(_ => cancel.Cancel(), TaskScheduler.Default);

        var navigation = engine.LayoutPageAsync(page, new RenderOptions(new ViewportSize(320, 240)), cancel.Token, onFirstPaint: _ => { });
        var outcome = await FluentActions.Awaiting(() => navigation).Should().ThrowAsync<OperationCanceledException>();
        held.TrySetResult();

        outcome.Which.CancellationToken.Should().Be(cancel.Token);
        logs.Warnings().Should().BeEmpty();
        var again = await engine.LayoutPageAsync(server.Page("/again", Log + "<script src=\"/big.js\"></script>"), new RenderOptions(new ViewportSize(320, 240)));
        using var page2 = again.Value;
        page2.Title.Should().Be("big");
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings()
        {
            lock (_warnings)
            {
                return [.. _warnings];
            }
        }

        public ILogger CreateLogger(string categoryName) => new Recorder(this);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Recorder(RecordingLoggerFactory owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var message = formatter(state, exception);
                if (logLevel >= LogLevel.Warning
                    && (message.StartsWith("Uncaught script error", StringComparison.Ordinal)
                        || message.StartsWith("Script compile/run failure", StringComparison.Ordinal)))
                {
                    lock (owner._warnings)
                    {
                        owner._warnings.Add(message.TrimEnd().Replace("\n(no JS stack)", "", StringComparison.Ordinal));
                    }
                }
            }
        }
    }
}
