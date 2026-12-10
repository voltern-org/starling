// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Bindings.Backend;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Net.Http;
using Starling.Spec;
using Starling.Url;

namespace Starling.Bindings.Tests;

[TestClass]
public sealed class NavigationTimingBindingTests
{
    private const string Url = "https://example.test/page.html";

    [SpecFact]
    [Spec("hr-time", "https://w3c.github.io/hr-time/#the-performance-interface", "4 The Performance interface")]
    public void Performance_is_an_event_target_interface_with_same_object_legacy_members()
    {
        using var page = new SessionPage();
        page.Run("""
            function err(f) { try { f(); return 'none'; } catch (e) { return e.constructor.name; } }
            var got = 0;
            performance.addEventListener('x', function () { got++; });
            performance.dispatchEvent(new Event('x'));
            log([performance instanceof Performance, performance instanceof EventTarget, got,
                 Object.prototype.toString.call(performance), err(() => new Performance()), err(() => Performance()),
                 err(() => Performance.prototype.now.call({})),
                 performance.timing === performance.timing, performance.navigation === performance.navigation,
                 performance.timing instanceof PerformanceTiming, Object.keys(performance.toJSON()).join(','),
                 typeof JSON.parse(JSON.stringify(performance)).timing.navigationStart,
                 PerformanceNavigation.TYPE_NAVIGATE, PerformanceNavigation.TYPE_RELOAD,
                 PerformanceNavigation.TYPE_BACK_FORWARD, PerformanceNavigation.TYPE_RESERVED,
                 Object.keys(performance.navigation.toJSON()).join(','),
                 Object.keys(performance.timing.toJSON()).length, err(() => new PerformanceTiming())].join('|'));
            """);

        page.Log.Should().Equal(
            "true|true|1|[object Performance]|TypeError|TypeError|TypeError|true|true|true|timeOrigin,timing,navigation|number|0|1|2|255|type,redirectCount|21|TypeError");
    }

    [SpecFact]
    [Spec("navigation-timing", "https://w3c.github.io/navigation-timing/#sec-PerformanceNavigationTiming", "3 PerformanceNavigationTiming")]
    public void Session_records_document_milestones_after_the_measured_fetch()
    {
        var navigation = PastNavigation(NavigationTimingType.Reload, redirects: 2);
        var (session, root) = CreateSession(navigation);
        using var _ = session;

        session.SetDocumentReadiness(DocumentReadyState.Loading);
        session.RunClassicScript("""
            var root = document.documentElement;
            root.setAttribute('data-first', [performance.now() >= 40,
                performance.getEntriesByType('navigation').length].join('|'));
            document.addEventListener('DOMContentLoaded', function () {
                var t = performance.timing;
                root.setAttribute('data-dcl', [t.domContentLoadedEventStart > 0, t.domContentLoadedEventEnd].join('|'));
            });
            """, "test.js");
        session.SetDocumentReadiness(DocumentReadyState.Interactive);
        session.FireDomContentLoaded();
        session.SetDocumentReadiness(DocumentReadyState.Complete);
        session.FireLoad();
        session.RunClassicScript("""
            var e = performance.getEntriesByType('navigation')[0], t = performance.timing;
            var json = e.toJSON();
            root.setAttribute('data-after', [e.name, e.type, e.redirectCount, e.startTime, e.duration === e.loadEventEnd,
                e.criticalCHRestart, json.type, json.entryType, 'domComplete' in json, 'notRestoredReasons' in e,
                performance.navigation.type, performance.navigation.redirectCount,
                t.redirectStart - t.navigationStart, t.redirectEnd - t.navigationStart, t.fetchStart - t.navigationStart,
                t.domainLookupStart - t.navigationStart, t.connectEnd - t.navigationStart,
                t.secureConnectionStart - t.navigationStart, t.requestStart - t.navigationStart,
                t.responseStart - t.navigationStart, t.responseEnd - t.navigationStart,
                e.responseEnd === undefined].join('|'));
            root.setAttribute('data-order', [e.domInteractive, e.domContentLoadedEventStart, e.domContentLoadedEventEnd,
                e.domComplete, e.loadEventStart, e.loadEventEnd].every(function (v, i, a) { return v >= 40 && (i == 0 || a[i - 1] <= v); }));
            root.setAttribute('data-measure', [performance.measure('m', 'fetchStart', 'responseEnd').duration,
                (function () { try { performance.measure('u', 'unloadEventStart'); return 'none'; } catch (x) { return x.name; } })()].join('|'));
            """, "test.js");

        root.GetAttribute("data-first").Should().Be("true|0", "the entry is queued once the load event ends");
        root.GetAttribute("data-dcl").Should().Be("true|0", "the end is recorded after dispatch");
        root.GetAttribute("data-after").Should().Be(
            $"{Url}|reload|2|0|true|0|reload|navigation|true|false|1|2|1|10|11|12|20|15|20|30|40|true");
        root.GetAttribute("data-order").Should().Be("true");
        root.GetAttribute("data-measure").Should().Be("29|InvalidAccessError");
    }

