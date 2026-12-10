// SPDX-License-Identifier: Apache-2.0
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Bindings.Backend;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Spec;
using Starling.Url;

namespace Starling.Bindings.Tests;

/// <summary>
/// Network responses reach page script as tasks of the window's event loop.
/// Each test lets every response arrive before it pumps the page.
/// </summary>
[TestClass]
public sealed class NetworkTaskSourceTests
{
    private const string QueueFetchTask = "https://fetch.spec.whatwg.org/#queue-a-fetch-task";

    public static IEnumerable<object[]> Requests =>
    [
        ["fetch", "fetch(url).then(function () { done(name); });"],
        ["xhr", "var x = new XMLHttpRequest(); x.open('GET', url); x.onload = function () { done(name); }; x.send();"],
    ];

    [SpecFact]
    [Spec("fetch", QueueFetchTask, "queue a fetch task")]
    [DynamicData(nameof(Requests))]
    public async Task A_timer_queued_before_a_response_runs_before_its_handler(string api, string request)
    {
        _ = api;
        await using var page = await Page.StartAsync(request);
        page.Run("setTimeout(function () { log('timer'); }, 0); start('/a', 'a');");

        await page.WhenResponsesArrived();
        page.Session.PumpFrame(16);

        page.Log.Should().Equal("timer", "a", "a:microtask");
    }

    [SpecFact]
    [Spec("fetch", QueueFetchTask, "queue a fetch task")]
    [DynamicData(nameof(Requests))]
    public async Task Each_response_runs_its_microtasks_before_the_next_response(string api, string request)
    {
        _ = api;
        await using var page = await Page.StartAsync(request);
        page.Run("start('/a', 'a'); start('/b', 'b');");

        await page.WhenResponsesArrived();
        // A cold first task can use the whole 8 ms task budget of a frame, so
        // the second response may run in the next frame.
        page.Session.PumpFrame(16);
        page.Session.PumpFrame(32);

        // The responses may arrive in either order.
        var first = page.Log.FirstOrDefault() == "b" ? "b" : "a";
        var second = first == "a" ? "b" : "a";
        page.Log.Should().Equal(first, first + ":microtask", second, second + ":microtask");
    }

    [TestMethod]
    [DynamicData(nameof(Requests))]
    public async Task A_response_wakes_the_pump_while_another_request_stays_open(string api, string request)
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await LocalServer.Start(ctx =>
            ctx.Request.Url?.AbsolutePath == "/held" ? held.Task : ready.Task);
        using var page = new LoopbackPage(server.BaseUrl + "/");
        try
        {
            page.Run($"fetch('/held'); var done = log, name = '{api}', url = '/ready'; {request}");
            var wake = page.Session.WaitForPumpAsync(Timeout.InfiniteTimeSpan, CancellationToken.None);
            wake.IsCompleted.Should().BeFalse();

            ready.SetResult();
            await wake.WaitAsync(TimeSpan.FromSeconds(5));
            page.Session.PumpFrame(16);

            page.Log.Should().Equal(api);
            page.Session.HasPendingHostAsyncWork.Should().BeTrue();
        }
        finally
        {
            ready.TrySetResult();
            held.SetResult();
        }
    }

    private sealed class Page : IAsyncDisposable
    {
        private readonly LocalServer _server;
        private readonly StarlingHttpClient _http = new();
        private readonly Element _html;

        private Page(LocalServer server, string request)
        {
            _server = server;
            var document = new Document();
            _html = document.CreateElement("html");
            document.AppendChild(_html);
            _html.AppendChild(document.CreateElement("head"));
            _html.AppendChild(document.CreateElement("body"));
            var baseUrl = server.BaseUrl + "/index.html";
            Session = new StarlingScriptEngineFactory(Starling.Js.Parse.ParsedSourceCache.Shared).CreateSession(new ScriptSessionOptions(
                Document: document,
                BaseUrl: UrlParser.Parse(baseUrl).Value,
                Fetcher: static (_, _, _, _, _, _, _) => Task.FromResult<Js.Hosting.ScriptSource?>(null),
                Http: _http,
                LayoutHost: null,
                LoggerFactory: NullLoggerFactory.Instance)
            {
                CanvasHost = null,
                Clock = LoopClock.Stepped,
                WorkQueued = null,
                WindowState = WindowState.Create(baseUrl),
                DevicePixelRatio = 1,
            });
            Session.RunClassicScript($$"""
                globalThis.log = function (value) {
                    var root = document.documentElement, previous = root.getAttribute('data-log');
                    root.setAttribute('data-log', previous === null ? String(value) : previous + ';' + value);
                };
                globalThis.done = function (name) {
                    log(name);
                    Promise.resolve().then(function () { log(name + ':microtask'); });
                };
                globalThis.start = function (url, name) { {{request}} };
                """, "<setup>");
        }

        public IScriptSession Session { get; }

        public string[] Log => _html.GetAttribute("data-log")?.Split(';') ?? [];

        public static async Task<Page> StartAsync(string request)
        {
            var server = await LocalServer.Start(ctx =>
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/plain";
                ctx.Response.OutputStream.Write("ok"u8);
            });
            return new Page(server, request);
        }

        public void Run(string source) => Session.RunClassicScript(source, "test.js");

        /// <summary>Completes once no response is still on the network.</summary>
        public async Task WhenResponsesArrived()
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (Session.HasPendingHostAsyncWork)
            {
                DateTime.UtcNow.Should().BeBefore(deadline);
                await Task.Delay(5);
            }
        }

        public async ValueTask DisposeAsync()
        {
            Session.Dispose();
            _http.Dispose();
            await _server.DisposeAsync();
        }
    }
}
