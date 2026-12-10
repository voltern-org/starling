// SPDX-License-Identifier: Apache-2.0
using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Bindings.Backend;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Net.Fetch;
using Starling.Spec;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Bindings.Tests;

/// <summary>
/// Scripts that page script inserts after load. Their fetches finish on other
/// threads, but each script runs as a task of the page's event loop, on the
/// thread that pumps the session. The fetcher holds every script until the
/// test releases it.
/// </summary>
[TestClass]
public sealed class InsertedScriptTaskTests
{
    private const string Prepare = "https://html.spec.whatwg.org/multipage/scripting.html#prepare-the-script-element";

    [SpecFact]
    [Spec("html", Prepare, "4.12.1.1")]
    public void A_script_whose_fetch_finishes_inside_another_task_runs_later_on_the_pumping_thread()
    {
        using var page = new Page();
        var pumpThread = Environment.CurrentManagedThreadId;
        page.OnConsole = message =>
        {
            // Finish the fetch from another thread while page script is mid-task.
            if (message == "release")
            {
                Task.Run(() => page.Release("chunk.js", "log('chunk:' + phase); console.log('chunk-thread');")).Wait();
            }
        };
        page.Run("window.phase = 'before'; insert('chunk.js');");
        page.Session.PumpFrame(0);

        page.Run("phase = 'middle'; console.log('release'); phase = 'end';");
        page.Session.PumpFrame(16);

        page.Log.Should().Equal("chunk:end", "load:chunk.js");
        page.ConsoleThreads("chunk-thread").Should().Equal(pumpThread);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/scripting.html#set-of-scripts-that-will-execute-as-soon-as-possible", "4.12.1.1")]
    [Spec("html", "https://html.spec.whatwg.org/multipage/scripting.html#list-of-scripts-that-will-execute-in-order-as-soon-as-possible", "4.12.1.1")]
    public void Async_scripts_run_when_ready_and_ordered_scripts_wait_for_earlier_ones()
    {
        using var page = new Page();
        page.Run("""
            insert('async-1.js');
            insert('async-2.js');
            insert('ordered-1.js', false);
            insert('ordered-2.js', false);
            """);
        page.Session.PumpFrame(0);

        page.Release("async-2.js", "log('async-2');");
        page.Release("ordered-2.js", "log('ordered-2');");
        page.Session.PumpFrame(16);
        page.Log.Should().Equal("async-2", "load:async-2.js");

        page.Release("ordered-1.js", "log('ordered-1');");
        page.Session.PumpFrame(32);
        page.Log.Should().Equal("async-2", "load:async-2.js", "ordered-1", "load:ordered-1.js", "ordered-2", "load:ordered-2.js");

        page.Release("async-1.js", "log('async-1');");
        page.Session.PumpFrame(48);
        page.Log.Should().Equal(
            "async-2", "load:async-2.js", "ordered-1", "load:ordered-1.js", "ordered-2", "load:ordered-2.js", "async-1", "load:async-1.js");
    }

    [SpecFact]
    [Spec("html", Prepare, "4.12.1.1")]
    public void Attributes_set_after_src_and_before_insertion_take_effect()
    {
        using var page = new Page();
        page.Run("""
            function late(name, configure) {
                var s = document.createElement('script');
                s.onload = function () { log('load:' + name); };
                s.src = name;
                configure(s);
                document.head.appendChild(s);
            }
            late('ordered-1.js', function (s) { s.async = false; });
            late('ordered-2.js', function (s) { s.async = false; });
            late('module.js', function (s) { s.type = 'module'; });
            """);
        page.Release("dep.js", "export const v = 'dep';");
        page.Release("module.js", "import { v } from './dep.js'; log('module:' + v + ':' + (document.currentScript === null));");
        page.Release("ordered-2.js", "log('ordered-2');");
        page.Session.PumpFrame(0);
        page.Log.Should().Equal("module:dep:true", "load:module.js");

        page.Release("ordered-1.js", "log('ordered-1');");
        page.Session.PumpFrame(16);
        page.Log.Should().Equal("module:dep:true", "load:module.js", "ordered-1", "load:ordered-1.js", "ordered-2", "load:ordered-2.js");
    }

    [SpecFact]
    [Spec("html", Prepare, "4.12.1.1")]
    public void Setting_src_on_an_inserted_empty_script_applies_the_prepare_rules()
    {
        using var page = new Page();
        page.Run("""
            function empty(name, configure) {
                var s = document.createElement('script');
                configure(s);
                s.onload = function () { log('load:' + name); };
                document.head.appendChild(s);
                s.src = name;
            }
            empty('nomodule.js', function (s) { s.noModule = true; });
            empty('event.js', function (s) { s.setAttribute('event', 'onclick'); s.setAttribute('for', 'window'); });
            empty('data.js', function (s) { s.type = 'text/plain'; });
            empty('runs.js', function () {});
            var detached = document.createElement('script');
            detached.src = 'detached.js';
            """);
        page.Release("nomodule.js", "log('nomodule');");
        page.Release("event.js", "log('event');");
        page.Release("data.js", "log('data');");
        page.Release("detached.js", "log('detached');");
        page.Release("runs.js", "log('runs');");
        page.Session.PumpFrame(0);

        page.Log.Should().Equal("runs", "load:runs.js");
    }

    [SpecFact]
    [Spec("html", Prepare, "4.12.1.1")]
    public void An_inserted_inline_script_with_async_runs_at_once()
    {
        using var page = new Page();
        page.Run("""
            var s = document.createElement('script');
            s.async = true;
            s.textContent = "log('inline')";
            document.head.appendChild(s);
            log('after');
            """);

        page.Log.Should().Equal("inline", "after");
    }

    [SpecFact]
    [Spec("html", Prepare, "4.12.1.1")]
    public async Task A_fetched_script_counts_as_settled_and_runs_at_the_next_pump()
    {
        using var page = new Page();
        page.Run("insert('chunk.js');");
        var settled = page.Session.WhenInsertedScriptsSettle();
        settled.IsCompleted.Should().BeFalse();

        await Task.Run(() => page.Release("chunk.js", "log('chunk');"));
        await settled.WaitAsync(TimeSpan.FromSeconds(10));
        page.Log.Should().BeEmpty();

        page.Session.PumpFrame(16);
        page.Log.Should().Equal("chunk", "load:chunk.js");
    }

    [SpecFact]
    [Spec("html", Prepare, "4.12.1.1")]
    public async Task A_load_time_pump_holds_the_clock_until_the_script_arrives_and_runs_it_on_its_own_thread()
    {
        using var page = new Page();
        page.Run("insert('chunk.js'); setTimeout(function () { log('watchdog'); }, 0);");

        page.Session.PumpOnce().Should().BeFalse();
        page.Session.HasPendingHostAsyncWork.Should().BeTrue();
        page.Log.Should().BeEmpty();

        var settled = page.Session.WhenInsertedScriptsSettle();
        await Task.Run(() => page.Release("chunk.js", "log('chunk'); console.log('chunk-thread');"));
        await settled.WaitAsync(TimeSpan.FromSeconds(10));
        var pumpThread = Environment.CurrentManagedThreadId;
        while (page.Session.PumpOnce() && page.Log.Length < 3)
        {
        }

        page.Log.Should().Equal("chunk", "load:chunk.js", "watchdog");
        page.ConsoleThreads("chunk-thread").Should().Equal(pumpThread);
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#fetch-the-descendants-of-and-link-a-module-script", "8.1.4.2")]
    public void Timers_run_while_an_inserted_module_waits_for_an_import()
    {
        using var page = new Page();
        page.Run("""
            insert('main.mjs', undefined, 'module');
            setTimeout(function () { log('timer'); }, 0);
            """);
        page.Release("main.mjs", "import './dep.mjs'; log('main');");

        var frame = Task.Run(() => page.Session.PumpFrame(16));

        frame.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        page.Log.Should().Equal("timer");

        page.Release("dep.mjs", "log('dep');");
        page.PumpUntil(() => page.Log.Length == 4);
        page.Log.Should().Equal("timer", "dep", "main", "load:main.mjs");
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ContinueDynamicImport", "16.2.1.9")]
    public void Dynamic_import_settles_from_a_task_while_timers_keep_running()
    {
        using var page = new Page();
        page.Run("""
            import('./lazy.mjs').then(function (ns) { log('import:' + ns.v); });
            setTimeout(function () { log('timer'); }, 0);
            """);

        var frame = Task.Run(() => page.Session.PumpFrame(16));

        frame.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        page.Log.Should().Equal("timer");

        page.Release("lazy.mjs", "export const v = 'lazy';");
        page.PumpUntil(() => page.Log.Length == 2);
        page.Log.Should().Equal("timer", "import:lazy");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/parsing.html#scriptEndTag", "13.2.6.4.8")]
    public async Task A_script_created_parser_pauses_for_its_blocking_script_while_the_event_loop_runs()
    {
        using var page = new Page();
        page.Run("""
            document.open();
            document.write('<script src="blocking.js"></script><p id="after"></p>');
            document.close();
            setTimeout(function () { console.log('timer:' + !!document.getElementById('after')); }, 0);
            """);

        page.Session.PumpFrame(16);
        page.ConsoleThreads("timer:false").Should().HaveCount(1);

        var settled = page.Session.WhenInsertedScriptsSettle();
        page.Release("blocking.js", "console.log('blocking:' + !!document.getElementById('after'));");
        await settled.WaitAsync(TimeSpan.FromSeconds(10));
        page.Session.PumpFrame(32);
        page.Run("console.log('after:' + !!document.getElementById('after'));");

        page.ConsoleThreads("blocking:false").Should().HaveCount(1);
        page.ConsoleThreads("after:true").Should().HaveCount(1);
    }

    [SpecFact]
    [Spec("ecma262", "https://tc39.es/ecma262/#sec-ContinueDynamicImport", "16.2.1.9")]
    public void A_failed_fetch_rejects_every_importer_waiting_for_it()
    {
        using var page = new Page();
        page.Run("""
            import('./shared.mjs').then(function () { log('first:ok'); }, function (e) { log('first:' + e.name); });
            import('./shared.mjs').then(function () { log('second:ok'); }, function (e) { log('second:' + e.name); });
            insert('importer.mjs', undefined, 'module');
            """);
        page.Release("importer.mjs", "import './shared.mjs'; log('importer:ran');");
        page.Session.PumpFrame(16);
        page.Fetching("shared.mjs").Should().BeTrue();
        page.Log.Should().BeEmpty();

        page.Fail("shared.mjs");
        page.PumpUntil(() => page.Log.Length == 3);

        page.Log.Should().BeEquivalentTo("first:TypeError", "second:TypeError", "error:importer.mjs");
    }

    [SpecFact]
    [Spec("html", "https://html.spec.whatwg.org/multipage/webappapis.html#creating-a-css-module-script", "8.1.4.6")]
    public void A_css_module_exports_a_constructed_style_sheet()
    {
        using var page = new Page();
        page.Run("""
            import('./theme.css', { with: { type: 'css' } }).then(function (ns) {
                var sheet = ns.default;
                log(sheet instanceof CSSStyleSheet);
                log(sheet.cssRules.length + ':' + sheet.cssRules[0].selectorText);
                document.adoptedStyleSheets = [sheet];
                log(document.adoptedStyleSheets.length);
            }, function (e) { log('rejected:' + e.name); });
            """);
        page.Release("theme.css", "@import url(other.css); p { color: red; }");

        page.PumpUntil(() => page.Log.Length == 3);

        page.Log.Should().Equal("true", "1:p", "1");
    }

    private sealed class Page : IDisposable
    {
        private const string Base = "https://example.test/app/";

        private readonly StarlingHttpClient _http = new();
        private readonly Element _html;
        private readonly ConcurrentDictionary<string, TaskCompletionSource<ScriptSource?>> _fetches = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<(string Message, int Thread)> _console = new();

        public Page()
        {
            var document = new Document();
            _html = document.CreateElement("html");
            document.AppendChild(_html);
            _html.AppendChild(document.CreateElement("head"));
            _html.AppendChild(document.CreateElement("body"));

            Session = new StarlingScriptEngineFactory(Starling.Js.Parse.ParsedSourceCache.Shared).CreateSession(new ScriptSessionOptions(
                Document: document,
                BaseUrl: UrlParser.Parse(Base + "index.html").Value,
                Fetcher: Fetch,
                Http: _http,
                LayoutHost: null,
                LoggerFactory: NullLoggerFactory.Instance)
            {
                CanvasHost = null,
                Clock = LoopClock.Stepped,
                WorkQueued = null,
                WindowState = WindowState.Create(Base + "index.html"),
                DevicePixelRatio = 1,
            });
            Session.ConsoleSink = (_, message) =>
            {
                _console.Enqueue((message, Environment.CurrentManagedThreadId));
                OnConsole?.Invoke(message);
            };
            Session.RunClassicScript("""
                globalThis.log = function (value) {
                    var root = document.documentElement, previous = root.getAttribute('data-log');
                    root.setAttribute('data-log', previous === null ? String(value) : previous + ';' + value);
                };
                globalThis.insert = function (name, async, type) {
                    var s = document.createElement('script');
                    if (async === false) { s.async = false; }
                    if (type) { s.type = type; }
                    s.onload = function () { log('load:' + name); };
                    s.onerror = function () { log('error:' + name); };
                    s.src = name;
                    document.head.appendChild(s);
                };
                """, "<setup>");
        }

        public IScriptSession Session { get; }

        public Action<string>? OnConsole { get; set; }

        public string[] Log => _html.GetAttribute("data-log")?.Split(';') ?? [];

        public void Run(string source) => Session.RunClassicScript(source, Base + "test.js");

        /// <summary>Pumps frames on one thread until <paramref name="done"/> holds.</summary>
        public void PumpUntil(Func<bool> done)
        {
            Task.Run(() =>
            {
                for (var now = 32; !done(); now += 16)
                {
                    Session.PumpFrame(now);
                    if (now > 32 * 1000)
                    {
                        throw new TimeoutException("The page never reached the expected state.");
                    }

                    Thread.Sleep(1);
                }
            }).Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        }

        public int[] ConsoleThreads(string message) =>
            [.. _console.Where(entry => entry.Message == message).Select(static entry => entry.Thread)];

        /// <summary>Completes the fetch of <paramref name="name"/> on the calling thread.</summary>
        public void Release(string name, string source) =>
            Release(name, source, Path.GetExtension(name) switch
            {
                ".css" => "text/css",
                ".json" => "application/json",
                _ => "text/javascript",
            });

        /// <summary>Completes the fetch of <paramref name="name"/> with a response of MIME type <paramref name="mimeType"/>.</summary>
        public void Release(string name, string source, string mimeType) =>
            Gate(Base + name).SetResult(new ScriptSource(source, false, mimeType));

        /// <summary>Fails the fetch of <paramref name="name"/>.</summary>
        public void Fail(string name) => Gate(Base + name).SetResult(null);

        /// <summary>True once the page has started fetching <paramref name="name"/>.</summary>
        public bool Fetching(string name) => _fetches.ContainsKey(Base + name);

        private TaskCompletionSource<ScriptSource?> Gate(string url) => _fetches.GetOrAdd(url, static _ => new());

        private Task<ScriptSource?> Fetch(StarlingUrl url, CorsSettings cors, Starling.Net.Csp.RequestMetadata metadata,
            Starling.Net.Csp.CspList csp, Starling.Net.Fetch.ReferrerPolicy referrerPolicy, LocalFileGuard localFiles, CancellationToken ct) => Gate(url.ToString()).Task;

        public void Dispose()
        {
            Session.Dispose();
            _http.Dispose();
        }
    }
}
