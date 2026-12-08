// SPDX-License-Identifier: Apache-2.0
using System.Text;
using AwesomeAssertions;
using Starling.Spec;

namespace Starling.Engine.Tests;

[TestClass]
public sealed class NavigationTimingTests
{
    private static readonly RenderOptions Options = new(new ViewportSize(400, 300), 16f);

    // After the load event finishes, the page writes its timing into the root
    // element. Each check is "name=value".
    private const string Probe = """
        <script>
        var root = document.documentElement;
        function put(name, value) { root.setAttribute('data-' + name, String(value)); }
        put('now-at-first-script', performance.now());
        window.addEventListener('load', function () {
            put('load-end-during-load', performance.timing.loadEventEnd);
            setTimeout(function () {
                var e = performance.getEntriesByType('navigation')[0], t = performance.timing;
                var legacy = ['navigationStart', 'redirectStart', 'redirectEnd', 'fetchStart', 'domainLookupStart',
                    'domainLookupEnd', 'connectStart', 'connectEnd', 'requestStart', 'responseStart', 'responseEnd',
                    'domLoading', 'domInteractive', 'domContentLoadedEventStart', 'domContentLoadedEventEnd',
                    'domComplete', 'loadEventStart', 'loadEventEnd'].map(function (n) { return t[n]; });
                put('entry', [e instanceof PerformanceNavigationTiming, e.name, e.entryType, e.startTime, e.type,
                    e.redirectCount, e.unloadEventStart, performance.navigation.type,
                    performance.navigation.redirectCount, t.unloadEventStart, t.secureConnectionStart].join('|'));
                put('ordered', [e.domInteractive, e.domContentLoadedEventStart, e.domContentLoadedEventEnd,
                    e.domComplete, e.loadEventStart, e.loadEventEnd].every(function (v, i, a) { return v > 0 && (i == 0 || a[i - 1] <= v); })
                    && e.duration === e.loadEventEnd);
                put('legacy', legacy.join(','));
                put('time-origin', performance.timeOrigin);
            }, 0);
        });
        </script>
        """;

    [SpecFact]
    [Spec("navigation-timing", "https://w3c.github.io/navigation-timing/#processing-model", "4 Process")]
    public async Task Redirected_navigation_reports_measured_fetch_and_document_milestones_in_order()
    {
        var html = Encoding.UTF8.GetBytes("<!doctype html><html><head>" + Probe + "</head><body>x</body></html>");
        using var server = await StubHttpServer.StartAsync(request =>
        {
            if (request.StartsWith("GET /start ", StringComparison.Ordinal))
            {
                return Encoding.ASCII.GetBytes("HTTP/1.1 302 Found\r\nLocation: /page\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            }

            // Hold the response so its start is measurably after the request.
            Thread.Sleep(40);
            return [.. Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n"), .. html];
        });

        var url = $"http://localhost:{server.Port}/page";
        var engine = new StarlingEngine();
        var result = await engine.LayoutPageAsync($"http://localhost:{server.Port}/start", Options, CancellationToken.None);

        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
        using var page = result.Value;
        var root = page.Document.DocumentElement!;
        root.GetAttribute("data-entry").Should().Be($"true|{url}|navigation|0|navigate|1|0|0|1|0|0");
        root.GetAttribute("data-ordered").Should().Be("true");
        root.GetAttribute("data-load-end-during-load").Should().Be("0");

        var legacy = root.GetAttribute("data-legacy")!.Split(',').Select(long.Parse).ToArray();
        legacy.Should().BeInAscendingOrder();
        legacy.Should().NotContain(0);
        var timeOrigin = double.Parse(root.GetAttribute("data-time-origin")!, System.Globalization.CultureInfo.InvariantCulture);
        legacy[0].Should().Be((long)Math.Floor(timeOrigin));
        // requestStart to responseStart spans the server's hold.
        (legacy[9] - legacy[8]).Should().BeGreaterThanOrEqualTo(35);
        // The first script runs after the response ended.
        var nowAtFirstScript = double.Parse(root.GetAttribute("data-now-at-first-script")!, System.Globalization.CultureInfo.InvariantCulture);
        (timeOrigin + nowAtFirstScript).Should().BeGreaterThanOrEqualTo(legacy[10]);
    }

    [SpecFact]
    [Spec("navigation-timing", "https://w3c.github.io/navigation-timing/#dom-performancenavigationtiming-redirectcount", "redirectCount")]
    public async Task Navigation_without_redirects_reports_zero_redirect_times()
    {
        var html = Encoding.UTF8.GetBytes("<!doctype html><html><head>" + Probe + "</head><body>x</body></html>");
        using var server = await StubHttpServer.StartAsync(_ =>
            [.. Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n"), .. html]);

        var engine = new StarlingEngine();
        var result = await engine.LayoutPageAsync($"http://localhost:{server.Port}/page", Options, CancellationToken.None);

        result.IsOk.Should().BeTrue(result.IsErr ? result.Error.Message : "");
        using var page = result.Value;
        var root = page.Document.DocumentElement!;
        root.GetAttribute("data-entry")!.Split('|')[5].Should().Be("0");
        var legacy = root.GetAttribute("data-legacy")!.Split(',').Select(long.Parse).ToArray();
        legacy[1].Should().Be(0, "redirectStart");
        legacy[2].Should().Be(0, "redirectEnd");
        legacy.Where((_, i) => i is not (1 or 2)).Should().BeInAscendingOrder();
    }

    [SpecFact]
    [Spec("navigation-timing", "https://w3c.github.io/navigation-timing/#dom-performancenavigationtiming-type", "type")]
    public async Task Navigation_timing_type_agrees_with_the_navigation_activation()
    {
        var html = Encoding.UTF8.GetBytes("""
            <!doctype html><p id=out></p><script>
            var out = document.getElementById('out');
            out.textContent = [performance.navigation.type, navigation.activation.navigationType].join(' ');
            window.addEventListener('load', function () {
                setTimeout(function () { out.textContent += ' ' + performance.getEntriesByType('navigation')[0].type; }, 0);
            });
            </script>
            """);
        using var server = await StubHttpServer.StartAsync(_ =>
            [.. Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n"), .. html]);
        await using var session = new PageSession();
        async Task<string> Out() => (await session.QueryAsync("#out")).Single().Text;

        (await session.NavigateLoadedAsync($"http://localhost:{server.Port}/one")).IsOk.Should().BeTrue();
        var navigated = await Out();
        (await session.ReloadLoadedAsync()).IsOk.Should().BeTrue();
        var reloaded = await Out();
        (await session.NavigateLoadedAsync($"http://localhost:{server.Port}/two")).IsOk.Should().BeTrue();
        (await session.BackLoadedAsync()).IsOk.Should().BeTrue();
        var traversed = await Out();

        new[] { navigated, reloaded, traversed }.Should().Equal("0 push navigate", "1 reload reload", "2 traverse back_forward");
    }
}