    [SpecFact]
    [Spec("navigation-timing", "https://w3c.github.io/navigation-timing/#dom-performancenavigationtiming-type", "type")]
    public void Back_forward_navigation_reports_its_type_and_observers_get_the_buffered_entry()
    {
        var (session, root) = CreateSession(PastNavigation(NavigationTimingType.BackForward, redirects: 0));
        using var _ = session;
        session.RunClassicScript("""
            var root = document.documentElement;
            new PerformanceObserver(function (list) {
                var e = list.getEntries()[0];
                root.setAttribute('data-seen', [e.entryType, e.type, e.redirectCount].join('|'));
            }).observe({ type: 'navigation', buffered: true });
            """, "test.js");
        session.FireLoad();
        for (var i = 0; i < 100 && session.PumpOnce(); i++)
        {
        }

        root.GetAttribute("data-seen").Should().Be("navigation|back_forward|0");
    }

    // A navigation that started 100 ms ago: a 1–10 ms redirect, a new TLS
    // connection from 12 to 20 ms, then request, response start and end at 20,
    // 30 and 40 ms.
    private static NavigationTiming PastNavigation(NavigationTimingType type, int redirects)
    {
        var start = Stopwatch.GetTimestamp() - Ticks(100);
        long At(double ms) => start + Ticks(ms);
        var response = new ResponseTiming(At(20), At(30), At(40))
        {
            Connection = new ConnectionTiming(At(12), At(13), At(13), At(20)) { SecureConnectionStart = At(15) },
        };
        return new NavigationTiming(start, type)
        {
            Fetch = new DocumentFetchTiming(At(11), response)
            {
                Redirects = redirects > 0 ? new RedirectTiming(At(1), At(10), redirects) : null,
            },
        };
    }

    private static long Ticks(double ms) => (long)(ms * Stopwatch.Frequency / 1000);

    private static (IScriptSession Session, Element Root) CreateSession(NavigationTiming navigation)
    {
        var document = new Document();
        var html = document.CreateElement("html");
        document.AppendChild(html);
        html.AppendChild(document.CreateElement("body"));
        var history = new SessionHistory(SessionHistory.DefaultMaxEntries);
        history.Navigate(Url, new DocumentRequest.Host());
        var session = new StarlingScriptEngineFactory(Starling.Js.Parse.ParsedSourceCache.Shared).CreateSession(new ScriptSessionOptions(
            Document: document,
            BaseUrl: UrlParser.Parse(Url).Value,
            Fetcher: static (_, _, _, _, _, _, _) => Task.FromResult<ScriptSource?>(null),
            Http: new StarlingHttpClient(),
            LayoutHost: null,
            LoggerFactory: NullLoggerFactory.Instance)
        {
            CanvasHost = null,
            Clock = LoopClock.Stepped,
            WorkQueued = null,
            WindowState = new WindowState(new WebStorage(), new WebStorage(), new BroadcastChannelHub(), new LockRegistry(), history,
                new Js.Hosting.IndexedDb.IndexedDbStorage(new Js.Hosting.IndexedDb.InMemoryIndexedDbStore()), new SessionClipboard(), navigation),
            DevicePixelRatio = 1,
        });
        return (session, html);
    }
}
