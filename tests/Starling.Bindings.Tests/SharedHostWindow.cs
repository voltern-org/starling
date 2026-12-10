// SPDX-License-Identifier: Apache-2.0
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Bindings.Backend;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Url;

namespace Starling.Bindings.Tests;

/// <summary>A script session whose window shares the channel hub, lock
/// registry, local storage and Indexed Database storage of one host with other windows. <c>log(value)</c> appends to <see cref="Log"/>.</summary>
internal sealed class SharedHostWindow : IDisposable
{
    private const string Logger = """
        globalThis.log = function (value) {
            var root = document.documentElement, previous = root.getAttribute('data-log');
            root.setAttribute('data-log', previous === null ? String(value) : previous + ';' + value);
        };
        """;

    private readonly Element _html;
    private readonly StarlingHttpClient _http = new();

    public SharedHostWindow(string url, BroadcastChannelHub hub, LockRegistry locks, WebStorage localStorage, Js.Hosting.IndexedDb.IndexedDbStorage indexedDb)
    {
        var document = new Document();
        _html = document.CreateElement("html");
        document.AppendChild(_html);
        _html.AppendChild(document.CreateElement("body"));
        var history = new SessionHistory(SessionHistory.DefaultMaxEntries);
        history.Navigate(url, new DocumentRequest.Host());
        Session = new StarlingScriptEngineFactory(Starling.Js.Parse.ParsedSourceCache.Shared).CreateSession(new ScriptSessionOptions(
            Document: document,
            BaseUrl: UrlParser.Parse(url).Value,
            Fetcher: static (_, _, _, _, _, _, _) => Task.FromResult<ScriptSource?>(null),
            Http: _http,
            LayoutHost: null,
            LoggerFactory: NullLoggerFactory.Instance)
        {
            CanvasHost = null,
            Clock = LoopClock.Stepped,
            WorkQueued = null,
            WindowState = new WindowState(localStorage, new WebStorage(), hub, locks, history, indexedDb, new SessionClipboard(),
                NavigationTiming.StartNow(NavigationTimingType.Navigate)),
            DevicePixelRatio = 1,
        });
        Session.RunClassicScript(Logger, "setup.js");
    }

    public IScriptSession Session { get; }

    public bool Disposed { get; private set; }

    public string[] Log => _html.GetAttribute("data-log")?.Split(';') ?? [];

    public void Run(string source) => Session.RunClassicScript(source, "test.js");

    /// <summary>Runs the windows' task queues until all are idle, at most 100 rounds.</summary>
    public static void Pump(params SharedHostWindow[] windows)
    {
        for (var i = 0; i < 100; i++)
        {
            var busy = false;
            foreach (var window in windows)
            {
                busy |= !window.Disposed && window.Session.PumpOnce();
            }

            if (!busy)
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        if (Disposed)
        {
            return;
        }

        Disposed = true;
        Session.Dispose();
        _http.Dispose();
    }
}
