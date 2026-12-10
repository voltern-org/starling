// SPDX-License-Identifier: Apache-2.0
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Bindings.Backend;
using Starling.Common.Image;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Paint.Canvas;
using Starling.Paint.Svg;
using Starling.Url;

namespace Starling.Bindings.Tests;

/// <summary>
/// A page script session with no network. Scripts append to a log with
/// <c>log(value)</c>; <see cref="Log"/> reads it back. Every console error line
/// lands in <see cref="Errors"/>.
/// </summary>
internal sealed class SessionPage : IDisposable
{
    public const string Url = "https://example.test/app/index.html";

    private readonly StarlingHttpClient _http = new();
    private readonly Element _html;

    public SessionPage()
        : this(WindowState.Create(Url), static _ => new CanvasImageState.Pending())
    {
    }

    /// <summary>A page whose scripts stop when <paramref name="abortToken"/> is canceled.</summary>
    public SessionPage(CancellationToken abortToken)
        : this(WindowState.Create(Url), static _ => new CanvasImageState.Pending(), abortToken)
    {
    }

    /// <summary>A page whose window shares <paramref name="windowState"/>, and so its storage, with other pages.</summary>
    public SessionPage(WindowState windowState)
        : this(windowState, static _ => new CanvasImageState.Pending())
    {
    }

    /// <summary>A page whose canvases draw the images <paramref name="resolveImage"/> finds.</summary>
    /// <param name="resolveImage">Finds the decoded image of an <c>&lt;img&gt;</c>.</param>
    public SessionPage(Func<Element, CanvasImageState> resolveImage)
        : this(WindowState.Create(Url), resolveImage)
    {
    }

    /// <summary>A page whose canvases charge <paramref name="pixels"/>.</summary>
    public SessionPage(PixelBudget pixels, Func<Element, CanvasImageState>? resolveImage = null)
        : this(WindowState.Create(Url), resolveImage ?? (static _ => new CanvasImageState.Pending()), pixels: pixels)
    {
    }

    private const long DefaultPixelBytes = 512L * 1024 * 1024;

    private SessionPage(WindowState windowState, Func<Element, CanvasImageState> resolveImage, CancellationToken abortToken = default, PixelBudget? pixels = null)
    {
        var document = new Document();
        Document = document;
        _html = document.CreateElement("html");
        document.AppendChild(_html);
        _html.AppendChild(document.CreateElement("head"));
        _html.AppendChild(document.CreateElement("body"));

        Session = new StarlingScriptEngineFactory(Starling.Js.Parse.ParsedSourceCache.Shared).CreateSession(new ScriptSessionOptions(
            Document: document,
            BaseUrl: UrlParser.Parse(Url).Value,
            Fetcher: static (_, _, _, _, _, _, _) => Task.FromResult<ScriptSource?>(null),
            Http: _http,
            LayoutHost: null,
            LoggerFactory: NullLoggerFactory.Instance)
        {
            WindowState = windowState,
            DevicePixelRatio = 1,
            AbortToken = abortToken,
            Clock = LoopClock.Stepped,
            WorkQueued = null,
            CanvasHost = new CanvasHost(new ImageSharpCanvasRasterizer(webFonts: null), resolveImage, new PixelScope(pixels ?? new PixelBudget(DefaultPixelBytes)))
            {
                DecodeImage = static bytes =>
                {
                    try
                    {
                        return SvgImageDecoder.Decode(bytes.Span);
                    }
                    catch (SvgDecodeException)
                    {
                        return null;
                    }
                },
            },
        });
        Session.ConsoleSink = (level, message) =>
        {
            if (level == ConsoleLevel.Error)
            {
                Errors.Add(message);
            }
        };
        Session.RunClassicScript("""
            globalThis.log = function (value) {
                var root = document.documentElement, previous = root.getAttribute('data-log');
                root.setAttribute('data-log', previous === null ? String(value) : previous + ';' + value);
            };
            """, "<setup>");
    }

    public IScriptSession Session { get; }

    public Document Document { get; }

    public List<string> Errors { get; } = [];

    /// <summary>Every value passed to <c>log()</c>, in order.</summary>
    public string[] Log => _html.GetAttribute("data-log")?.Split(';') ?? [];

    public void Run(string source) => Session.RunClassicScript(source, "https://example.test/app/test.js");

    /// <summary>Pumps, waiting on real time while the session is idle, until
    /// the log has <paramref name="count"/> entries. Network results arrive
    /// from the thread pool.</summary>
    public async Task PumpUntilLogged(int count, int timeoutMs = 10_000)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (Log.Length < count)
        {
            if (clock.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException($"Log: {string.Join(" | ", Log)}. Errors: {string.Join(" | ", Errors)}");
            }

            if (!Session.PumpOnce())
            {
                await Task.Delay(5);
            }
        }
    }

    /// <summary>Pump until the session reports idle.</summary>
    public void PumpUntilIdle()
    {
        for (var i = 0; i < 10_000; i++)
        {
            if (!Session.PumpOnce())
            {
                return;
            }
        }

        throw new InvalidOperationException("The session did not become idle.");
    }

    public void Dispose()
    {
        Session.Dispose();
        _http.Dispose();
    }
}
