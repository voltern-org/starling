// SPDX-License-Identifier: Apache-2.0
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Starling.Common;
using Starling.Common.Image;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Dom;
using Starling.Engine.Accessibility;
using Starling.Html;
using Starling.Net;
using Starling.Net.Http.Cookies;
using Starling.Paint;

namespace Starling.Engine;

/// <summary>Owns one live page. Operations are serialized and need no UI dispatcher.</summary>
/// <remarks>
/// Navigation commits after load settles. Failed or cancelled loads keep the old page.
/// Call AdvanceAsync to drive timers and animation frames. No background frame loop runs.
/// Returned state, query results, logs and pixels are snapshots owned by the caller.
/// </remarks>
public sealed partial class PageSession : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly PageSessionDiagnostics _diagnostics;
    private readonly StarlingEngine _engine;
    private readonly Painter _painter;
    private readonly StarlingHttpClient _http;
    private Js.Hosting.SessionHistory _history = new();
    private readonly Stopwatch _clock = new();
    private RenderOptions _options;
    private LaidOutPage? _page;
    private bool _disposed;
    private long _frameTimeMs;

    public PageSession(RenderOptions? options = null, ILoggerFactory? loggerFactory = null)
    {
        _options = options ?? new RenderOptions(new ViewportSize(800, 600), 16);
        ValidateViewport(_options.Viewport);
        _diagnostics = new PageSessionDiagnostics(loggerFactory);
        var cookies = new CookieJar();
        StarlingHttpClient NewClient() => new(new StarlingHttpClientOptions
        {
            CookieJar = cookies,
            LoggerFactory = _diagnostics,
        });
        _http = NewClient();
        _painter = new Painter(loggerFactory: _diagnostics);
        _engine = new StarlingEngine(_diagnostics, _painter, NewClient);
    }

    public Task<Result<PageState, RenderError>> NavigateAsync(string url, CancellationToken ct = default)
        => RunAsync(() => NavigateToAsync(url, ct), ct);

    public Task<Result<PageState, RenderError>> BackAsync(CancellationToken ct = default)
        => RunAsync(() => TraverseAsync(-1, ct), ct);

    public Task<Result<PageState, RenderError>> ForwardAsync(CancellationToken ct = default)
        => RunAsync(() => TraverseAsync(1, ct), ct);

    public Task<Result<PageState, RenderError>> ReloadAsync(CancellationToken ct = default)
        => RunAsync(() => LoadAsync(_history.Fork(), ct), ct);

    public Task<PageState> GetStateAsync(CancellationToken ct = default)
        => ReadAsync(State, ct);

    public Task<PageState> ResizeAsync(ViewportSize viewport, CancellationToken ct = default)
        => ReadAsync(() =>
        {
            ValidateViewport(viewport);
            RequirePage();
            _options = _options with { Viewport = viewport };
            Relayout();
            RequirePage().Scripting?.Resize(viewport.Width, viewport.Height);
            Relayout();
            return State();
        }, ct);

    public Task<PageState> AdvanceAsync(long? elapsedMs = null, CancellationToken ct = default)
        => ReadAsync(() =>
        {
            var time = elapsedMs ?? Math.Max(_frameTimeMs, _clock.ElapsedMilliseconds);
            if (time < _frameTimeMs)
            {
                throw new ArgumentOutOfRangeException(nameof(elapsedMs), "The frame clock cannot move backwards.");
            }
            _frameTimeMs = time;
            var page = RequirePage();
            page.Scripting?.PumpFrame(_frameTimeMs);
            var scroll = page.ScrollState.Root;
            page.Scripting?.UpdateIntersectionObservations(scroll.OffsetX, scroll.OffsetY,
                page.Viewport.Width, page.Viewport.Height);
            Relayout();
            return State();
        }, ct);

    public Task<RenderedBitmap> RenderAsync(CancellationToken ct = default)
        => ReadAsync(() =>
        {
            var page = RequirePage();
            var scroll = page.ScrollState.Root;
            return _painter.PaintCpuViewport(page.Root,
                new Starling.Layout.Rect(scroll.OffsetX, scroll.OffsetY, page.Viewport.Width, page.Viewport.Height),
                page.Images, page.WebFonts, page.ScrollState);
        }, ct);

    public Task<IReadOnlyList<PageElement>> QueryAsync(string selector, CancellationToken ct = default)
        => ReadAsync<IReadOnlyList<PageElement>>(() => Query(selector).Select(el => new PageElement(
            el.LocalName, el.Id, el.TextContent, HtmlSerializer.SerializeNode(el),
            HtmlFormControls.IsFormControl(el) ? HtmlFormControls.Value(el) : null)).ToArray(), ct);

    public Task<string> GetComputedStyleAsync(string selector, PropertyId property, CancellationToken ct = default)
        => ReadAsync(() => Starling.Css.Cascade.ComputedStyle.ToCssText(
            RequirePage().Style.Compute(First(selector)).Get(property)), ct);

    public Task<AccessibilityNode> GetAccessibilityTreeAsync(CancellationToken ct = default)
        => ReadAsync(() => AccessibilityTreeBuilder.Build(RequirePage().Root, RequirePage().Document), ct);

    public Task<IReadOnlyList<PageConsoleEntry>> GetConsoleAsync(CancellationToken ct = default)
        => ReadAsync(_diagnostics.ConsoleSnapshot, ct);

    public Task<IReadOnlyList<PageNetworkEntry>> GetNetworkAsync(CancellationToken ct = default)
        => ReadAsync(_diagnostics.NetworkSnapshot, ct);

    private Task<Result<PageState, RenderError>> TraverseAsync(int delta, CancellationToken ct)
    {
        if (delta < 0 ? !_history.CanGoBack : !_history.CanGoForward)
        {
            return Task.FromResult(Result<PageState, RenderError>.Err(new RenderError("No history entry in that direction.")));
        }
        if (RequirePage().Scripting?.TryTraverseHistory(delta) ?? _history.TryTraverseSameDocument(delta))
        {
            Relayout();
            return Task.FromResult(Result<PageState, RenderError>.Ok(State()));
        }
        var pending = _history.Fork();
        _ = delta < 0 ? pending.Back() : pending.Forward();
        return LoadAsync(pending, ct);
    }

    private Task<Result<PageState, RenderError>> NavigateToAsync(string url, CancellationToken ct)
    {
        var pending = _history.Fork();
        pending.Navigate(url);
        return LoadAsync(pending, ct);
    }

    private async Task<Result<PageState, RenderError>> LoadAsync(Js.Hosting.SessionHistory pending, CancellationToken ct)
    {
        var url = pending.Reload();
        LaidOutPage? firstPaint = null;
        LaidOutPage? loaded = null;
        using var navigation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            // Supplying a callback keeps the script realm alive. Do not publish
            // this intermediate page while the engine still mutates it.
            var result = await _engine.LayoutPageAsync(url, _options with { HistoryForDocument = _ => pending }, navigation.Token, _http,
                page => firstPaint = page).ConfigureAwait(false);
            if (result.IsErr)
            {
                return Result<PageState, RenderError>.Err(result.Error);
            }
            loaded = result.Value;
            ct.ThrowIfCancellationRequested();
            var old = _page;
            _page = loaded;
            loaded = null;
            _history = pending;
            _clock.Restart();
            _frameTimeMs = 0;
            _pointerTarget = null;
            _engine.PrepareAnimationFrame(_page, 0);
            AdoptScriptLayout();
            old?.Dispose();
            return Result<PageState, RenderError>.Ok(State());
        }
        catch (IOException ex)
        {
            return Result<PageState, RenderError>.Err(new RenderError(ex.Message));
        }
        finally
        {
            if (!ReferenceEquals(firstPaint, _page))
            {
                firstPaint?.Dispose();
            }
            if (!ReferenceEquals(loaded, firstPaint))
            {
                loaded?.Dispose();
            }
        }
    }

    private PageState State()
    {
        var scroll = _page?.ScrollState.Root;
        return new PageState(_history.Current, _page?.Document.DescendantElements().FirstOrDefault(e => e.LocalName == "title")?.TextContent,
            _options.Viewport, scroll?.OffsetX ?? 0, scroll?.OffsetY ?? 0,
            _history.Entries.ToArray(), _history.Index, _history.CanGoBack, _history.CanGoForward);
    }

    private LaidOutPage RequirePage() => _page ?? throw new InvalidOperationException("No page is loaded.");

    private void Relayout()
    {
        var old = RequirePage();
        old.Style.MediaContext = old.Style.MediaContext with
        {
            ViewportWidthPx = _options.Viewport.Width,
            ViewportHeightPx = _options.Viewport.Height,
        };
        old.Style.InteractionContext = new SelectorMatchContext
        {
            HoveredElement = _pointerTarget,
            FocusedElement = old.Document.FocusedElement,
        };
        _engine.PrepareAnimationFrame(old, _frameTimeMs);
        var viewport = new Starling.Layout.Size(_options.Viewport.Width, _options.Viewport.Height);
        var root = BuildLayout(old, viewport);
        _page = old.Relayout(root, old.Style, viewport);
        AdoptScriptLayout();
        old.Dispose();
    }

    private void AdoptScriptLayout()
    {
        var page = RequirePage();
        // Capture this document, not the session's next page: unload handlers
        // may still read geometry after navigation replaces the current page.
        page.Scripting?.LayoutHost?.AdoptLayout(page.Root, page.Style,
            _ => (BuildLayout(page, page.Viewport), page.Style));
    }

    private Starling.Layout.Box.BlockBox BuildLayout(LaidOutPage page, Starling.Layout.Size viewport)
    {
        using var measurer = new ImageSharpTextMeasurer(webFonts: page.WebFonts);
        var layout = new Starling.Layout.LayoutEngine(page.Style, measurer, page.Images, _diagnostics)
        { ScrollState = page.ScrollState };
        return layout.LayoutDocument(page.Document, viewport, _frameTimeMs);
    }

    private IEnumerable<Element> Query(string selector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);
        var list = SelectorParser.ParseSelectorList(selector);
        if (list.Selectors.Count == 0)
        {
            throw new ArgumentException("Invalid selector.", nameof(selector));
        }
        return RequirePage().Document.DescendantElements().Where(el => SelectorMatcher.Matches(list, el));
    }

    private Element First(string selector)
        => Query(selector).FirstOrDefault() ?? throw new InvalidOperationException($"No element matches '{selector}'.");

    private Task<T> ReadAsync<T>(Func<T> work, CancellationToken ct)
        => RunAsync(() => Task.FromResult(work()), ct);

    private async Task<T> RunAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var previous = PageSessionDiagnostics.Current.Value;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            PageSessionDiagnostics.Current.Value = _diagnostics;
            return await work().ConfigureAwait(false);
        }
        finally
        {
            PageSessionDiagnostics.Current.Value = previous;
            _gate.Release();
        }
    }

    private static void ValidateViewport(ViewportSize viewport)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(viewport));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            try
            {
                _page?.Dispose();
            }
            finally
            {
                _page = null;
                _http.Dispose();
                _diagnostics.Dispose();
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}

public sealed record PageState(string? Url, string? Title, ViewportSize Viewport, double ScrollX, double ScrollY,
    IReadOnlyList<string> History, int HistoryIndex, bool CanGoBack, bool CanGoForward);

public sealed record PageElement(string TagName, string Id, string Text, string Html, string? Value);
