using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Common;
using Starling.Common.Diagnostics;
using Starling.Common.Encoding;
using Starling.Bindings;
using Starling.Bindings.Backend;
using Starling.Css;
using Starling.Css.FontLoading;
using Starling.Css.Parser;
using Starling.Css.Cssom;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Hosting.Caches;
using Starling.Js.Hosting.IndexedDb;
using Starling.Js.Hosting.Workers;
using Starling.Js.Parse;
using Starling.Net;
using Starling.Net.Csp;
using Starling.Paint;
using Starling.Url;
using LayoutSize = Starling.Layout.Size;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Engine;

/// <summary>
/// Engine façade. Loads a URL, parses HTML, runs scripts and the
/// style/layout/paint pipeline, and returns a rendered page or bitmap.
/// </summary>
/// <remarks>
/// <see cref="BrowserSession"/> layers navigation history, cookies, and
/// interactive page reuse on top of this engine.
/// </remarks>
public sealed partial class StarlingEngine
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly PageLayout _layout;
    private readonly Func<StarlingHttpClient> _httpFactory;
    private readonly StarlingHttpClientOptions? _pageHttpOptions;
    private readonly WebStorage _localStorage = new();
    private readonly WebStorage _sessionStorage = new();
    private readonly BroadcastChannelHub _broadcastChannels = new();
    private readonly LockRegistry _locks = new();
    private readonly IndexedDbStorage _indexedDb = new(new InMemoryIndexedDbStore());
    private readonly CacheStorageShed _caches = new(CacheStorageShed.DefaultQuotaBytes);
    private readonly CacheStoragePersistence _cachePersistence = new CacheStoragePersistence.InMemory();
    private readonly SessionClipboard _clipboard = new();
    private readonly ServiceWorkerRegistry _serviceWorkers = new();
    private readonly ServiceWorkerPersistence _serviceWorkerPersistence = new ServiceWorkerPersistence.InMemory();

    // Shared across navigations. A cancelled load must not cancel another page's initialization.
    private static readonly Lazy<Task> s_styles = new(() => Task.Run(static () =>
    {
        Css.Cascade.StyleEngine.PrepareUserAgentStyleSheet(NullLoggerFactory.Instance);
        _ = Css.Properties.PropertyRegistry.All;
    }));

    private static readonly Lazy<Task> s_defaultText = new(() => Task.Run(static () =>
        RenderServices.PrepareDefaultText(RenderOptions.DefaultFontSize)));

    internal SessionClipboard Clipboard => _clipboard;

    // Stops service workers that no open window uses, so none outlives the session that owns the engine.
    internal void StopUnclaimedServiceWorkers() => Bindings.ServiceWorkerHosting.StopUnclaimed(_serviceWorkers);

    /// <summary>Where the engine keeps its service worker registrations: in memory, the default,
    /// or in a directory that a later engine reopens. A reopened worker serves its scope's
    /// navigations before any page of the engine is open. Set <see cref="CachePersistence"/>
    /// too, so the worker's caches survive with it.</summary>
    public ServiceWorkerPersistence ServiceWorkerPersistence
    {
        get => _serviceWorkerPersistence;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            _serviceWorkerPersistence = value;
            _serviceWorkers = value is ServiceWorkerPersistence.Directory directory
                ? ServiceWorkerRegistry.InDirectory(directory.Path)
                : new ServiceWorkerRegistry();
            Bindings.ServiceWorkerHosting.UseHost(_serviceWorkers, _httpFactory, () => _caches, _indexedDb, TimeProvider.System, _broadcastChannels);
        }
    }

    /// <summary>Where the engine keeps the Cache API storage of its pages: in memory, the
    /// default, or in a directory that a later engine reopens. Other stores stay in memory.</summary>
    public CacheStoragePersistence CachePersistence
    {
        get => _cachePersistence;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            _cachePersistence = value;
            _caches = CacheStorageShed.For(CacheStorageShed.DefaultQuotaBytes, value);
        }
    }

    // Every script session and prepared script of this engine parses through its one cache.
    private readonly StarlingScriptEngineFactory _scripting;

    // A file document has no fetch timing: its page clock starts at zero when the
    // session opens, so local pages run on a deterministic timeline.
    private WindowState OpenDocument(RenderOptions options, string documentUrl, long navigationStart, FetchedDocument fetched,
        DocumentStop? stop = null)
    {
        var history = options.HistoryForDocument?.Invoke(documentUrl) ?? new SessionHistory(SessionHistory.DefaultMaxEntries);
        if (history.Current is null)
        {
            history.Navigate(documentUrl, fetched.Request);
        }
        else if (history.Current != documentUrl)
        {
            // Do not expose the previous response's state after a redirect.
            history.Redirect(documentUrl, fetched.Request);
        }
        var state = new WindowState(_localStorage, options.HistoryForDocument is null ? new WebStorage() : _sessionStorage, _broadcastChannels,
            _locks, history, _indexedDb, _caches, _clipboard, new NavigationTiming(navigationStart, TimingType(history.Activation)) { Fetch = fetched.Timing },
            _serviceWorkers)
        {
            ClientId = fetched.ClientId,
            RequestNavigation = options.NavigationRequested,
            RequestTab = options.OpenTab is { } open ? (name, load, background) =>
            {
                if (PageNavigations.RefusedUrl(load.Url, load.Initiator.Creator.Url.ToString()) is null)
                {
                    open(new TabNavigation(name, load, background));
                }
            }
            : null,
            StopLoading = stop is null ? null : stop.StopFromPage,
            Keepalive = options.Keepalive?.NewGroup(),
            Creator = fetched.Creator,
            FrameSite = options.FrameSite,
            MediaCapture = options.MediaCapture,
            WebAuthn = options.WebAuthn,
            CrossOriginIsolation = fetched.OpenerPolicy is { } openerPolicy
                ? history.EnterTopLevelDocument(openerPolicy, global::Starling.Url.Origin.Of(fetched.FinalUrl))
                : history.CrossOriginIsolation,
        };
        history.EnterDocument(state.Origin, state.ClientId);
        return state;
    }

    // CSP §2.2.2 and HTML's Content Security Policy pragma: the response's
    // policies, then each meta policy of the parsed head. The top-level
    // document's local file reads follow the host's choice.
    private FetchClient OpenPolicyContainer(Document doc, StarlingUrl url, WindowState windowState, FetchedDocument fetched, LocalFileAccess localFiles,
        Net.WebRtc.WebRtcNetworkAccess webRtc)
    {
        var csp = new CspList(CspSelfOrigin.Of(windowState.Origin, url), fetched.Policies);
        DocumentCsp.Set(doc, csp);
        DocumentCsp.ApplyParsedMetaPolicies(doc);
        InlineCsp.Enforce(doc);
        var guard = new LocalFileGuard(localFiles.ForTopLevel(url), ReportConsoleError);
        DocumentLocalFiles.Set(doc, guard);
        DocumentWebRtc.Set(doc, webRtc);
        DocumentReferrers.Open(doc, fetched.ReferrerPolicy, fetched.Referrer);
        DocumentEmbedderPolicies.Open(doc, fetched.EmbedderPolicy);
        if (fetched.RequestsOriginAgentCluster)
        {
            DocumentOriginAgentClusters.Request(doc);
        }

        DocumentPermissionsPolicies.Open(doc, container: null, windowState.Origin, fetched.PermissionsPolicy);
        doc.BaseUrlCheck = DocumentDirectives.AllowsBase;
        doc.SetUrl(url, aboutBaseUrl: fetched.Creator?.BaseUrl);
        return new FetchClient(url, windowState.Origin, csp, guard, DocumentReferrers.LivePolicyOf(doc))
        {
            EmbedderPolicy = fetched.EmbedderPolicy,
            Timing = Bindings.PerformanceBinding.ResourceTimingsFor(doc, "css"),
            Preloads = Net.Fetch.ResourcePreloads.ForDocument(doc),
            ServiceWorker = Bindings.ServiceWorkerFetch.ForDocument(doc),
        };
    }

    // Logs to the page console from any thread, as console.error does.
    private void ReportConsoleError(string message) =>
        _jsConsoleLog.Log(LogLevel.Error, "[{Level}] {Message}", ConsoleLevel.Error, message);

    // Navigation Timing "navigation type": the Navigation API type of the activation, in the older vocabulary.
    private static NavigationTimingType TimingType(SessionActivation? activation) => activation?.NavigationType switch
    {
        Js.Hosting.NavigationType.Reload => NavigationTimingType.Reload,
        Js.Hosting.NavigationType.Traverse => NavigationTimingType.BackForward,
        _ => NavigationTimingType.Navigate,
    };

    // Per-box-tree marker: declarative @keyframes animations are primed
    // (registered from each element's static animation-* cascade) exactly once
    // per laid-out box tree, so the animation loop can see them without
    // running a full RenderWithStyle cascade. Keyed on the box-tree root (rebuilt
    // every layout) so a relayout re-primes against the fresh cascade — picking
    // up any animation-* changes — while frame-to-frame ticks on the same tree
    // skip the walk. The AnimationEngine itself persists per document (see
    // AnimationTimeline.For), so playback survives the re-prime via
    // OnAnimationsCascaded's match-by-name.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Starling.Layout.Box.Box, object> _primedTrees = new();

    // Dedicated logger for JS console output — DevTools and the MCP query tool
    // filter on the exact category "Starling.engine.js".
    private readonly ILogger _jsConsoleLog;

    static StarlingEngine()
    {
        // Register the .NET base class library CodePages provider once so WHATWG legacy
        // single-byte (windows-1250…1258, ISO-8859-2…16, KOI8-*, mac*)
        // and CJK (Shift_JIS, GBK, gb18030, Big5, EUC-KR, …) labels
        // resolve. The provider ships with .NET but is not registered by default.
        System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>Creates an engine.</summary>
    /// <param name="loggerFactory">Receives engine and page console logs.</param>
    /// <param name="painter">Lays out and paints pages.</param>
    /// <param name="httpFactory">Creates the HTTP clients that pages fetch with.</param>
    public StarlingEngine(ILoggerFactory? loggerFactory = null, Painter? painter = null,
        Func<StarlingHttpClient>? httpFactory = null)
        : this(loggerFactory, painter ?? new PageLayout(null, loggerFactory, null), httpFactory)
    {
    }

    private StarlingEngine(ILoggerFactory? loggerFactory, PageLayout layout, Func<StarlingHttpClient>? httpFactory)
    {
        _scripting = new StarlingScriptEngineFactory(ParsedSourceCache.Shared);
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _log = _loggerFactory.CreateLogger<StarlingEngine>();
        _jsConsoleLog = _loggerFactory.CreateLogger("Starling.engine.js");
        _layout = layout;
        if (httpFactory is not null)
        {
            _httpFactory = httpFactory;
        }
        else
        {
            _pageHttpOptions = new StarlingHttpClientOptions
            {
                CookieJar = new Starling.Net.Http.Cookies.CookieJar(),
                BlobUrls = new BlobUrlStore(),
                LoggerFactory = _loggerFactory,
            };
            _httpFactory = () => new StarlingHttpClient(_pageHttpOptions);
        }

        Bindings.ServiceWorkerHosting.UseHost(_serviceWorkers, _httpFactory, () => _caches, _indexedDb, TimeProvider.System, _broadcastChannels);
    }

    internal StarlingEngine(ILoggerFactory loggerFactory, PageLayout layout, StarlingHttpClientOptions pageHttpOptions)
        : this(loggerFactory, layout, () => new StarlingHttpClient(pageHttpOptions))
    {
        _pageHttpOptions = pageHttpOptions;
    }

    /// <summary>
    /// Render <paramref name="url"/> into a PNG written to <paramref name="outputPath"/>.
    /// Returns <c>true</c> on success.
    /// </summary>
    /// <remarks>
    /// Supports <c>file://</c>, <c>http://</c>, and <c>https://</c> URLs. The
    /// returned <see cref="RenderOutcome.DisplayText"/> is a diagnostic text
    /// summary; the PNG is produced from the full parsed document.
    /// </remarks>
    public async Task<Result<RenderOutcome, RenderError>> RenderAsync(
        string url, RenderOptions options, string outputPath, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(outputPath);

        StarlingTelemetry.Counter("engine.page_load", 1);
        using var _ = StarlingTelemetry.Span("engine", $"render {url} -> {outputPath}");
        Activity.Current?.SetTag("http.url", url);
        Activity.Current?.SetTag("viewport.w", options.Viewport.Width);
        Activity.Current?.SetTag("viewport.h", options.Viewport.Height);
        Activity.Current?.SetTag("font_size", options.FontSize);
        Activity.Current?.SetTag("output.path", outputPath);
        var roz = new RozRuntime(options.Roz, _loggerFactory);

        var parsed = UrlParser.Parse(url);
        if (parsed.IsErr)
        {
            return Fail($"URL parse failed: {parsed.Error}");
        }

        var u = parsed.Value;
        // One HTTP client (one connection pool) for the whole page load: the
        // document fetch and every resource fetch (css/js/fonts/images) share
        // it, so same-origin requests reuse a keep-alive transport instead of
        // re-doing DNS+TCP+TLS per request. Cheap to construct (no socket until
        // first use), so it is created even for file:// renders.
        using var http = _httpFactory();
        var navigationStart = Stopwatch.GetTimestamp();
        FetchedDocument fetched;
        try
        {
            Result<NavigationResponse, RenderError> loaded;
            using (StarlingTelemetry.Span("engine", "fetch_html"))
            {
                loaded = await FetchTopLevelDocumentAsync(u, new DocumentRequest.Host(), userActivation: true, options, http, ct).ConfigureAwait(false);
            }

            if (loaded.IsErr)
            {
                return Fail(loaded.Error.Message);
            }

            if (loaded.Value is not NavigationResponse.Document { Fetched: var document })
            {
                return Fail(NoDocumentMessage(u, loaded.Value));
            }

            fetched = document;
        }
        catch (IOException ex)
        {
            return Fail(ex.Message);
        }

        // Resolve relative URLs against the post-redirect URL: `https://google.com`
        // redirects to `https://www.google.com/`, where its `/images/...` resolve.
        u = fetched.FinalUrl;

        await using var input = fetched.Input;
        var windowState = OpenDocument(options, u.ToString(), navigationStart, fetched);
        var doc = fetched.Dom;

        var client = OpenPolicyContainer(doc, u, windowState, fetched, options.LocalFiles, options.WebRtc);
        if (roz.Checkpoint(RenderStage.ParsedHtml) is { } parseErr)
        {
            return FailLimit(parseErr);
        }

        if (roz.CheckDomBudget(doc, RenderStage.ParsedHtml) is { } parseDomErr)
        {
            return FailLimit(parseDomErr);
        }

        // RenderAsync rasters the page at one device pixel per CSS pixel.
        var pagePixels = new Starling.Common.Image.PixelBudget(ImageLoadLimits.Default.MaxDecodedBytes);
        using var images = new ImageFetcher(_loggerFactory, http, client, ImageLoadLimits.Default, CreateLiveFrames(options, rasterScale: 1, http, depth: 0, pagePixels), pagePixels);
        if (fetched.Resource is { } resource)
        {
            images.UseDocumentResponse(u, resource);
        }
        using var stylesheets = new StylesheetFetcher(_loggerFactory, http, client, doc);
        using var scripts = new ScriptFetcher(_loggerFactory, http, client, _scripting.ForWindow(windowState), ct)
        {
            InitialFontSize = options.FontSize,
        };

        using var webFonts = new FontFaceRegistry();
        webFonts.Track(doc.Fonts);
        doc.Fonts.Media = options.MediaFor();
        LinkResourceLoader.StartHeaderPreloads(scripts, doc.Fonts.Media, ct);
        using var fontFaceFetcher = new FontFaceFetcher(_loggerFactory, http, client);

        // Start the stylesheet request first. Fonts are discovered once it arrives.
        var sheetsFetch = stylesheets.FetchAllAsync(doc, ct, scripts);
        var scriptsFetch = scripts.FetchBlockingAsync(doc, ct);

        async Task FetchSheetsThenFontsAsync()
        {
            await sheetsFetch.ConfigureAwait(false);
            using (StarlingTelemetry.Span("engine", "fetch_fonts"))
            {
                var fontOutcomes = await fontFaceFetcher
                    .FetchAllAsync(EnumerateAuthorSheets(doc, stylesheets), doc.Fonts.Media, webFonts, FontUsesOf(doc, stylesheets, options), firstPaint: false, ct)
                    .ConfigureAwait(false);
                FontFaceFetcher.RecordOutcomes(doc, fontOutcomes);
            }
        }

        using (StarlingTelemetry.Span("engine", "fetch_resources"))
        {
            await Task.WhenAll(
                FetchSheetsThenFontsAsync(),
                images.FetchAllAsync(doc, options.Viewport.Width, options.FontSize, options.DeviceScaleFactor, ct)
            ).ConfigureAwait(false);
        }
        if (roz.Checkpoint(RenderStage.FetchedResources) is { } fetchErr)
        {
            return FailLimit(fetchErr);
        }

        // Run page JavaScript. Mutations to the DOM (text content, new
        // elements, <img src=…> writes) land on `doc` and feed into the
        // layout/paint pass below. Best-effort: a script that throws is
        // logged via the realm's console sink and the remaining scripts
        // still run.
        //
        // The host built for JS holds the box tree it last laid out. When a
        // script reads geometry (so a layout was materialized) and nothing
        // layout-affecting changes afterwards, the engine reuses that exact box
        // tree for the final paint instead of running a second full cascade +
        // layout (Win B). `jsLayoutHost` survives past the script block; it is
        // nulled when a late resource invalidates the tree, and reuse is
        // additionally gated on HasLayout + an unchanged mutation version below.
        BoxLayoutHost? jsLayoutHost = null;
        // Scroll store for this render's layout passes — lets script reads of
        // scrollWidth/scrollHeight see real scrollable overflow even on
        // the headless path. No shell ever writes offsets here.
        var scrollState = new Starling.Layout.Scroll.ScrollStateStore();
        // The realm ends before paint, which reads the bitmaps of the document's canvases.
        var canvasHost = EngineCanvasHost.Create(_layout.Services, images, webFonts, doc, client) with { PixelsEndWithRealm = false };
        using var canvasPixels = new EndsAtDispose(canvasHost.Pixels);
        {
            using (StarlingTelemetry.Span("engine", "fetch_scripts"))
            {
                await scriptsFetch.ConfigureAwait(false);
            }
            // An event handler content attribute is script too: a page whose
            // only script is <body onload> still needs a realm. A frame's
            // document loads into a window, so a page with frames needs one too.
            if (scripts.Scripts.Count > 0 || doc.HasEventHandlerAttributes || HasFrames(doc))
            {
                // Lay out against the pre-script DOM so JS can call
                // getBoundingClientRect / offsetWidth / getComputedStyle and
                // receive real numbers. The host is handed a recompute
                // delegate keyed on the document's mutation version, so a read
                // issued after a DOM mutation in the same script run lazily
                // re-runs layout and reflects the post-mutation geometry.
                var viewport = new LayoutSize(options.Viewport.Width, options.Viewport.Height);
                // One session serves every script layout of this load, so a read
                // after inline style writes relays only what they changed.
                Starling.Layout.Incremental.LayoutSession? scriptLayout = null;
                // Lazy pre-script layout: only run the (expensive) full layout
                // if a script actually reads geometry / computed style. Pages
                // whose scripts never touch layout (analytics beacons, etc.)
                // skip the pass entirely — the render_document layout below is
                // then the only one that runs. The span lives inside the
                // delegate so it is recorded only when layout truly happens.
                (Starling.Layout.Box.BlockBox Root, Starling.Css.Cascade.StyleEngine Style) Relayout(string? trigger)
                {
                    using (StarlingTelemetry.Span("engine", "prelayout_for_js"))
                    {
                        // The trigger names the JS read that forced this
                        // layout (offsetWidth / getBoundingClientRect / etc.).
                        // Aspire shows it inline on the span, so an inline
                        // script's forced-reflow origin is one click away.
                        if (trigger is not null)
                        {
                            System.Diagnostics.Activity.Current?.SetTag("layout.trigger", trigger);
                            // Also emit as a log so the Aspire structured-logs
                            // API surfaces it — span attributes aren't returned
                            // by list_trace_structured_logs, and a forced
                            // prelayout is a notable event (~200 ms per
                            // occurrence on a real page) worth Info severity.
                            StarlingEngineLog.PrelayoutTrigger(_log, trigger);
                        }
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        (var root, var style, scriptLayout) = _layout.LayoutDocumentForScript(
                            scriptLayout, doc, viewport, options.FontSize, images, stylesheets.Resolve, webFonts,
                            options.MediaFor(viewport), scrollState, ct);
                        sw.Stop();
                        // Surface wall time alongside the trigger so the
                        // structured-logs view shows where forced-reflow time
                        // is going without needing to click the trace.
                        StarlingEngineLog.PrelayoutDone(_log, trigger ?? "<no-trigger>", sw.ElapsedMilliseconds);
                        return (root, style);
                    }
                }
                // Lightweight cascade-only builder for getComputedStyle reads
                // on purely-cascaded properties (visibility/opacity/display/…).
                // Avoids the full ~400 ms layout when google.com's startup
                // script touches `.visibility` before any geometry is read.
                Starling.Css.Cascade.StyleEngine BuildCascadeOnly()
                    => _layout.BuildStyleEngine(
                        doc, options.FontSize, stylesheets.Resolve, options.MediaFor(viewport), webFonts);
                jsLayoutHost = new BoxLayoutHost(doc, Relayout, BuildCascadeOnly, scrollState, images.Frames,
                    () => LoadLayoutInputs(doc, images, webFonts));

                using (StarlingTelemetry.Span("engine", "run_scripts"))
                {
                    try
                    {
                        await RunScriptsAsync(doc, u, scripts, stylesheets, jsLayoutHost, new UsedFontFaceLoads(fontFaceFetcher, webFonts, doc, jsLayoutHost), viewport, options.DeviceScaleFactor, windowState, canvasHost, AttachImages(images, stylesheets, doc, options, honorLazy: false), input, ct).ConfigureAwait(false);
                    }
                    catch (IOException ex) when (input is { Complete: false })
                    {
                        return Fail(ex.Message);
                    }
                }
                StarlingEngineLog.LayoutHostStats(_log, jsLayoutHost.RelayoutCount, jsLayoutHost.FreshHits);
                // Surface which attribute names drove the mutation-version bumps
                // so we can decide where layout-irrelevance heuristics would pay.
                if (doc.AttributeMutationCounts.Count > 0)
                {
                    var top = doc.AttributeMutationCounts
                        .OrderByDescending(kv => kv.Value)
                        .Take(10);
                    var sb = new System.Text.StringBuilder();
                    foreach (var kv in top)
                    {
                        if (sb.Length > 0)
                        {
                            sb.Append(", ");
                        }

                        sb.Append($"{kv.Key}={kv.Value}");
                    }
                    StarlingEngineLog.AttrMutations(_log, sb.ToString());
                }

                // Snapshot how many images/stylesheets were loaded before the
                // post-script fetch. If that fetch pulls in anything new, a late
                // image intrinsic size or a new sheet's cascade can change
                // layout — so we must NOT reuse the pre-script box tree.
                var imagesBefore = images.Version;
                var sheetsBefore = stylesheets.LoadedCount;

                // Scripts may have added <img> or new stylesheet links;
                // re-run the resource fetch so the post-script DOM is
                // fully loaded before paint. URL dedupe makes the second
                // pass cheap for unchanged content.
                using (StarlingTelemetry.Span("engine", "fetch_resources_post_js"))
                {
                    await Task.WhenAll(
                        images.FetchAllAsync(doc, options.Viewport.Width, options.FontSize, options.DeviceScaleFactor, ct),
                        stylesheets.FetchAllAsync(doc, ct)
                    ).ConfigureAwait(false);
                }

                if (images.Version != imagesBefore || stylesheets.LoadedCount != sheetsBefore)
                {
                    // A late resource arrived — its intrinsic size / cascade may
                    // shift layout. Discard the cached tree and re-layout.
                    jsLayoutHost = null;
                }
            }
        }
        await LinkResourceLoader.WaitForHeaderPreloadsAsync(client, ct).ConfigureAwait(false);
        if (roz.Checkpoint(RenderStage.RanScripts) is { } scriptsErr)
        {
            return FailLimit(scriptsErr);
        }

        if (roz.CheckDomBudget(doc, RenderStage.RanScripts) is { } scriptsDomErr)
        {
            return FailLimit(scriptsDomErr);
        }

        // Prefetch CSS-referenced background-image url()s now so the paint
        // pipeline can resolve them synchronously when emitting display items.
        using (StarlingTelemetry.Span("engine", "fetch_backgrounds"))
        {
            await images
                .FetchBackgroundsAsync(doc, EnumerateAuthorSheets(doc, stylesheets), options.DeviceScaleFactor, ct)
                .ConfigureAwait(false);
        }
        if (roz.Checkpoint(RenderStage.FetchedBackgrounds) is { } bgErr)
        {
            return FailLimit(bgErr);
        }

        // Extract display text from the post-script DOM so JS-driven
        // mutations (innerText/textContent writes, appended children, fetch
        // result rendering) land in RenderOutcome.DisplayText.
        var displayText = ExtractDisplayText(doc);

        var renderViewport = new LayoutSize(options.Viewport.Width, options.Viewport.Height);

        // Win B: reuse the layout JS already materialized when it is provably
        // still valid, painting straight from that box tree instead of running a
        // second full cascade + layout. ALL of these must hold:
        //   • a layout was actually materialized for JS — with the lazy host that
        //     means a script read geometry / computed style (HasLayout);
        //   • the DOM has not mutated since that layout
        //     (doc.LayoutInvalidationVersion == host.LaidOutVersion);
        //   • no layout-affecting resource arrived after it (jsLayoutHost is
        //     nulled above when fetch_resources_post_js loaded a new image/sheet);
        //   • viewport / font-size / color-scheme are unchanged within a single
        //     render (the host laid out with these exact options, so identical by
        //     construction).
        // Background images prefetched in fetch_backgrounds above are paint-only
        // (they never change layout) and resolve through the same images resolver
        // during the display-list build, so they do not block reuse.
        var canReuse = jsLayoutHost is { } host
            && host.HasLayout
            && doc.LayoutInvalidationVersion == host.LaidOutVersion;

        Starling.Common.Image.RenderedBitmap bitmap;
        using (StarlingTelemetry.Span("engine", "render_document"))
        {
            if (canReuse)
            {
                StarlingTelemetry.Counter("engine.render.reused_prelayout", 1);
                var (reuseRoot, _) = jsLayoutHost!.MaterializeForPaint();
                bitmap = _layout.Renderer.PaintLaidOut(reuseRoot, renderViewport, scrollState: null, images, webFonts);
            }
            else
            {
                bitmap = _layout.Renderer.RenderDocument(
                    doc,
                    renderViewport,
                    options.FontSize,
                    images,
                    stylesheets.Resolve,
                    webFonts,
                    nowMs: null,
                    options.MediaFor(renderViewport));
            }
            Activity.Current?.SetTag("image.w", bitmap.Width);
            Activity.Current?.SetTag("image.h", bitmap.Height);
        }
        if (roz.Checkpoint(RenderStage.RenderedDocument) is { } renderErr)
        {
            return FailLimit(renderErr);
        }

        try
        {
            try
            {
                using (StarlingTelemetry.Span("engine", "save_png"))
                {
                    EnsureOutputDirectory(outputPath);
                    bitmap.SaveAsPng(outputPath);
                }
            }
            catch (IOException ex)
            {
                return Fail($"Save failed: {ex.Message}");
            }
            if (roz.Checkpoint(RenderStage.SavedPng) is { } saveErr)
            {
                return FailLimit(saveErr);
            }

            StarlingEngineLog.RenderComplete(_log, outputPath, bitmap.Width, bitmap.Height, displayText.Length);

            return Result<RenderOutcome, RenderError>.Ok(
                new RenderOutcome(outputPath, bitmap.Width, bitmap.Height, displayText) { HttpStatus = fetched.Status });
        }
        finally
        {
            bitmap.Dispose();
        }

        Result<RenderOutcome, RenderError> Fail(string message) => Failed(new RenderError(message));

        Result<RenderOutcome, RenderError> FailLimit(RenderLimitExceeded exceeded)
            => Failed(new RenderError(exceeded.Message) { LimitExceeded = exceeded });

        Result<RenderOutcome, RenderError> Failed(RenderError error)
        {
            StarlingTelemetry.Counter("engine.page_load.failed", 1);
            StarlingEngineLog.RenderFailed(_log, error.Message);
            return Result<RenderOutcome, RenderError>.Err(error);
        }
    }

    /// <summary>
    /// Load <paramref name="url"/>, parse it, style it, and lay it out — but do
    /// not rasterize. Returns the box tree wrapped in a <see cref="LaidOutPage"/>
    /// the caller owns; disposing the page releases fetched image bitmaps and
    /// parsed stylesheets. Interactive shells use this to walk the structure
    /// and emit native views rather than displaying a flat bitmap.
    /// </summary>
    // sharedHttp: optional session-scoped HTTP client. When supplied (the
    // interactive browsing path), the document and all resource fetches reuse it,
    // so warm HTTP/2 connections, pooled keep-alive transports, and the DNS cache
    // survive *across navigations* — revisiting an origin skips the DNS+TCP+TLS
    // round-trips. The caller owns its lifetime; this method neither disposes it
    // nor hands it to the returned page. When null, a throwaway client is created
    // for this page load and bound to the returned LaidOutPage (disposed with it).
    //
    // onFirstPaint: optional progressive-render sink (interactive path). When
    // supplied and the page has scripts, only parser-blocking scripts run before
    // first paint; the laid-out page is handed to this callback before
    // DOMContentLoaded. Deferred, module and async scripts then run in HTML
    // order, load fires, and — only if they mutated the DOM — a reflowed
    // successor page is returned. When null, all scripts run before the single
    // returned page (snapshot semantics, e.g. the headless/PNG callers).
    public Task<Result<LaidOutPage, RenderError>> LayoutPageAsync(
        string url, RenderOptions options, CancellationToken ct = default,
        StarlingHttpClient? sharedHttp = null,
        Action<LaidOutPage>? onFirstPaint = null)
        => PageOnlyAsync(url, LoadDocumentAsync(url, new DocumentRequest.Host(), DocumentContent.Fetched.Instance, userActivation: true, options, ct, sharedHttp, onFirstPaint));

    /// <summary>
    /// Same as <see cref="LayoutPageAsync"/>, but fetches the document by
    /// posting <paramref name="post"/> to an http or https <paramref name="url"/>,
    /// as a form submission does. A 301, 302 or 303 redirect continues with GET;
    /// a 307 or 308 redirect posts the body again. The initiator is the page
    /// that submitted the form. Its origin goes in the <c>Origin</c> header.
    /// </summary>
    public Task<Result<LaidOutPage, RenderError>> LayoutPostedPageAsync(
        string url,
        FormPost post,
        NavigationInitiator initiator,
        RenderOptions options,
        StarlingHttpClient sharedHttp,
        Action<LaidOutPage>? onFirstPaint,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(post);
        ArgumentNullException.ThrowIfNull(initiator);
        ArgumentNullException.ThrowIfNull(sharedHttp);
        var request = RequestOf(initiator) with { Post = new PostResource(post.Body, post.ContentType) };
        return PageOnlyAsync(url, LoadDocumentAsync(url, request, DocumentContent.Fetched.Instance, initiator.UserActivation, options, ct, sharedHttp, onFirstPaint));
    }

    private static DocumentRequest.Page RequestOf(NavigationInitiator initiator) =>
        new(initiator.Origin, initiator.Referrer, initiator.ReferrerPolicy) { Creator = initiator.Creator };

    /// <summary>Same as <see cref="LayoutPageAsync"/>, for a GET navigation that a page started, so the
    /// request carries the page's referrer.</summary>
    internal Task<Result<LaidOutPage, RenderError>> LayoutFollowedPageAsync(
        string url, NavigationInitiator initiator, RenderOptions options, StarlingHttpClient sharedHttp,
        Action<LaidOutPage>? onFirstPaint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(initiator);
        ArgumentNullException.ThrowIfNull(sharedHttp);
        return PageOnlyAsync(url, LoadDocumentAsync(url, RequestOf(initiator), DocumentContent.Fetched.Instance, initiator.UserActivation, options, ct, sharedHttp, onFirstPaint));
    }

    /// <summary>Loads <paramref name="url"/> again with the request its history entry keeps, as the host's back,
    /// forward and reload controls do.</summary>
    internal Task<Result<LaidOutPage, RenderError>> LayoutHistoryEntryAsync(
        string url, DocumentRequest request, RenderOptions options, StarlingHttpClient sharedHttp,
        Action<LaidOutPage>? onFirstPaint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(sharedHttp);
        return PageOnlyAsync(url, LoadDocumentAsync(url, request, DocumentContent.Fetched.Instance, userActivation: true, options, ct, sharedHttp, onFirstPaint));
    }

    /// <summary>Loads a top-level navigation for <see cref="PageSession"/>. A 204 or 205 response
    /// and a download leave the current document, and the result says which happened. The request names who
    /// requests the document, with the referrer, policy and POST resource to send. userActivation is true when
    /// the user started the navigation, through the host or a page.</summary>
    internal Task<Result<DocumentLoad, RenderError>> NavigateDocumentAsync(
        string url, DocumentRequest request, DocumentContent content, bool userActivation, RenderOptions options, StarlingHttpClient sharedHttp,
        Action<LaidOutPage>? onFirstPaint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(sharedHttp);
        return LoadDocumentAsync(url, request, content, userActivation, options, ct, sharedHttp, onFirstPaint);
    }

    // The page APIs have no result for a navigation that keeps the current document.
    private static async Task<Result<LaidOutPage, RenderError>> PageOnlyAsync(string url, Task<Result<DocumentLoad, RenderError>> load)
    {
        var result = await load.ConfigureAwait(false);
        if (result.IsErr)
        {
            return Result<LaidOutPage, RenderError>.Err(result.Error);
        }

        return result.Value switch
        {
            DocumentLoad.Page page => Result<LaidOutPage, RenderError>.Ok(page.Laid),
            DocumentLoad.NoContent noContent => Result<LaidOutPage, RenderError>.Err(
                new RenderError($"HTTP {noContent.Status} from {url} has no content to display.")),
            DocumentLoad.Download download => Result<LaidOutPage, RenderError>.Err(
                new RenderError($"{download.Response.Url} is a download ({download.Response.MimeType}), not a document.")),
            var other => throw new InvalidOperationException($"Unknown load {other}."),
        };
    }

    // A load lays out without a frame clock, so nothing has told the compositor what
    // the page looked like. Record it, or the first style change after the load would
    // have no before-change style and could not transition.
    private static void RecordInitialStyles(Starling.Layout.Box.Box box, Css.Animations.AnimationCompositor compositor)
    {
        if (box.Element is { } element && box.Style is { } style)
        {
            compositor.RecordInitialStyle(element, style);
        }

        foreach (var child in box.Children)
        {
            RecordInitialStyles(child, compositor);
        }
    }

    private async Task<Result<DocumentLoad, RenderError>> LoadDocumentAsync(
        string url, DocumentRequest request, DocumentContent content, bool userActivation, RenderOptions options, CancellationToken ct,
        StarlingHttpClient? sharedHttp,
        Action<LaidOutPage>? onFirstPaint)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(options);

        StarlingTelemetry.Counter("engine.page_layout", 1);
        using var _ = StarlingTelemetry.Span("engine", $"layout {url}");
        Activity.Current?.SetTag("http.url", url);
        Activity.Current?.SetTag("viewport.w", options.Viewport.Width);
        Activity.Current?.SetTag("viewport.h", options.Viewport.Height);

        // Wall-clock budget for the whole page-load critical path. Logged at
        // each phase boundary so the structured-logs view shows where time
        // goes between request start and onFirstPaint without needing the
        // trace tree. All elapsed values are ms since this stopwatch started.
        var pageSw = Stopwatch.StartNew();

        var parsed = UrlParser.Parse(url);
        if (parsed.IsErr)
        {
            return Result<DocumentLoad, RenderError>.Err(new RenderError($"URL parse failed: {parsed.Error}"));
        }

        // One HTTP client (one connection pool / H2 manager / DNS cache) for the
        // whole page load: the document fetch and every resource fetch
        // (css/js/fonts/images) share it, so same-origin requests reuse a live
        // HTTP/2 connection (or keep-alive H1 transport) instead of re-doing
        // DNS+TCP+TLS per resource. A caller-supplied sharedHttp (interactive
        // session) is reused across navigations and is NOT owned here; otherwise
        // we mint a throwaway client and hand it to the returned LaidOutPage.
        var http = sharedHttp ?? _httpFactory();
        var ownsHttp = sharedHttp is null;
        var navigationStart = Stopwatch.GetTimestamp();
        Result<NavigationResponse, RenderError> fetched;
        try
        {
            fetched = content is DocumentContent.JavaScriptResult javaScriptResult
                ? Result<NavigationResponse, RenderError>.Ok(new NavigationResponse.Document(JavaScriptResultDocument(parsed.Value, javaScriptResult, request)))
                : await FetchTopLevelDocumentAsync(parsed.Value, request, userActivation, options, http, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            fetched = Result<NavigationResponse, RenderError>.Err(new RenderError(ex.Message));
        }
        catch
        {
            if (ownsHttp)
            {
                http.Dispose();
            }

            throw;
        }

        if (fetched.IsOk && fetched.Value is NavigationResponse.Document { Fetched: var document })
        {
            await using var input = document.Input;
            StarlingEngineLog.PhaseDone(_log, "fetch_html", pageSw.ElapsedMilliseconds);
            var documentHttp = ownsHttp ? http : http.CreateDocumentScope(document.FinalUrl);
            var laid = await LayoutDocumentAsync(url, document, navigationStart, pageSw, options, ct, documentHttp, onFirstPaint).ConfigureAwait(false);
            // A session records styles when it builds the first tree, even if that is after load.
            if (laid.IsOk && options.Tail is null)
            {
                RecordInitialStyles(laid.Value.Root, laid.Value.Style.Compositor);
            }

            return laid.IsOk
                ? Result<DocumentLoad, RenderError>.Ok(new DocumentLoad.Page(laid.Value))
                : Result<DocumentLoad, RenderError>.Err(laid.Error);
        }

        if (ownsHttp)
        {
            http.Dispose();
        }

        return fetched.IsErr
            ? Result<DocumentLoad, RenderError>.Err(fetched.Error)
            : fetched.Value switch
            {
                NavigationResponse.NoContent noContent => Result<DocumentLoad, RenderError>.Ok(new DocumentLoad.NoContent(noContent.Status)),
                NavigationResponse.Download download => Result<DocumentLoad, RenderError>.Ok(new DocumentLoad.Download(download.Response)),
                var other => throw new InvalidOperationException($"Unknown navigation response {other}."),
            };
    }

    // The returned page owns the document client. Dispose it here if layout fails.
    // url is the requested URL, which the page reports.
    private async Task<Result<LaidOutPage, RenderError>> LayoutDocumentAsync(
        string url, FetchedDocument fetched, long navigationStart, Stopwatch pageSw, RenderOptions options, CancellationToken ct,
        StarlingHttpClient http,
        Action<LaidOutPage>? onFirstPaint)
    {
        var resourcesHandedToPage = false;
        try
        {
            var parallel = !OperatingSystem.IsBrowser() && Environment.ProcessorCount > 1
                && System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled;
            var styles = parallel ? s_styles.Value : Task.CompletedTask;
            var security = fetched.Security;

            // Relative resource URLs resolve against the post-redirect URL.
            var u = fetched.FinalUrl;
            // Only a live page's load can stop and keep its document.
            var stop = onFirstPaint is null ? null : options.Stop ?? new DocumentStop();
            var steps = onFirstPaint is null ? null : options.Tail;
            var loopClock = steps?.Clock ?? LoopClock.Stepped;
            var windowState = OpenDocument(options, u.ToString(), navigationStart, fetched, stop);
            // The page's layout and script hooks capture options for the page's life, and the load hooks capture the
            // outgoing page.
            options = options.WithoutLoadHooks();
            var doc = fetched.Dom;
            doc.InitializeVisibilityState(options.Visibility);
            HtmlFocus.InitializeSystemFocus(doc, !options.Unfocused);
            var client = OpenPolicyContainer(doc, u, windowState, fetched, options.LocalFiles, options.WebRtc);
            StarlingEngineLog.PhaseDone(_log, "html_parsed", pageSw.ElapsedMilliseconds);
            var defaultText = Task.CompletedTask;
            if (parallel && steps is not null && options.Rendering is null && !s_defaultText.IsValueCreated
                && doc.Body?.Descendants().Any(static node => node is Text text
                    && text.ParentElement?.LocalName is not ("script" or "style" or "noscript")
                    && !string.IsNullOrWhiteSpace(text.Data)) == true)
            {
                defaultText = s_defaultText.Value;
            }

            await styles.WaitAsync(ct).ConfigureAwait(false);

            // Page resources outlive this method — the caller's LaidOutPage owns
            // and disposes them (and, when minted here, the http client). On any
            // path that doesn't return Ok we dispose here so callers don't have
            // to. Once progressive first paint hands a page to the caller, the
            // displayed page owns these resources — the catch must not free them.
            var pagePixels = new Starling.Common.Image.PixelBudget(ImageLoadLimits.Default.MaxDecodedBytes);
            var images = new ImageFetcher(_loggerFactory, http, client, ImageLoadLimits.Default, CreateLiveFrames(options, (float)options.DeviceScaleFactor, http, depth: 0, pagePixels), pagePixels);
            if (fetched.Resource is { } resource)
            {
                images.UseDocumentResponse(u, resource);
            }
            var stylesheets = new StylesheetFetcher(_loggerFactory, http, client, doc);
            var webFonts = new FontFaceRegistry();
            webFonts.Track(doc.Fonts);
            doc.Fonts.Media = options.MediaFor();
            // The page's shared scroll store:
            // every layout pass for this document measures scrollports +
            // scrollable overflow into it, and the LaidOutPage hands it to
            // the shells / bindings as the single source of scroll truth.
            var scrollState = new Starling.Layout.Scroll.ScrollStateStore();

            // The ScriptFetcher must outlive the critical phase in progressive
            // mode (the deferred phase reads its scripts and the dynamic runner
            // fetches through it), so it can't be a single `using`. Dispose it
            // idempotently once the deferred phase finishes (or on the way out).
            var preparation = _scripting.ForWindow(windowState);
            var scripts = new ScriptFetcher(_loggerFactory, http, client, preparation, ct)
            {
                InitialFontSize = options.FontSize,
            };
            var scriptsDisposed = false;
            // The canvas pixels of a snapshot page, which outlive its realm because the page paints its canvases.
            Starling.Common.Image.PixelScope? canvasPixels = null;
            // A stop ends the load but not the page: it must not cancel ct, which also interrupts running script.
            using var loadTail = stop is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct, stop.LoadStopped);
            var tail = loadTail?.Token ?? ct;
            LinkResourceLoader.StartHeaderPreloads(scripts, doc.Fonts.Media, tail);
            void DisposeScripts()
            {
                if (scriptsDisposed)
                {
                    return;
                }

                scriptsDisposed = true;
                scripts.Dispose();
            }

            try
            {
                // Snapshot callers keep the all-resources-before-paint
                // semantics. Interactive callers split the critical path:
                // parser-blocking scripts and CSS/fonts can delay first paint,
                // but images and defer/async/module scripts settle after the
                // first visible frame.
                // A frame's document loads into a window, so frames need a session too. A live page without any of
                // these starts its realm later, when it first needs one.
                var hasScripts = fetched.Input is not null || ScriptFetcher.HasRunnableScripts(doc) || doc.HasEventHandlerAttributes || HasFrames(doc);
                // Keep the navigation callback out of the layout hooks that outlive this load.
                var isSnapshot = onFirstPaint is null;
                // Fonts depend on the @font-face rules in the stylesheets, not on
                // the images — chain the font fetch onto the stylesheet fetch and
                // run it alongside the image fetch so web fonts start as soon as
                // the sheets land. (Mirrors RenderAsync.)
                using (var fontFaceFetcher = new FontFaceFetcher(_loggerFactory, http, client))
                {
                    var sheetsFetch = stylesheets.FetchAllAsync(doc, ct, scripts);
                    scripts.PrepareScripts(doc, tail);

                    // Images already parsed can download alongside blocking sheets.
                    if (steps is not null && doc.ElementsByTagName("img").Count != 0)
                    {
                        AttachImages(images, stylesheets, doc, options, honorLazy: true).StartNetworkImages();
                    }

                    async Task FetchSheetsThenFontsAsync()
                    {
                        await sheetsFetch.ConfigureAwait(false);
                        var fontOutcomes = await fontFaceFetcher
                            .FetchAllAsync(EnumerateAuthorSheets(doc, stylesheets), doc.Fonts.Media, webFonts, FontUsesOf(doc, stylesheets, options), firstPaint: steps is not null, ct)
                            .ConfigureAwait(false);
                        FontFaceFetcher.RecordOutcomes(doc, fontOutcomes);
                    }

                    // A live page loads its images through the live image loader, which honours loading=lazy.
                    if (onFirstPaint is not null)
                    {
                        await FetchSheetsThenFontsAsync().ConfigureAwait(false);
                        StarlingEngineLog.PhaseDone(_log, "render_blocking_resources", pageSw.ElapsedMilliseconds);
                    }
                    else
                    {
                        await Task.WhenAll(
                            FetchSheetsThenFontsAsync(),
                            images.FetchAllAsync(doc, options.Viewport.Width, options.FontSize, options.DeviceScaleFactor, ct)
                        ).ConfigureAwait(false);
                        StarlingEngineLog.PhaseDone(_log, "subresources", pageSw.ElapsedMilliseconds);
                        StarlingEngineLog.PhaseDone(_log, "scripts_fetched", pageSw.ElapsedMilliseconds);
                    }

                    var viewport = new LayoutSize(options.Viewport.Width, options.Viewport.Height);

                    // One session serves every script layout of this load.
                    Starling.Layout.Incremental.LayoutSession? scriptLayout = null;
                    // Lazy pre-script layout — see RenderAsync for rationale. The
                    // trigger string identifies which JS read forced the layout
                    // (offsetWidth / getBoundingClientRect / getComputedStyle:foo)
                    // and is attached as a tag on the emitted span so the trace
                    // identifies the culprit script's read without needing a dump.
                    (Starling.Layout.Box.BlockBox Root, Starling.Css.Cascade.StyleEngine Style) Prelayout(string? trigger)
                    {
                        using (StarlingTelemetry.Span("engine", "prelayout_for_js"))
                        {
                            if (trigger is not null)
                            {
                                System.Diagnostics.Activity.Current?.SetTag("layout.trigger", trigger);
                                // Also emit as a log so the Aspire structured-logs
                                // API surfaces it — span attributes aren't returned
                                // by list_trace_structured_logs, and a forced
                                // prelayout is a notable event (~200 ms per
                                // occurrence on a real page) worth Info severity.
                                StarlingEngineLog.PrelayoutTrigger(_log, trigger);
                            }
                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            (var root, var style, scriptLayout) = _layout.LayoutDocumentForScript(
                                scriptLayout, doc, viewport, options.FontSize, images, stylesheets.Resolve, webFonts,
                                options.MediaFor(viewport), scrollState, ct);
                            sw.Stop();
                            // Surface wall time alongside the trigger so the
                            // structured-logs view shows where forced-reflow time
                            // is going without needing to click the trace.
                            StarlingEngineLog.PrelayoutDone(_log, trigger ?? "<no-trigger>", sw.ElapsedMilliseconds);
                            return (root, style);
                        }
                    }

                    // Cheap cascade-only path for getComputedStyle reads on
                    // purely-cascaded properties — see RenderAsync.
                    Starling.Css.Cascade.StyleEngine BuildCascadeOnly()
                        => _layout.BuildStyleEngine(
                            doc, options.FontSize, stylesheets.Resolve, options.MediaFor(viewport), webFonts);

                    // Re-fetch resources a script run injected (new <img> / <link>),
                    // plus CSS background images, before laying out for paint.
                    // A live page's link loader owns its sheets, so it skips the
                    // sheet fetch, which would wait for sheets added after load.
                    async Task FetchInjectedAndBackgroundsAsync(bool fetchSheets, CancellationToken token, Func<Task, Task>? waitForFetches = null)
                    {
                        await Task.WhenAll(
                            images.FetchAllAsync(doc, options.Viewport.Width, options.FontSize, options.DeviceScaleFactor, token, waitForFetches),
                            fetchSheets ? stylesheets.FetchAllAsync(doc, token) : Task.CompletedTask
                        ).ConfigureAwait(false);
                        await images
                            .FetchBackgroundsAsync(doc, EnumerateAuthorSheets(doc, stylesheets), options.DeviceScaleFactor, token, waitForFetches)
                            .ConfigureAwait(false);
                    }

                    // Lay out the current DOM for paint and build the owning page.
                    // Only hand the client to the page when we own it; a shared
                    // session client outlives the page and is disposed by the caller.
                    // When <paramref name="reuseHost"/> already holds a layout that
                    // matches the current mutation version (script forced a
                    // prelayout AND nothing has mutated since), reuse it — saves
                    // ~200 ms on real pages by skipping the third full layout pass.
                    LaidOutPage.PageLayoutResult BuildLayout(BoxLayoutHost? reuseHost, CancellationToken token)
                    {
                        Starling.Layout.Box.BlockBox root;
                        Starling.Css.Cascade.StyleEngine style;
                        LayoutInputs? staticLayoutInputs;
                        if (reuseHost is { HasLayout: true } h
                            && h.LaidOutVersion == doc.LayoutInvalidationVersion)
                        {
                            (root, style) = h.MaterializeForPaint();
                            // The page owns this tree now; later script layouts
                            // must not change it in place.
                            scriptLayout = null;
                            // The host's tree may predate mutations that do not
                            // advance LayoutInvalidationVersion, so its exact
                            // inputs are unknown.
                            staticLayoutInputs = null;
                        }
                        else
                        {
                            if (isSnapshot && scriptLayout is not null)
                            {
                                // Finish the snapshot with the layout that served script geometry reads.
                                // This pass checks late fonts, images, sheet changes and DOM mutations.
                                (root, style, _) = _layout.LayoutDocumentForScript(
                                    scriptLayout, doc, viewport, options.FontSize, images, stylesheets.Resolve, webFonts,
                                    options.MediaFor(viewport), scrollState, token);
                                scriptLayout = null;
                            }
                            else
                            {
                                (root, style) = _layout.LayoutDocumentWithStyle(
                                    doc, viewport, options.FontSize, images, stylesheets.Resolve, webFonts, nowMs: null,
                                    options.MediaFor(viewport), token, scrollState);
                            }
                            staticLayoutInputs = LayoutInputs.Current(doc, images, webFonts, style);
                        }

                        if (steps is not null)
                        {
                            RecordInitialStyles(root, style.Compositor);
                        }

                        return new(root, style, staticLayoutInputs);
                    }

                    LaidOutPage BuildPage(BoxLayoutHost? reuseHost = null, bool deferLayout = false)
                    {
                        var layout = deferLayout
                            ? new Lazy<LaidOutPage.PageLayoutResult>(() => BuildLayout(null, CancellationToken.None))
                            : new Lazy<LaidOutPage.PageLayoutResult>(BuildLayout(reuseHost, ct));
                        return new LaidOutPage(
                            _layout.Services, layout, doc, viewport, url, HtmlDocumentMembers.ReadTitle(doc), images, stylesheets, webFonts,
                            options.FontSize, fetched.Status,
                            localStorage: windowState.LocalStorageArea, sessionStorage: windowState.SessionStorageArea,
                            security, http, scrollState: scrollState, canvasPixels: canvasPixels);
                    }

                    // Both unread bytes and buffered markup can introduce scripts that need a window.
                    var treeScript = !isSnapshot && hasScripts && fetched.Input is null
                        && steps is not null && !tail.IsCancellationRequested && !doc.HasEventHandlerAttributes && !HasFrames(doc)
                        && scripts.Scripts is [{ Kind: ScriptElementKind.Classic, Disposition: ScriptDisposition.None } entry]
                        && entry.Loaded is { IsCompletedSuccessfully: true, Result: { IsInline: true, Compile: { } prepared } }
                        && !Html.DynamicMarkupInsertion.For(doc).HasUnreadPageInput
                        && doc.ElementsByTagName("link").Count == 0 && doc.ElementsByTagName("img").Count == 0
                        && preparation.TryRunDomScript(doc, entry.Element, prepared, ct);
                    if (treeScript)
                    {
                        Html.DynamicMarkupInsertion.For(doc).ContinuePageParser(final: true);
                        StarlingTelemetry.Counter("engine.script.ok", 1);
                    }

                    // ---- Progressive path: run only parser-blocking scripts, paint,
                    // then finish parsing and reflow only if the rest changed the
                    // DOM. Used by the interactive shell. ----
                    if (onFirstPaint is not null && hasScripts && !treeScript)
                    {
                        var progressiveHost = new BoxLayoutHost(doc, Prelayout, BuildCascadeOnly, scrollState, images.Frames,
                            () => LoadLayoutInputs(doc, images, webFonts));
                        var session = BeginParserScripts(doc, u, scripts, stylesheets, progressiveHost, viewport, options.DeviceScaleFactor, windowState, EngineCanvasHost.Create(_layout.Services, images, webFonts, doc, client), images.Live ?? AttachImages(images, stylesheets, doc, options, honorLazy: true), loopClock, options.WorkQueued, ct);
                        var sessionEnded = false;
                        void EndSessionOnce() { if (!sessionEnded) { sessionEnded = true; EndScripts(session); } }
                        var loadStop = stop!;
                        loadStop.Attach(
                            () =>
                            {
                                session.Session.AbortDocumentFetches();
                                session.Links.CancelInFlight();
                                session.Images.CancelInFlight();
                            },
                            () =>
                            {
                                // A stop after load leaves the readiness as it is.
                                if (doc.ReadyState == DocumentReadyState.Complete)
                                {
                                    return;
                                }

                                // HTML "abort a parser": the readiness passes through interactive to complete.
                                session.Session.SetDocumentReadiness(DocumentReadyState.Interactive);
                                session.Session.SetDocumentReadiness(DocumentReadyState.Complete);
                            });
                        try
                        {
                            using (var critSpan = StarlingTelemetry.Span("engine", "run_scripts.critical"))
                            {
                                Activity.Current?.SetTag("script.count", scripts.Scripts.Count);
                                Activity.Current?.SetTag("script.module_count", ModuleScriptCount(scripts));
                                var critSw = System.Diagnostics.Stopwatch.StartNew();
                                await RunParserBlockingScriptsAsync(session, fetched.Input, windowState.Navigation, steps, ct, tail).ConfigureAwait(false);
                                critSw.Stop();
                                StarlingEngineLog.CriticalScriptsDone(_log, critSw.ElapsedMilliseconds,
                                    scripts.Scripts.Count, ModuleScriptCount(scripts),
                                    progressiveHost.RelayoutCount, progressiveHost.FreshHits,
                                    progressiveHost.CascadeOnlyHits);
                            }

                            // First paint: lay out the post-critical DOM and hand it to
                            // the caller. From here the displayed page owns the shared
                            // resources + http client, so the catch must not free them.
                            var injSw = System.Diagnostics.Stopwatch.StartNew();
                            await FetchSheetsThenFontsAsync().ConfigureAwait(false);
                            await defaultText.WaitAsync(ct).ConfigureAwait(false);
                            injSw.Stop();
                            var paintSw = System.Diagnostics.Stopwatch.StartNew();
                            // Reuse the JS layout host's materialized layout if its
                            // mutation version still matches — avoids a third full
                            // layout pass when scripts already triggered one.
                            var page1 = BuildPage(progressiveHost);
                            paintSw.Stop();
                            StarlingEngineLog.PostCriticalTiming(_log, injSw.ElapsedMilliseconds,
                                paintSw.ElapsedMilliseconds,
                                progressiveHost.HasLayout && progressiveHost.LaidOutVersion == doc.LayoutInvalidationVersion);
                            resourcesHandedToPage = true;

                            var versionAtPaint = doc.MutationVersion;
                            var imagesAtPaint = images.Version;
                            var sheetsAtPaint = stylesheets.LoadedCount;
                            // Keep the realm LIVE past load: instead of tearing the
                            // session down, hand it to the returned page as a
                            // PageScripting so the shell can dispatch DOM events and
                            // pump timers/rAF/fetch interactively. The page owns it
                            // now (disposes the JS http client + fetcher + DOM hooks),
                            // so we do NOT EndScripts/DisposeScripts on this path. All
                            // fallible work runs first; the hand-off (which flips the
                            // teardown guards) happens last so any throw before it
                            // still tears the session down via the catch.
                            LaidOutPage HandOff(LaidOutPage page)
                            {
                                var live = new PageScripting(
                                    new ScriptRealm(session.Session, session.Http, session.Fetcher, session.Links), loopClock, session.Images,
                                    new LiveFontLoads(new FontFaceFetcher(_loggerFactory, session.Http, client), webFonts, doc, progressiveHost, options.WorkQueued), doc, scrollState, progressiveHost);
                                sessionEnded = true;  // page.Dispose() tears the session down now
                                scriptsDisposed = true;
                                page.AttachScripting(live);
                                return page;
                            }

                            // With turns, the host owns the live page from its first frame and lays it out again as
                            // the rest of the load changes it.
                            if (steps is not null)
                            {
                                HandOff(page1);
                            }

                            onFirstPaint(page1);
                            if (steps is not null)
                            {
                                await steps.YieldAsync(ct).ConfigureAwait(false);
                            }

                            Func<Task, Task>? waitForFetches = steps is null ? null : fetches => steps.WaitOutsideAsync(fetches, tail);
                            var stopped = false;
                            try
                            {
                                // Parsing finishes after first paint: deferred and module
                                // scripts, DOMContentLoaded (which starts parser frame
                                // loads) and async scripts. DOMContentLoaded does not wait
                                // for images; load does.
                                using (StarlingTelemetry.Span("engine", "run_scripts.deferred"))
                                {
                                    if (doc.ReadyState == DocumentReadyState.Loading)
                                    {
                                        await RunParserBlockingScriptsAsync(session, fetched.Input, windowState.Navigation, steps, ct, tail).ConfigureAwait(false);
                                    }

                                    await FinishParsingAsync(session, steps, tail).ConfigureAwait(false);
                                }

                                NavigationTargets.ScrollToFragment(doc, windowState.History.Reload(), progressiveHost);

                                var deferredFetchSw = System.Diagnostics.Stopwatch.StartNew();
                                await images.FetchAllAsync(doc, options.Viewport.Width, options.FontSize, options.DeviceScaleFactor, tail, waitForFetches).ConfigureAwait(false);
                                await images
                                    .FetchBackgroundsAsync(doc, EnumerateAuthorSheets(doc, stylesheets), options.DeviceScaleFactor, tail, waitForFetches)
                                    .ConfigureAwait(false);
                                StarlingEngineLog.PhaseElapsed(_log, "deferred_resources", pageSw.ElapsedMilliseconds, deferredFetchSw.ElapsedMilliseconds);

                                using (StarlingTelemetry.Span("engine", "run_scripts.settle"))
                                {
                                    var fonts = new UsedFontFaceLoads(fontFaceFetcher, webFonts, doc, progressiveHost);
                                    if (steps is null)
                                    {
                                        await SettleAndFireLoadAsync(session, SettleMode.LivePage, fonts, loadStop, tail).ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        await FireLoadInTurnsAsync(session, steps, fonts, loadStop, tail).ConfigureAwait(false);
                                    }
                                }
                            }
                            catch (OperationCanceledException) when (loadStop.IsLoadStopped && !ct.IsCancellationRequested)
                            {
                                // HTML "abort a document": the stopped load keeps its document. "The end" does not
                                // continue, so DOMContentLoaded (if it had not fired), load and pageshow never fire.
                                loadStop.Apply();
                                stopped = true;
                            }

                            loadStop.LoadEnded();

                            var changed = doc.MutationVersion != versionAtPaint
                                || images.Version != imagesAtPaint
                                || stylesheets.LoadedCount != sheetsAtPaint;

                            // Deferred scripts mutated the DOM or late resources
                            // arrived: re-fetch what they injected.
                            if (changed && !stopped)
                            {
                                await FetchInjectedAndBackgroundsAsync(fetchSheets: false, ct, waitForFetches).ConfigureAwait(false);
                            }

                            if (steps is not null)
                            {
                                return Result<LaidOutPage, RenderError>.Ok(page1);
                            }

                            // Common case (analytics/beacons): deferred work touched no
                            // DOM and no late layout-affecting resources arrived, so
                            // page1 is still correct — return it (now live).
                            if (!changed)
                            {
                                return Result<LaidOutPage, RenderError>.Ok(HandOff(page1));
                            }

                            // Reflow into a successor. Relayout transfers page1's shared
                            // resources to it and marks page1 inert, so the caller can
                            // dispose page1 safely.
                            var (root2, style2) = _layout.LayoutDocumentWithStyle(
                                doc, viewport, options.FontSize, images, stylesheets.Resolve, webFonts, nowMs: null,
                                options.MediaFor(viewport), ct, scrollState);
                            return Result<LaidOutPage, RenderError>.Ok(HandOff(page1.Relayout(root2, style2, viewport)));
                        }
                        catch
                        {
                            // After first paint the caller owns the resources; only
                            // tear the session/fetcher down and propagate (the outer
                            // catch skips resource disposal via resourcesHandedToPage).
                            EndSessionOnce();
                            DisposeScripts();
                            throw;
                        }
                    }

                    // Live page without persistent script state.
                    if (onFirstPaint is not null)
                    {
                        DisposeScripts();
                        var layoutHost = new BoxLayoutHost(doc, Prelayout, BuildCascadeOnly, scrollState, images.Frames,
                            () => LoadLayoutInputs(doc, images, webFonts));
                        var liveImages = images.Live ?? AttachImages(images, stylesheets, doc, options, honorLazy: true);
                        LaidOutPage? shown = null;
                        ScriptSession? lateSession = null;
                        LaidOutPage BuildLivePage()
                        {
                            var livePage = BuildPage(deferLayout: steps is not null && !layoutHost.HasLayout
                                && CanDeferLayout(doc, windowState.History.Reload()));
                            var refreshInitiator = livePage.InitiatorFor(null) with { UserActivation = false };
                            ScriptRealm Start(LateRealmEnvironment environment)
                            {
                                lateSession = StartLateRealm(environment, doc, u, http, client, stylesheets, layoutHost, windowState, images, webFonts, liveImages, loopClock, options.WorkQueued);
                                return new ScriptRealm(lateSession.Session, lateSession.Http, lateSession.Fetcher, lateSession.Links);
                            }

                            var scripting = PageScripting.WithoutRealm(
                                Start, loopClock,
                                new LateRealmEnvironment(options.Viewport.Width, options.Viewport.Height, options.DeviceScaleFactor, FrameMs: 0),
                                liveImages, new LiveFontLoads(new FontFaceFetcher(_loggerFactory, http, client), webFonts, doc, layoutHost, options.WorkQueued), doc, scrollState, layoutHost, windowState, InitialRefresh(doc, refreshInitiator, windowState.History),
                                (refresh, nowMs) => PendingRefresh(doc, refreshInitiator, windowState.History, refresh, nowMs));
                            livePage.AttachScripting(scripting);
                            resourcesHandedToPage = true;
                            return livePage;
                        }

                        try
                        {
                            // Keep the navigation callback out of the late realm's closure.
                            var publish = onFirstPaint;
                            async Task WaitForImagesAsync(Task fetch)
                            {
                                if (steps is not null && shown is null && !fetch.IsCompleted)
                                {
                                    shown = BuildLivePage();
                                    publish(shown);
                                    await steps.YieldAsync(ct).ConfigureAwait(false);
                                }

                                await WaitForFetchAsync(steps, fetch, tail).ConfigureAwait(false);
                            }

                            doc.UpdateReadiness(DocumentReadyState.Interactive);
                            await defaultText.WaitAsync(ct).ConfigureAwait(false);
                            if (treeScript)
                            {
                                shown = BuildLivePage();
                                publish(shown);
                                await steps!.YieldAsync(ct).ConfigureAwait(false);
                                var loadStop = stop!;
                                try
                                {
                                    tail.ThrowIfCancellationRequested();
                                    lateSession?.Session.FireDomContentLoaded();
                                    HtmlFocus.RunAutofocus(doc);
                                    NavigationTargets.ScrollToFragment(doc, windowState.History.Reload(), layoutHost);
                                    await FetchInjectedAndBackgroundsAsync(fetchSheets: false, tail, task => steps.WaitOutsideAsync(task, tail)).ConfigureAwait(false);
                                    // Input after first paint can start a window and queue load-delaying work.
                                    if (lateSession is not null)
                                    {
                                        var fonts = new UsedFontFaceLoads(fontFaceFetcher, webFonts, doc, layoutHost);
                                        await FireLoadInTurnsAsync(lateSession, steps, fonts, loadStop, tail).ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        loadStop.LoadFiring();
                                        doc.UpdateReadiness(DocumentReadyState.Complete);
                                    }
                                }
                                catch (OperationCanceledException) when (loadStop.IsLoadStopped && !ct.IsCancellationRequested)
                                {
                                    liveImages.CancelInFlight();
                                    lateSession?.Links.CancelInFlight();
                                    lateSession?.Session.AbortDocumentFetches();
                                    doc.UpdateReadiness(DocumentReadyState.Complete);
                                }

                                return Result<LaidOutPage, RenderError>.Ok(shown);
                            }

                            HtmlFocus.RunAutofocus(doc);
                            NavigationTargets.ScrollToFragment(doc, windowState.History.Reload(), layoutHost);
                            stop!.Attach(liveImages.CancelInFlight, () => doc.UpdateReadiness(DocumentReadyState.Complete));
                            await LoadImagesWithoutRealmAsync(liveImages, layoutHost, viewport.Height, WaitForImagesAsync).ConfigureAwait(false);
                            await FetchInjectedAndBackgroundsAsync(fetchSheets: false, tail, WaitForImagesAsync).ConfigureAwait(false);
                            doc.UpdateReadiness(DocumentReadyState.Complete);
                            return Result<LaidOutPage, RenderError>.Ok(shown ?? BuildLivePage());
                        }
                        catch (OperationCanceledException) when (shown is not null && stop!.IsLoadStopped && !ct.IsCancellationRequested)
                        {
                            stop.Apply();
                            return Result<LaidOutPage, RenderError>.Ok(shown);
                        }
                        catch
                        {
                            if (shown is null)
                            {
                                liveImages.Detach();
                            }

                            throw;
                        }
                        finally
                        {
                            stop!.LoadEnded();
                        }
                    }

                    // ---- Non-progressive path: run everything before painting the
                    // single returned page (snapshot semantics / no callback). ----
                    if (hasScripts)
                    {
                        var scriptLayoutHost = new BoxLayoutHost(doc, Prelayout, BuildCascadeOnly, scrollState, images.Frames,
                            () => LoadLayoutInputs(doc, images, webFonts));
                        var canvasHost = EngineCanvasHost.Create(_layout.Services, images, webFonts, doc, client) with { PixelsEndWithRealm = false };
                        canvasPixels = canvasHost.Pixels;
                        await RunScriptsAsync(doc, u, scripts, stylesheets, scriptLayoutHost, new UsedFontFaceLoads(fontFaceFetcher, webFonts, doc, scriptLayoutHost), viewport, options.DeviceScaleFactor, windowState, canvasHost, AttachImages(images, stylesheets, doc, options, honorLazy: false), fetched.Input, ct).ConfigureAwait(false);
                        DisposeScripts();
                        await FetchInjectedAndBackgroundsAsync(fetchSheets: true, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        DisposeScripts();
                        await LinkResourceLoader.WaitForHeaderPreloadsAsync(client, ct).ConfigureAwait(false);
                        await images
                            .FetchBackgroundsAsync(doc, EnumerateAuthorSheets(doc, stylesheets), options.DeviceScaleFactor, ct)
                            .ConfigureAwait(false);
                    }

                    var page = BuildPage();
                    resourcesHandedToPage = true;
                    return Result<LaidOutPage, RenderError>.Ok(page);
                }
            }
            catch (Exception ex)
            {
                // The ScriptFetcher is never owned by the page; always dispose it.
                DisposeScripts();
                // Resources become the displayed page's once first paint hands
                // them over — don't free them out from under it.
                if (!resourcesHandedToPage)
                {
                    canvasPixels?.End();
                    images.Dispose();
                    stylesheets.Dispose();
                    webFonts.Dispose();
                }

                // A wait on the stop's linked token reports the caller's token when the caller cancelled.
                if (ex is OperationCanceledException)
                {
                    ct.ThrowIfCancellationRequested();
                }

                if (ex is IOException && fetched.Input is { Complete: false })
                {
                    return Result<LaidOutPage, RenderError>.Err(new RenderError(ex.Message));
                }

                throw;
            }
        }
        finally
        {
            if (!resourcesHandedToPage)
            {
                http.Dispose();
            }
        }
    }

    /// <summary>
    /// Re-lays-out an existing <paramref name="page"/> at a new viewport size
    /// (e.g. after a window resize) <em>without</em> re-fetching: the page's
    /// already-parsed <see cref="LaidOutPage.Document"/> and resource resolvers
    /// are reused, only the box tree and cascade are rebuilt against the new
    /// <paramref name="options"/> viewport, colour scheme and device scale. The page's
    /// <c>window.devicePixelRatio</c> becomes the new device scale. Returns a fresh <see cref="LaidOutPage"/>
    /// that owns the shared resources; the caller must show it and dispose the
    /// old one. Synchronous — runs on the caller's thread.
    /// </summary>
    /// <remarks>
    /// This reflows the post-script DOM as it currently stands; it does not
    /// re-run page scripts, fire <c>resize</c> events, or re-evaluate
    /// <c>srcset</c> against the new width. Those need a full navigation.
    /// </remarks>
    public LaidOutPage RelayoutPage(LaidOutPage page, RenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(options);

        StarlingTelemetry.Counter("engine.page_relayout", 1);
        using var _ = StarlingTelemetry.Span("engine", $"relayout {page.Url}");
        Activity.Current?.SetTag("viewport.w", options.Viewport.Width);
        Activity.Current?.SetTag("viewport.h", options.Viewport.Height);

        var viewport = new LayoutSize(options.Viewport.Width, options.Viewport.Height);
        RefreshStyleSheets(page);

        // Reuse the page's persistent StyleEngine and a retained box tree,
        // recomputing only the subtrees this frame's mutations touched. The
        // session sees DOM and viewport changes but not other media features,
        // so any media change starts a new session and a full rebuild.
        page.Document.RecordLayoutMutations = true;
        var media = options.MediaFor(page.Style.MediaContext).ForDocument(page.Document);
        var mediaChanged = media != page.Style.MediaContext;
        if (mediaChanged)
        {
            page.DiscardLayoutSession();
            page.Style.MediaContext = media;
            page.Document.Fonts.Media = media;
            page.Scripting?.SetDevicePixelRatio(options.DeviceScaleFactor);
        }

        // Live frames sample transitions and track selector changes without a DOM mutation.
        var incRoot = page.Scripting is not null
            ? LayoutWithPageStyle(page, viewport, page.Style.AnimationEngine.NowMs)
            : _layout.LayoutDocumentIncremental(page.GetOrCreateLayoutSession(_loggerFactory), page.Document, viewport, page.WebFonts);
        var successor = page.Relayout(incRoot, page.Style, viewport);
        if (mediaChanged)
        {
            AdoptScriptLayout(successor, static () => null);
        }

        return successor;
    }

    /// <summary>Lays out the animation frame at <paramref name="nowMs"/> in the
    /// page's retained box tree: only the elements whose animations move
    /// geometry, or that stopped animating, are built and laid out again. The
    /// other animated elements keep their boxes and paint their styles at the
    /// frame time. Returns <paramref name="page"/> when the tree did not
    /// change, else its successor, which owns the page's resources.</summary>
    internal LaidOutPage LayoutAnimationFrame(LaidOutPage page, double nowMs)
    {
        page.Document.RecordLayoutMutations = true;
        var session = page.GetOrCreateLayoutSession(_loggerFactory);
        var version = session.Version;
        var viewport = new LayoutSize(page.Viewport.Width, page.Viewport.Height);
        var root = _layout.LayoutDocumentIncremental(session, page.Document, viewport, page.WebFonts, nowMs);
        return ReferenceEquals(root, page.Root) && version == session.Version ? page : page.Relayout(root, page.Style, viewport);
    }

    private static HeldLayoutInputs LoadLayoutInputs(Document document, ImageFetcher images, FontFaceRegistry webFonts)
    {
        // Resource loads can change intrinsic sizes without a DOM mutation.
        var (version, time) = Css.Animations.AnimationTimeline.For(document).Animations.ScriptLayoutInputs;
        return new HeldLayoutInputs(version, time, images.Version, webFonts.Version);
    }

    /// <summary>Points script reads of <paramref name="page"/> at its own style engine and viewport, replacing
    /// the load-time callbacks, which captured the load's options.</summary>
    internal void AdoptScriptLayout(LaidOutPage page, Func<double?> nowMs)
        => page.Scripting?.LayoutHost?.AdoptLayout(page.Root, page.Style, _ =>
        {
            RefreshStyleSheets(page);
            return (LayoutWithPageStyle(page, page.Viewport, nowMs()), page.Style);
        }, () =>
        {
            // The event loop can advance the document timeline between host frames.
            var (version, time) = page.Style.AnimationEngine.ScriptLayoutInputs;
            return new HeldLayoutInputs(version, time, page.Images.Version, page.WebFonts.Version);
        }, root => TryRelayoutControlValues(page, root));

    /// <summary>Lays out in place, in the tree under <paramref name="root"/>, the values of the text
    /// controls in <see cref="Document.ControlValueWrites"/>, for a tree that is current except for
    /// those values. A text control's size does not depend on its value, so no other box changes.
    /// Returns false when the page needs a full layout instead: a selector reads a form value, a
    /// written control has a content-sized box, or one cannot be laid out alone. Controls may then
    /// be partly laid out.</summary>
    internal bool TryRelayoutControlValues(LaidOutPage page, Starling.Layout.Box.Box root)
    {
        var writes = page.Document.ControlValueWrites;
        if (writes.Count == 0 || page.Style.ReadsFormValue)
        {
            return false;
        }

        var measurer = page.Services.CreateMeasurer(page.WebFonts);
        using var lifetime = measurer as IDisposable;
        var layout = new Starling.Layout.LayoutEngine(page.Style, measurer, page.Images, _loggerFactory) { ScrollState = page.ScrollState };
        var pending = new Stack<Starling.Layout.Box.Box>();
        pending.Push(root);
        while (pending.TryPop(out var box))
        {
            if (box.Element is { } element && writes.Contains(element))
            {
                if (IsContentSized(box.Style) || !layout.TryRelayoutTextControlValue(box))
                {
                    return false;
                }

                continue;
            }

            foreach (var child in box.Children)
            {
                pending.Push(child);
            }
        }

        return true;

        // [Spec] CSS Sizing 3 §3.2: an intrinsic size keyword sizes the box from its contents.
        static bool IsContentSized(Starling.Css.Cascade.ComputedStyle? style)
        {
            foreach (var property in (ReadOnlySpan<Starling.Css.Properties.PropertyId>)[
                Starling.Css.Properties.PropertyId.Width, Starling.Css.Properties.PropertyId.Height,
                Starling.Css.Properties.PropertyId.MinWidth, Starling.Css.Properties.PropertyId.MinHeight,
                Starling.Css.Properties.PropertyId.MaxWidth, Starling.Css.Properties.PropertyId.MaxHeight])
            {
                if (style?.Get(property) is Starling.Css.Values.CssKeyword { Name: "min-content" or "max-content" or "fit-content" }
                    or Starling.Css.Values.CssFunctionValue { Name: "fit-content" })
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Lays <paramref name="page"/> out with its retained style engine, rebuilding only the boxes
    /// the changes since its last layout reach.</summary>
    internal Starling.Layout.Box.BlockBox LayoutWithPageStyle(LaidOutPage page, LayoutSize viewport, double? nowMs)
    {
        var session = page.GetOrCreateLayoutSession(_loggerFactory);
        if (!ReferenceEquals(session.Style, page.Style))
        {
            page.DiscardLayoutSession();
            session = page.GetOrCreateLayoutSession(_loggerFactory);
        }

        return _layout.LayoutDocumentFrame(session, page.Document, viewport, page.WebFonts, nowMs);
    }

    /// <summary>
    /// Re-paint an already-laid-out page at frame timestamp <paramref name="nowMs"/>.
    /// Ticks the page's animation and transition engines forward, then runs the
    /// painter with the timestamp threaded through the cascade so any in-flight
    /// CSS animations and transitions sample their current value into the
    /// viewport bitmap at the root scroll offset. A frame paints the page's existing box tree when
    /// <see cref="CanPaintExistingTree"/> holds. Otherwise the page's layout
    /// session lays the frame out as a <see cref="PageSession"/> frame does:
    /// only what the frame's animations move is built and laid out again, and
    /// the boxes paint with the frame's styles. Callers typically loop calling
    /// this once per rAF tick.
    /// </summary>
    public Starling.Common.Image.RenderedBitmap RenderFrame(LaidOutPage page, long nowMs)
    {
        ArgumentNullException.ThrowIfNull(page);

        PrepareAnimationFrame(page, nowMs);

        var viewport = new LayoutSize(page.Viewport.Width, page.Viewport.Height);
        var reuse = CanPaintExistingTree(page, nowMs);
        var root = reuse ? page.Root : LayoutWithPageStyle(page, viewport, nowMs);
        var scroll = page.ScrollState.Root;
        Starling.Layout.Rect? clip = scroll.OffsetX == 0 && scroll.OffsetY == 0
            ? null : new(scroll.OffsetX, scroll.OffsetY, viewport.Width, viewport.Height);
        return _layout.Renderer.PaintLaidOut(root, viewport, page.ScrollState, page.Images, page.WebFonts,
            clipViewport: clip, styleOverride: reuse ? null : page.FrameStyleLookup);
    }

    /// <summary>
    /// Paints the page's existing layout to CPU pixels: the viewport-sized
    /// region at the root scroll offset, at <paramref name="scale"/> device
    /// pixels per CSS pixel. The bitmap is the viewport size times the scale,
    /// rounded up. An open select picker paints over the page. The caller owns the bitmap.
    /// <paramref name="editing"/> resolves the selection, any composition and the caret to paint; null paints none
    /// of them. <paramref name="scrollbars"/> says whether the viewport, the scroll containers and the documents of
    /// the page's frames paint scrollbars.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The scale is not finite and positive.</exception>
    public Starling.Common.Image.RenderedBitmap RenderViewport(LaidOutPage page, float scale, ViewportEditing? editing, ScrollbarMode scrollbars)
    {
        using var lease = AcquireViewport(page, scale, editing, scrollbars);
        return Starling.Common.Image.BitmapFrames.TryTake(lease, out var bitmap)
            ? bitmap : lease.ExportAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Paints each printed page of <paramref name="page"/> to CPU pixels at
    /// <paramref name="scale"/> device pixels per CSS pixel. The page's
    /// viewport is the page content box; pages are the viewport-height
    /// slices of the document down to the root box, and viewport-fixed boxes
    /// repeat at the top of every page. The caller owns the bitmaps.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The scale is not finite and positive.</exception>
    public IReadOnlyList<Starling.Common.Image.RenderedBitmap> RenderPrintPages(LaidOutPage page, float scale)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (!float.IsFinite(scale) || scale <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scale), scale, "The device scale must be finite and positive.");
        }

        var viewport = new LayoutSize(page.Viewport.Width, page.Viewport.Height);
        var pageCount = Math.Max(1, (int)Math.Ceiling(page.Root.Frame.Height / viewport.Height));
        var pages = new List<Starling.Common.Image.RenderedBitmap>(pageCount);
        try
        {
            for (var i = 0; i < pageCount; i++)
            {
                var clip = new Starling.Layout.Rect(0, i * viewport.Height, viewport.Width, viewport.Height);
                pages.Add(_layout.Renderer.PaintLaidOut(page.Root, viewport, page.ScrollState, page.Images, page.WebFonts, clipViewport: clip));
            }

            return pages;
        }
        catch
        {
            foreach (var bitmap in pages)
            {
                bitmap.Dispose();
            }

            throw;
        }
    }

    internal Starling.Common.Image.IFrameLease<Starling.Common.Image.BitmapView> AcquireViewport(
        LaidOutPage page, float scale, ViewportEditing? editing, ScrollbarMode scrollbars)
    {
        using var plan = PlanViewport(page, scale, editing, scrollbars);
        return _layout.Services.CreateBitmapDevice().SubmitAsync(plan, null, CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    public RenderPlan PlanViewport(LaidOutPage page, float scale, ViewportEditing? editing, ScrollbarMode scrollbars)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (!float.IsFinite(scale) || scale <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scale), scale, "The device scale must be finite and positive.");
        }

        var scroll = page.ScrollState.Root;
        return _layout.Renderer.PlanViewport(
            page.Root,
            new Starling.Layout.Rect(scroll.OffsetX, scroll.OffsetY, page.Viewport.Width, page.Viewport.Height),
            scale,
            page.Images,
            page.WebFonts,
            page.ScrollState,
            styleOverride: null,
            editing: editing?.Resolve(page),
            paintOrder: null,
            overlay: SelectPickerLayout.Of(page)?.Paint(scroll.OffsetX, scroll.OffsetY),
            scrollbars, null, null);
    }

    /// <summary>
    /// Whether a layout of <paramref name="page"/> at its own viewport and
    /// <paramref name="nowMs"/> would rebuild the tree the page already holds.
    /// Call after <see cref="PrepareAnimationFrame(LaidOutPage, long)"/>, whose event listeners
    /// can mutate the DOM. False after any DOM mutation, late image or web
    /// font, media or interaction context change, and whenever an animation
    /// or transition changes a style at <paramref name="nowMs"/>.
    /// </summary>
    internal static bool CanPaintExistingTree(LaidOutPage page, long nowMs)
        // Order matters: the style check feeds the boxes' styles to the
        // animation compositor, which is only sound while they are current.
        => page.RootIsCurrentStaticLayout
            && !page.Root.NeedsAnchorLayout(page.ScrollState)
            && Starling.Layout.LayoutEngine.StaticTreeHoldsAt(page.Style, page.Document, page.Root, nowMs);

    /// <summary>
    /// Advance the page's animation clock to <paramref name="nowMs"/>,
    /// priming declarative animations if this box tree has not been primed yet,
    /// so a subsequent render samples the animated values. Public so a host's
    /// animation loop can drive the same path used by <see cref="RenderFrame"/>.
    /// Script animations live in the document's persistent animation state, so
    /// there is nothing to re-import here.
    /// </summary>
    public void PrepareAnimationFrame(LaidOutPage page, long nowMs)
        => PrepareAnimationFrame(page, nowMs, advanceClock: true);

    /// <summary>The frame's "update animations and send events" step. A page
    /// session whose event loop already advanced the clock passes
    /// <paramref name="advanceClock"/> false.</summary>
    internal void PrepareAnimationFrame(LaidOutPage page, long nowMs, bool advanceClock)
    {
        ArgumentNullException.ThrowIfNull(page);
        RefreshStyleSheets(page);
        PrimeDeclarativeAnimations(page);
        var timeline = Css.Animations.AnimationTimeline.For(page.Document);
        if (advanceClock)
        {
            timeline.Document.AdvanceClock(Css.WebAnimations.FrameClockSource.Host, nowMs);
        }

        // The events include those queued by the previous frame's style pass.
        // This runs before this frame's style and paint work and never from
        // inside Compose, because listeners mutate the DOM.
        timeline.UpdateAnimationsAndSendEvents();
    }

    // The page's style engine outlives layouts, so a CSSOM edit must reach it
    // before the next frame or capture reads it.
    internal void RefreshStyleSheets(LaidOutPage page)
    {
        if (page.StyleSheetVersion != page.Document.StyleSheetVersion)
        {
            _layout.RefreshAuthorStylesheets(page.Document, page.Style, page.Stylesheets.Resolve);
            page.StyleSheetVersion = page.Document.StyleSheetVersion;
        }
    }

    /// <summary>
    /// Register the page's declarative <c>@keyframes</c> animations into the
    /// document's <see cref="Css.Animations.AnimationEngine"/> from each element's
    /// static <c>animation-*</c> cascade (read off the laid-out box tree).
    /// Without this the engine only learns about declarative animations during a
    /// full <c>RenderWithStyle</c> cascade, so paint-only frames would not start
    /// them. Primed once
    /// per laid-out box tree (rebuilt each layout); a relayout re-primes the new
    /// tree, and <see cref="Css.Animations.AnimationEngine.OnAnimationsCascaded"/>
    /// matches instances by name so playback is preserved.
    /// </summary>
    private void PrimeDeclarativeAnimations(LaidOutPage page)
    {
        var root = page.Root;
        if (_primedTrees.TryGetValue(root, out _))
        {
            return;
        }

        _primedTrees.Add(root, this);
        Css.Cascade.CascadeCache? unsynced = null;
        PrimeBox(root, page.Style, ref unsynced);

        static void PrimeBox(Starling.Layout.Box.Box box, Css.Cascade.StyleEngine styles, ref Css.Cascade.CascadeCache? unsynced)
        {
            if (box.Element is { } el && box.Style is { } style)
            {
                Prime(el, style, styles.AnimationEngine);

                // An inline svg is one replaced box, so its descendants have no boxes.
                if (el.Namespace == Starling.Dom.Svg.SvgElement.SvgNamespace && el.LocalName == "svg" && box.Children.Count == 0)
                {
                    PrimeSvgDescendants(el, styles, Starling.Paint.Svg.InlineSvgScene.For(el.OwnerDocument!), ref unsynced);
                }
            }
            foreach (var child in box.Children)
            {
                PrimeBox(child, styles, ref unsynced);
            }
        }

        // A display: none subtree runs no animations.
        // The scene keeps each shape's style from the layout that built the tree. An element the scene does not
        // draw, such as a title, has none; one cache for the walk computes the ancestors those share only once.
        static void PrimeSvgDescendants(Starling.Dom.Element parent, Css.Cascade.StyleEngine styles,
            Starling.Paint.Svg.InlineSvgScene scene, ref Css.Cascade.CascadeCache? unsynced)
        {
            foreach (var child in parent.Children)
            {
                var style = scene.LastStyle(child) ?? styles.Compute(child, context: null, unsynced ??= new Css.Cascade.CascadeCache());
                if (style.Get(Css.Properties.PropertyId.Display) is Css.Values.CssKeyword { Name: "none" })
                {
                    continue;
                }

                Prime(child, style, styles.AnimationEngine);
                PrimeSvgDescendants(child, styles, scene, ref unsynced);
            }
        }

        static void Prime(Starling.Dom.Element el, Css.Cascade.ComputedStyle style, Css.Animations.AnimationEngine engine)
        {
            var decls = Css.Animations.AnimationCompositor.BuildDeclarations(style);
            if (decls.Count > 0)
            {
                engine.OnAnimationsCascaded(el, decls);
            }
        }
    }

    /// <summary>True when the page has any in-flight animation or transition
    /// (declarative or script). Hosts can use this to decide whether to
    /// keep repainting frames.</summary>
    public bool HasActiveAnimations(LaidOutPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        RefreshStyleSheets(page);
        PrimeDeclarativeAnimations(page);
        return page.Style.AnimationEngine.HasInFlight || page.Style.TransitionEngine.ActiveCount > 0;
    }

    /// <summary>
    /// Repaint <paramref name="page"/> to a PNG at <paramref name="outputPath"/>
    /// for out-of-band capture. Like
    /// <see cref="RenderFrame"/> it ticks the page's animation/transition clocks
    /// to <paramref name="nowMs"/> and repaints the current live DOM, but when
    /// <paramref name="fullPage"/> is set it renders at the full laid-out document
    /// height (clamped) rather than the window viewport, so the whole scroll
    /// extent lands in the image.
    /// </summary>
    public RenderOutcome CaptureToPng(
        LaidOutPage page, string outputPath, long nowMs = 0, bool fullPage = true)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(outputPath);

        using var _ = StarlingTelemetry.Span("engine", $"capture_png {page.Url} -> {outputPath}");

        var height = fullPage
            ? Math.Clamp(Math.Ceiling(page.DocumentHeight), page.Viewport.Height, 30000)
            : page.Viewport.Height;
        var viewport = new LayoutSize(page.Viewport.Width, height);

        PrepareAnimationFrame(page, nowMs);

        // The store rides along only when the capture viewport matches the
        // page layout viewport: a full-page capture lays out at the document
        // height, and letting that pass re-record root geometry would clamp
        // the live root offset against the wrong scrollport. A full-page
        // capture therefore never paints the page's own tree, which was laid
        // out with the store at the window viewport.
        using var bitmap = !fullPage && CanPaintExistingTree(page, nowMs)
            ? _layout.Renderer.PaintLaidOut(page.Root, viewport, page.ScrollState, page.Images, page.WebFonts)
            : _layout.RenderWithStyle(
                page.Document, page.Style, viewport, page.Images, page.WebFonts, nowMs: (double)nowMs,
                scrollState: fullPage ? null : page.ScrollState);

        EnsureOutputDirectory(outputPath);
        bitmap.SaveAsPng(outputPath);

        return new RenderOutcome(outputPath, bitmap.Width, bitmap.Height, DisplayText: string.Empty) { HttpStatus = page.HttpStatus };
    }

    /// <summary>
    /// Stand up the active JS backend session, run every collected script
    /// against the shared <paramref name="document"/>, then drain microtasks and
    /// fire <c>DOMContentLoaded</c> + <c>load</c>. Script errors are logged
    /// through the console sink rather than bubbled — one bad bundle should not
    /// abort the render.
    /// </summary>
    /// <remarks>
    /// The engine keeps script ordering/selection/dedup and the pump-loop shape;
    /// all JS-touching work goes through <see cref="IScriptSession"/>, the seam
    /// to the Starling JS engine. Timers and
    /// <c>requestAnimationFrame</c> ride a backend-owned simulated clock that
    /// <see cref="PumpToQuiescenceAsync"/> advances one
    /// <see cref="IScriptSession.PumpOnce"/> at a time, so chained
    /// <c>setTimeout</c> / rAF bootstrappers settle within a wall-clock budget.
    /// </remarks>
    private async Task RunScriptsAsync(
        Document document, StarlingUrl baseUrl, ScriptFetcher scriptFetcher, StylesheetFetcher stylesheets,
        ILayoutHost? layoutHost, UsedFontFaceLoads fonts, LayoutSize viewport, double devicePixelRatio, WindowState windowState,
        CanvasHost canvasHost, ImageFetcher.LiveImages images, HtmlDocumentInput? input, CancellationToken ct)
    {
        // One span over the whole execution phase — compile + run, the
        // DOMContentLoaded/load events, and the microtask/timer/dynamic-script
        // pumping that follows. On script-heavy pages this is usually the
        // dominant *non-network* cost, and without this span it shows up in
        // traces only as an unattributed gap between fetch_scripts and layout.
        //
        // A one-shot render runs the phases back to back. The interactive path
        // paints between the parser-blocking scripts and the rest of parsing.
        using var span = StarlingTelemetry.Span("engine", "run_scripts");
        Activity.Current?.SetTag("script.count", scriptFetcher.Scripts.Count);
        Activity.Current?.SetTag("script.module_count", ModuleScriptCount(scriptFetcher));

        var session = BeginParserScripts(document, baseUrl, scriptFetcher, stylesheets, layoutHost, viewport, devicePixelRatio, windowState, canvasHost, images, LoopClock.Stepped, workQueued: null, ct);
        try
        {
            await RunParserBlockingScriptsAsync(session, input, windowState.Navigation, steps: null, ct, CancellationToken.None).ConfigureAwait(false);
            await FinishParsingAsync(session, steps: null, ct).ConfigureAwait(false);
            await SettleAndFireLoadAsync(session, SettleMode.Snapshot, fonts, loadStop: null, ct).ConfigureAwait(false);
        }
        finally
        {
            EndScripts(session);
        }
    }

    private const int MaxFontLoadRounds = 4;

    private sealed class EndsAtDispose(Starling.Common.Image.PixelScope scope) : IDisposable
    {
        public void Dispose() => scope.End();
    }

    private ImageFetcher.LiveImages AttachImages(
        ImageFetcher images, StylesheetFetcher stylesheets, Document document, RenderOptions options, bool honorLazy) =>
        images.AttachLive(document,
            new ImageSourceContext(options.Viewport.Width, options.FontSize, options.DeviceScaleFactor, document.Fonts.Media),
            () => EnumerateAuthorSheets(document, stylesheets),
            honorLazy, options.WorkQueued);

    // The images of a live page without a realm, up to its load event: each image that is not lazy, and each lazy
    // one near the initial viewport. No listener can hear their events yet.
    private static async Task LoadImagesWithoutRealmAsync(ImageFetcher.LiveImages images, BoxLayoutHost layout, double viewportHeight, Func<Task, Task> waitForImages)
    {
        static void Fire(Element image, string type) => image.DispatchEvent(new Starling.Dom.Events.Event(type));
        bool Near(Element image) => layout.TryGetBoundingClientRect(image, out var rect)
            && ImageFetcher.LiveImages.IsNear(rect.Top, rect.Bottom, 0, viewportHeight);

        images.Layout = layout;
        images.Pump(Fire, Near);
        while (images.HasPendingWork)
        {
            await waitForImages(images.WhenFetchesSettle()).ConfigureAwait(false);
            images.Pump(Fire, Near);
        }
    }

    // No parser script waits, and the page already owns its links and images.
    private ScriptSession StartLateRealm(
        LateRealmEnvironment environment, Document document, StarlingUrl baseUrl, StarlingHttpClient http, FetchClient client,
        StylesheetFetcher stylesheets, BoxLayoutHost layoutHost, WindowState windowState, ImageFetcher images, FontFaceRegistry webFonts,
        ImageFetcher.LiveImages liveImages, LoopClock clock, Action? workQueued)
    {
        var fetcher = new ScriptFetcher(_loggerFactory, http, client, _scripting.ForWindow(windowState), CancellationToken.None);
        var session = BeginScripts(document, baseUrl, fetcher, stylesheets, layoutHost,
            new LayoutSize(environment.ViewportWidth, environment.ViewportHeight), environment.DevicePixelRatio, windowState,
            EngineCanvasHost.Create(_layout.Services, images, webFonts, document, client), liveImages, environment.FrameMs, clock, workQueued, CancellationToken.None);
        session.Links.AdoptLoadedDocument(document);
        return session;
    }

    // HTML "shared declarative refresh steps" for a live page without a realm: due on the host's frame clock, which
    // starts at zero when the page is shown.
    private static PendingRefresh? InitialRefresh(Document document, NavigationInitiator initiator, SessionHistory history) =>
        DeclarativeRefresh.Of(document) is { } refresh && PendingRefresh(document, initiator, history, refresh, nowMs: 0) is { } pending
            && HtmlMetaElements.TryBeginRefresh(document)
            ? pending
            : null;

    // Due nowMs plus the refresh's delay on the host's frame clock.
    private static PendingRefresh? PendingRefresh(
        Document document, NavigationInitiator initiator, SessionHistory history, DeclarativeRefresh refresh, long nowMs)
    {
        if (refresh.Seconds > (long.MaxValue - nowMs) / 1000
            || (refresh.Url is null ? history.Reload() : document.ResolveUrl(refresh.Url)?.ToString()) is not { } url
            || url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new PendingRefresh(nowMs + refresh.Seconds * 1000, new DocumentNavigationRequest.Load(url, Replace: true) { Initiator = initiator });
    }

    private static Func<Element, bool>? NearInitialViewport(ScriptSession s)
    {
        if (!s.Images.HasDeferred || s.LayoutHost is not { } layout)
        {
            return null;
        }

        return image => layout.TryGetBoundingClientRect(image, out var rect)
            && ImageFetcher.LiveImages.IsNear(rect.Top, rect.Bottom, 0, s.ViewportHeight);
    }

    /// <summary>
    /// Holds the live JS state shared across the critical and deferred script
    /// phases: the realm/VM, the simulated event loop, the dynamic-script runner,
    /// the dedup set, and the JS-owned HTTP client. Created by
    /// <see cref="BeginScripts"/>, torn down by <see cref="EndScripts"/>.
    /// </summary>
    private sealed class ScriptSession
    {
        // The engine-neutral session. Owns the realm, the simulated loop, the
        // dynamic-script runner, and the src/inject hooks — all JS-touching
        // work goes through it.
        public required IScriptSession Session { get; init; }
        public required HashSet<Element> Executed { get; init; }
        public required LinkResourceLoader Links { get; init; }
        public required StarlingHttpClient Http { get; init; }
        public required Document Document { get; init; }
        public required StarlingUrl BaseUrl { get; init; }
        public required ScriptFetcher Fetcher { get; init; }
        public required ImageFetcher.LiveImages Images { get; init; }
        public required ILayoutHost? LayoutHost { get; init; }
        public required double ViewportHeight { get; init; }
        public required Action<Element, string> FireImageEvent { get; init; }
        public int NextParserScript;
        public int ConsoleErrors;
    }

    /// <summary>
    /// Stand up the JS realm, window/timer/rAF bindings, the tree-mutation and
    /// <c>src</c>-set hooks, and the dynamic-script runner — everything needed to
    /// run a page's scripts. The returned session must be torn down with
    /// <see cref="EndScripts"/> (it owns an HTTP client and installed hooks).
    /// </summary>
    private ScriptSession BeginScripts(
        Document document, StarlingUrl baseUrl, ScriptFetcher scriptFetcher, StylesheetFetcher stylesheets,
        ILayoutHost? layoutHost, LayoutSize viewport, double devicePixelRatio, WindowState windowState,
        CanvasHost canvasHost, ImageFetcher.LiveImages images, long? lateStartFrameMs, LoopClock clock, Action? workQueued, CancellationToken ct)
    {
        using var _ = StarlingTelemetry.Span("engine", "begin_scripts");
        images.Layout = layoutHost;
        // A host can supply a separate script-client factory or a document client with other credentials.
        var http = _pageHttpOptions is null ? _httpFactory() : scriptFetcher.CreateRequestScope(_pageHttpOptions) ?? _httpFactory();

        // Stand up the JS backend. The session owns the realm, the simulated
        // loop, the dynamic-script runner, and the src/inject hooks; the engine
        // keeps only script ordering/selection/dedup and the pump-loop shape.
        var inner = _scripting.CreateSession(new ScriptSessionOptions(
            Document: document,
            BaseUrl: baseUrl,
            // The dynamic-script runner + ES module loader inside the backend
            // fetch through the same ScriptFetcher cache + scheme handling the
            // parser batch used, so a bundle requested both ways is fetched once.
            Fetcher: scriptFetcher.FetchSourceAsync,
            Http: http,
            LayoutHost: layoutHost,
            LoggerFactory: _loggerFactory)
        {
            WindowState = windowState,
            ViewportWidth = (int)viewport.Width,
            ViewportHeight = (int)viewport.Height,
            DevicePixelRatio = devicePixelRatio,
            // Same navigation ct that drives the HTTP/pump path: the backend
            // observes it from inside the interpreter so Stop interrupts a
            // synchronous script (e.g. a tight `while(true)` or heavy reflow
            // driven from JS) instead of waiting for it to return.
            AbortToken = ct,
            CanvasHost = canvasHost,
            LateStartFrameMs = lateStartFrameMs,
            Clock = clock,
            WorkQueued = workQueued,
        });

        var session = new ScriptSession
        {
            Session = inner,
            Links = new LinkResourceLoader(stylesheets, scriptFetcher.FetchSourceAsync, http,
                scriptFetcher.Client with { Url = baseUrl, Origin = windowState.Origin }, inner, workQueued, images.InitialFontSize, ct),
            Document = document,
            BaseUrl = baseUrl,
            Fetcher = scriptFetcher,
            Executed = new HashSet<Element>(ReferenceEqualityComparer.Instance),
            Http = http,
            Images = images,
            LayoutHost = layoutHost,
            ViewportHeight = viewport.Height,
            FireImageEvent = (image, type) => inner.DispatchEvent(image, new Starling.Dom.Events.Event(type)),
        };

        // Route the backend console through the dedicated JS console logger,
        // preserving the page's console level so DevTools' ConsolePanel can
        // colour errors red and its level-filter pills match. The in-memory
        // sink is opened down to Debug for this category in AddStarlingTelemetry
        // so console.debug isn't dropped by the default Information floor;
        // console.trace folds into Debug (no trace pill).
        inner.ConsoleSink = (level, message) =>
        {
            var logLevel = level switch
            {
                ConsoleLevel.Error => LogLevel.Error,
                ConsoleLevel.Warn => LogLevel.Warning,
                ConsoleLevel.Debug or ConsoleLevel.Trace => LogLevel.Debug,
                _ => LogLevel.Information,
            };
            _jsConsoleLog.Log(logLevel, "[{Level}] {Message}", level, message);
            if (level == ConsoleLevel.Error)
            {
                session.ConsoleErrors++;
            }
        };

        // Wire the runtime-injection hook: when JS appends a freshly created
        // <script> to the connected DOM, the backend runs it (or, for
        // script-inserted async / external scripts, defers it to the
        // dynamic-script pump) through the same compile+run path.
        var links = session.Links;
        document.NodeConnected = node =>
        {
            if (node is Element element)
            {
                DocumentCsp.MetaInserted(element);
                DocumentReferrers.MetaInserted(element);
                InlineCsp.ElementConnected(element);
            }

            links.OnConnected(node);
            inner.OnScriptElementConnected(node);
        };
        document.ResourceAttributeChanged = (element, name) =>
        {
            DocumentReferrers.MetaAttributeChanged(element, name);
            links.OnAttributeChanged(element, name);
        };
        document.StyleBlockUpdated = links.OnStyleBlockUpdated;
        return session;
    }

    private ScriptSession BeginParserScripts(
        Document document, StarlingUrl baseUrl, ScriptFetcher scriptFetcher, StylesheetFetcher stylesheets,
        ILayoutHost? layoutHost, LayoutSize viewport, double devicePixelRatio, WindowState windowState,
        CanvasHost canvasHost, ImageFetcher.LiveImages images, LoopClock clock, Action? workQueued, CancellationToken ct)
    {
        var session = BeginScripts(document, baseUrl, scriptFetcher, stylesheets, layoutHost, viewport, devicePixelRatio, windowState,
            canvasHost, images, lateStartFrameMs: null, clock, workQueued, ct);
        session.Links.QueueParserLinks(document, scriptFetcher.ParserPreloads);
        scriptFetcher.ParserPreloads = null;
        session.Links.QueueHeaderModules(scriptFetcher.HeaderModules);
        scriptFetcher.HeaderModules = null;
        session.Session.SetDocumentReadiness(DocumentReadyState.Loading);
        return session;
    }

    /// <summary>
    /// The parser-blocking scripts in document order, then readiness <c>interactive</c> (HTML §13.2.7 "the end"
    /// step 2). Each blocking script sees the tree up to its own end tag.
    /// </summary>
    // stopped is cancelled when a stop aborts the parser: no further script runs, and the stop has already set
    // the readiness.
    private async Task RunParserBlockingScriptsAsync(ScriptSession s, HtmlDocumentInput? input, NavigationTiming navigation, LoadTail? steps,
        CancellationToken ct, CancellationToken stopped)
    {
        var markup = Html.DynamicMarkupInsertion.For(s.Document);
        var turns = steps is { HandedBack: true } ? steps : null;
        var fetchToken = stopped.CanBeCanceled ? stopped : ct;
        async Task ApplyParserStylesAsync()
        {
            if (markup.TakeParserStyles() is { Count: > 0 } styles)
            {
                try
                {
                    await WaitForFetchAsync(turns, s.Links.PendingParserStyles(styles), fetchToken).ConfigureAwait(false);
                    // The next parser script can still install preload listeners.
                    s.Links.CompleteFinished(includePreloads: false);
                }
                catch (OperationCanceledException) when (stopped.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    // The stopped document keeps the tree it already parsed.
                }
            }
        }

        while (!stopped.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            if (s.NextParserScript == s.Fetcher.Scripts.Count)
            {
                if (markup.ContinuePageParser(final: input is null or { Complete: true }) is { } next)
                {
                    s.Fetcher.PrepareScript(next, fetchToken);
                    continue;
                }

                if (input is null or { Complete: true })
                {
                    await ApplyParserStylesAsync().ConfigureAwait(false);
                    break;
                }

                if (input.ReadyForPaint)
                {
                    await ApplyParserStylesAsync().ConfigureAwait(false);
                    return;
                }

                try
                {
                    await YieldIfDueAsync(turns, fetchToken).ConfigureAwait(false);
                    await input.ReadAsync(fetchToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopped.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    return;
                }

                if (input.Complete)
                {
                    navigation.FinishResponse();
                }

                continue;
            }

            var script = s.Fetcher.Scripts[s.NextParserScript];
            // A pending body script blocks parsing, not rendering of preceding content.
            if (steps is { HandedBack: false } && script.Disposition == ScriptDisposition.None
                && !script.Loaded.IsCompleted && ScriptElementType.SourceAttribute(script.Element) is not null
                && s.Document.Body?.FirstChild is { } first && first != script.Element)
            {
                await ApplyParserStylesAsync().ConfigureAwait(false);
                return;
            }

            s.NextParserScript++;
            if (script.Kind != ScriptElementKind.ImportMap)
            {
                s.Session.MarkScriptStarted(script.Element);
            }

            if (turns is not null && script.Disposition == ScriptDisposition.None)
            {
                await turns.WaitOutsideAsync(script.Loaded, fetchToken).ConfigureAwait(false);
            }

            if (script.Disposition == ScriptDisposition.None && await script.Loaded.ConfigureAwait(false) is { } loaded)
            {
                await ApplyParserStylesAsync().ConfigureAwait(false);
                if (stopped.IsCancellationRequested)
                {
                    return;
                }

                s.Images.SelectPendingSources();
                ExecuteScript(s, loaded, ct);
                // [HTML] A script that this one wrote blocks the parser until its
                // fetch completes. The event loop runs tasks meanwhile.
                while (markup.IsPageParserBlocked && !stopped.IsCancellationRequested)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!s.Session.PumpOnce())
                    {
                        // A task can arrive from any source before the script does.
                        await Task.WhenAny(s.Session.WhenInsertedScriptsSettle(), Task.Delay(20, ct)).ConfigureAwait(false);
                    }
                }
            }
        }

        if (!stopped.IsCancellationRequested)
        {
            s.Images.SelectPendingSources();
            s.Session.SetDocumentReadiness(DocumentReadyState.Interactive);
        }
    }

    /// <summary>
    /// HTML §13.2.7 "the end" steps 5 and 6, then the wait for the async scripts: the deferred classic scripts and
    /// non-async module scripts in document order, each once its fetch finishes; then <c>DOMContentLoaded</c>;
    /// then every async script as it becomes ready. An async script that is ready while a deferred script is
    /// still loading runs in that gap. Once <c>ct</c> is cancelled, no further step runs. With
    /// <paramref name="steps"/>, each script is a step, and the fetch waits are outside the load's turn.
    /// </summary>
    private async Task FinishParsingAsync(ScriptSession s, LoadTail? steps, CancellationToken ct)
    {
        var pendingAsync = new List<ParserScript>();
        foreach (var script in s.Fetcher.Scripts)
        {
            if (script.Disposition == ScriptDisposition.Async)
            {
                pendingAsync.Add(script);
            }
        }

        foreach (var script in s.Fetcher.Scripts)
        {
            // Deferred scripts that a parser-blocking script wrote joined the list when it ran.
            if (script.Disposition == ScriptDisposition.None)
            {
                await s.Session.RunWrittenDeferredScriptsAsync(script.Element, ct).ConfigureAwait(false);
                await YieldIfDueAsync(steps, ct).ConfigureAwait(false);
                continue;
            }

            if (script.Disposition != ScriptDisposition.Defer)
            {
                continue;
            }

            await RunReadyAsyncScriptsAsync(s, pendingAsync, steps, ct).ConfigureAwait(false);
            while (!script.Loaded.IsCompleted)
            {
                await WaitForFetchAsync(steps, WhenAnyLoaded(script.Loaded, pendingAsync), ct).ConfigureAwait(false);
                await RunReadyAsyncScriptsAsync(s, pendingAsync, steps, ct).ConfigureAwait(false);
            }

            await ExecuteLoadedAsync(s, await script.Loaded.ConfigureAwait(false), ct).ConfigureAwait(false);
            await YieldIfDueAsync(steps, ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        s.Session.FireDomContentLoaded();
        HtmlFocus.RunAutofocus(s.Document);
        await YieldIfDueAsync(steps, ct).ConfigureAwait(false);

        while (pendingAsync.Count > 0)
        {
            await RunReadyAsyncScriptsAsync(s, pendingAsync, steps, ct).ConfigureAwait(false);
            if (pendingAsync.Count > 0)
            {
                await WaitForFetchAsync(steps, WhenAnyLoaded(null, pendingAsync), ct).ConfigureAwait(false);
            }
        }
    }

    private static Task YieldIfDueAsync(LoadTail? steps, CancellationToken ct)
        => steps?.YieldIfDueAsync(ct) ?? Task.CompletedTask;

    private static Task WaitForFetchAsync(LoadTail? steps, Task fetch, CancellationToken ct)
        => steps?.WaitOutsideAsync(fetch, ct) ?? fetch.WaitAsync(ct);

    private static Task<Task> WhenAnyLoaded(Task? first, List<ParserScript> pendingAsync)
    {
        var loads = new List<Task>(pendingAsync.Count + 1);
        if (first is not null)
        {
            loads.Add(first);
        }

        foreach (var script in pendingAsync)
        {
            loads.Add(script.Loaded);
        }

        return Task.WhenAny(loads);
    }

    // Async scripts run in the order their fetches finished; a script still
    // loading stays pending.
    private async Task RunReadyAsyncScriptsAsync(ScriptSession s, List<ParserScript> pendingAsync, LoadTail? steps, CancellationToken ct)
    {
        for (var i = 0; i < pendingAsync.Count;)
        {
            var script = pendingAsync[i];
            if (!script.Loaded.IsCompleted)
            {
                i++;
                continue;
            }

            pendingAsync.RemoveAt(i);
            await ExecuteLoadedAsync(s, await script.Loaded.ConfigureAwait(false), ct).ConfigureAwait(false);
            await YieldIfDueAsync(steps, ct).ConfigureAwait(false);
            i = 0;
        }
    }

    private async Task ExecuteLoadedAsync(ScriptSession s, LoadedScript? script, CancellationToken ct)
    {
        if (script is null)
        {
            return;
        }

        if (script.Kind == LoadedScriptKind.Module)
        {
            await RunModuleScriptAsync(s, script, ct).ConfigureAwait(false);
            return;
        }

        ExecuteScript(s, script, ct);
    }

    /// <summary>
    /// The settle phase after parsing: the async-work pump (fetch/XHR completions, microtasks, simulated
    /// timers/rAF, and src-triggered dynamic scripts), the <c>load</c> event, and a final pump. This is where
    /// analytics/beacon work and lazily-injected scripts settle. Sheets that load handlers add are awaited only
    /// for a <see cref="SettleMode.Snapshot"/>, as a one-shot render needs. A live page loads them in the
    /// background instead.
    /// </summary>
    private async Task SettleAndFireLoadAsync(
        ScriptSession s,
        SettleMode mode,
        UsedFontFaceLoads fonts,
        DocumentStop? loadStop,
        CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Pump in-flight async work AND src-triggered dynamic script fetches,
        // re-pumping after each settles. Sequential bundle loaders chain off
        // `load`, so this loop is what lets bundle #2..N run after #1.
        var clock = new SettleClock(s.Session.ClockMilliseconds, mode);
        var awaitLateSheets = mode == SettleMode.Snapshot;
        await PumpToQuiescenceAsync(s, clock, awaitLinks: true, ct).ConfigureAwait(false);
        if (mode == SettleMode.Snapshot)
        {
            s.Images.StartSnapshotBackgrounds();
        }

        // Parser-inserted frames load on the event loop during the pump, so their
        // documents' style sheets, fonts and images load here, before load.
        var images = s.Images.WhenFetchesSettle();
        await Task.WhenAny(images, Task.Delay(clock.Remaining, ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await PumpToQuiescenceAsync(s, clock, awaitLinks: true, ct).ConfigureAwait(false);
        var tPump1 = sw.ElapsedMilliseconds;

        // load event after subresources have settled, then one more drain pass
        // for listeners that schedule further work.
        ct.ThrowIfCancellationRequested();
        loadStop?.LoadFiring();
        s.Session.SetDocumentReadiness(DocumentReadyState.Complete);
        s.Session.FireLoad();
        clock.LoadFired();
        var tFireLoad = sw.ElapsedMilliseconds;
        await using var requestedFonts = fonts;
        await PumpToQuiescenceAsync(s, clock, awaitLateSheets, ct, requestedFonts).ConfigureAwait(false);

        // Faces of @font-face rules that script added load once text uses
        // them; each load lets script settle its promises and may reveal text
        // in further families. The rounds are bounded because each loads only
        // faces that were still unloaded.
        for (var round = 0; round < MaxFontLoadRounds && !clock.PastDeadline && await fonts.LoadAsync(ct).ConfigureAwait(false); round++)
        {
            await PumpToQuiescenceAsync(s, clock, awaitLateSheets, ct).ConfigureAwait(false);
        }

        StarlingEngineLog.SettleSummary(_log, tPump1, tFireLoad - tPump1, sw.ElapsedMilliseconds - tFireLoad, sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// HTML §13.2.7 "the end" in the turns of <paramref name="steps"/>: <c>load</c> fires in the first
    /// turn in which nothing delays it. The host's calls run the page's event loop between turns. On a
    /// <see cref="LoopClock.Stepped"/> clock, a turn that runs the load to its end settles the page as
    /// <see cref="SettleAndFireLoadAsync"/> does. On a <see cref="LoopClock.Wall"/> clock, which nothing may move
    /// ahead of real time, such a turn fires <c>load</c> at once, and the page settles after it in
    /// <see cref="PageSession.WhenLoadedAsync"/>.
    /// </summary>
    private async Task FireLoadInTurnsAsync(ScriptSession s, LoadTail steps, UsedFontFaceLoads fonts, DocumentStop loadStop, CancellationToken ct)
    {
        while (!steps.RunsToEnd)
        {
            ct.ThrowIfCancellationRequested();
            // A wall clock fires load in this turn, so the imports of <style> sheets must have started and the
            // finished ones completed first: they delay load.
            if (steps.Clock == LoopClock.Wall)
            {
                s.Links.CompleteFinished();
            }

            if (!s.Session.HasPendingLoadDelayingWork && !s.Images.HasPendingWork && !s.Links.DelaysLoad)
            {
                // HTML delays load for each child navigable's document. A frame document can commit after the
                // page's own resource pass, so its style sheets, fonts and images start only here.
                var frames = s.Images.WhenFrameLoadsSettle();
                if (frames.IsCompleted)
                {
                    // The media of a frame document delays load until its first data, and the frame attaches
                    // that media only now.
                    if (!s.Images.HasPendingWork)
                    {
                        break;
                    }

                    await steps.HandBackAsync(ct).ConfigureAwait(false);
                    continue;
                }

                await steps.WaitOutsideAsync(frames, ct).ConfigureAwait(false);
                continue;
            }

            await steps.HandBackAsync(ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        switch (steps.Clock)
        {
            case LoopClock.Stepped when steps.RunsToEnd:
                await SettleAndFireLoadAsync(s, SettleMode.LivePage, fonts, loadStop, ct).ConfigureAwait(false);
                return;
            case LoopClock.Stepped or LoopClock.Wall:
                loadStop.LoadFiring();
                s.Session.SetDocumentReadiness(DocumentReadyState.Complete);
                s.Session.FireLoad();
                await fonts.DisposeAsync().ConfigureAwait(false);
                return;
            default:
                throw new InvalidOperationException($"Unknown loop clock {steps.Clock}.");
        }
    }

    /// <summary>
    /// Detach the tree-mutation / <c>src</c>-set hooks so the document is inert
    /// again, dispose the JS-owned HTTP client, and surface any console-error
    /// count. Safe to call exactly once per <see cref="BeginScripts"/>.
    /// </summary>
    private void EndScripts(ScriptSession s)
    {
        s.Document.NodeConnected = null;
        s.Document.ResourceAttributeChanged = null;
        s.Document.StyleBlockUpdated = null;
        s.Images.Detach();
        s.Links.Stop();
        // Disposing the session detaches the src-set hook so the document is
        // inert again (and releases any backend-held realm state).
        s.Session.Dispose();
        s.Http.Dispose();

        if (s.ConsoleErrors > 0)
        {
            StarlingTelemetry.Counter("engine.script.console_errors", s.ConsoleErrors);
            Activity.Current?.SetTag("script.console_errors", s.ConsoleErrors);
        }
    }

    private static int ModuleScriptCount(ScriptFetcher fetcher)
    {
        var count = 0;
        foreach (var script in fetcher.Scripts)
        {
            if (script.Kind == ScriptElementKind.Module)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>Run a single classic script, or register a single import map,
    /// through the active backend session, deduping on the source
    /// <see cref="Element"/> so a script can never execute twice. Failures are
    /// fail-soft (logged via diagnostics), matching the document-order batch
    /// behaviour.</summary>
    private void ExecuteScript(ScriptSession s, LoadedScript script, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!s.Executed.Add(script.Element))
        {
            return;
        }

        if (script.Kind == LoadedScriptKind.ImportMap)
        {
            // The session registers the map and reports an invalid one itself.
            s.Session.OnScriptElementConnected(script.Element);
            return;
        }

        // HTML §13.2.6.4.8. Keep the insertion point through the load or
        // error event. An unresolvable URL never blocked the parser.
        var markup = Html.DynamicMarkupInsertion.For(s.Document);
        using Html.DynamicMarkupInsertion.ParserScriptScope? parserScript =
            script.Disposition == ScriptDisposition.None && (script.IsInline || script.BaseUrl is not null)
                ? markup.EnterPageParserScript(script.Element, external: false) : null;
        if (script.Kind == LoadedScriptKind.Failed)
        {
            s.Session.DispatchEvent(script.Element, new Starling.Dom.Events.Event("error") { IsTrusted = true });
            return;
        }

        var compile = script.Compile ?? throw new InvalidOperationException("A classic script has no compile.");
        var label = compile.Label;
        try
        {
            using Html.DynamicMarkupInsertion.ExternalScriptScope? external =
                script.IsInline ? null : markup.EnterExternalScript();
            s.Session.RunClassicScript(compile, script.Element, script.MutedErrors);

            StarlingTelemetry.Counter("engine.script.ok", 1);
        }
        catch (ScriptThrow ex)
        {
            StarlingTelemetry.Counter("engine.script.failed", 1);
            // The JS-side stack (when the backend produced one) rides in its own
            // structured field so it stays queryable instead of being mashed into
            // the message. "(no JS stack)" makes a missing stack explicit.
            StarlingEngineLog.UncaughtScriptError(_jsConsoleLog, label, ex.Message,
                string.IsNullOrEmpty(ex.JsStack) ? "(no JS stack)" : ex.JsStack);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StarlingTelemetry.Counter("engine.script.failed", 1);
            StarlingEngineLog.ScriptRunFailure(_jsConsoleLog, label, ex.Message);
        }

        // HTML §4.12.1.1: an external classic script fires load after it runs,
        // even when it threw.
        if (!script.IsInline)
        {
            s.Session.DispatchEvent(script.Element, new Starling.Dom.Events.Event("load") { IsTrusted = true });
        }
    }

    /// <summary>
    /// Evaluate a <c>&lt;script type="module"&gt;</c> as the entry of its own
    /// ES module graph through the active backend session. The backend's module
    /// loader shares one module map across the page so a module imported by two
    /// entry scripts is fetched, linked and evaluated once. Errors are logged
    /// through the console sink (one bad module must not abort the render).
    /// </summary>
    private async Task RunModuleScriptAsync(ScriptSession s, LoadedScript script, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!s.Executed.Add(script.Element))
        {
            return;
        }

        if (script.Kind == LoadedScriptKind.Failed)
        {
            s.Session.DispatchEvent(script.Element, new Starling.Dom.Events.Event("error"));
            return;
        }

        var label = script.IsInline ? "<inline module>" : (script.BaseUrl?.ToString() ?? "<unknown>");
        ModuleScriptBody body = script.IsInline
            ? new ModuleScriptBody.Inline(script.BaseUrl!, script.Source)
            : new ModuleScriptBody.External(script.BaseUrl!, script.Source);
        try
        {
            await s.Session.RunModuleScriptAsync(body, script.Element, ct).ConfigureAwait(false);
            StarlingTelemetry.Counter("engine.module.ok", 1);
        }
        catch (ScriptThrow ex)
        {
            StarlingTelemetry.Counter("engine.module.failed", 1);
            StarlingEngineLog.UncaughtModuleError(_jsConsoleLog, label, ex.Message,
                string.IsNullOrEmpty(ex.JsStack) ? "(no JS stack)" : ex.JsStack);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StarlingTelemetry.Counter("engine.module.failed", 1);
            StarlingEngineLog.ModuleRunFailure(_jsConsoleLog, label, ex.Message);
        }
    }

    /// <summary>
    /// Drive the active <see cref="IScriptSession"/> to quiescence on every
    /// front the backend manages — microtask/promise jobs, simulated
    /// timers/rAF, and src-triggered dynamic scripts — by repeatedly calling
    /// <see cref="IScriptSession.PumpOnce"/>. Pending host requests keep the
    /// pump alive until their completion jobs have been queued and drained.
    /// With no pending work, settle without a fixed idle delay. The deadline
    /// of <paramref name="clock"/>, shared by every pass of the load, lets
    /// sequential network bundle chains finish without hanging a stuck page.
    /// Repeating timers, timer chains and self-rescheduling rAF loops never
    /// report idle. <paramref name="clock"/> bounds how far they move the
    /// simulated clock before the page is handed to the live phase.
    /// </summary>
    private async Task PumpToQuiescenceAsync(ScriptSession s, SettleClock clock, bool awaitLinks, CancellationToken ct,
        UsedFontFaceLoads? fontsToWarm = null)
    {
        var iters = 0;
        long? lastLazyCheck = null;

        while (!clock.PastDeadline)
        {
            ct.ThrowIfCancellationRequested();
            iters++;

            // Link loads complete before the clock advances, for the reason
            // dynamic scripts do: a chunk loader's watchdog timer must not win
            // against the network. Without awaitLinks only the loads that
            // already finished complete, and the rest stay in the background.
            if (awaitLinks ? await s.Links.DrainAsync(ct, clock.AfterLoad).ConfigureAwait(false) : s.Links.CompleteFinished())
            {
                continue;
            }

            // Drain image events each turn. Group lazy geometry reads within a clock
            // step, but check again before waiting or handing the page to the host.
            var now = s.Session.ClockMilliseconds;
            var checkLazy = lastLazyCheck != now;
            lastLazyCheck = now;
            if (s.Images.Pump(s.FireImageEvent, checkLazy ? NearInitialViewport(s) : null))
            {
                continue;
            }

            if (s.Session.OnlyClockWorkPending)
            {
                if (!clock.WaitsFor(s.Session, s.Images.HasStreamingMedia || s.Links.HasPendingFetches) && !s.Images.HasPendingWork)
                {
                    // A pending preload does not delay load. Avoid advancing
                    // through timers before the window can receive that event.
                    if (!clock.MayFreeRun || !clock.AfterLoad && s.Links.HasPendingFetches)
                    {
                        if (!checkLazy && s.Images.ResumeLazy(NearInitialViewport(s)))
                        {
                            continue;
                        }

                        StarlingEngineLog.PumpSettled(_log, clock.ElapsedMs, iters, clock.FreeRunMs, "clockBudget");
                        return;
                    }

                    var before = s.Session.ClockMilliseconds;
                    s.Session.PumpOnce();
                    clock.FreeRunMs += s.Session.ClockMilliseconds - before;
                    continue;
                }

                // A network wait is real time: the clock follows it rather than
                // racing ahead, so page timeouts do not fire before the response.
                if (clock.WaitAdvanceMs(s.Session.ClockMilliseconds) >= 0)
                {
                    if (!checkLazy && s.Images.ResumeLazy(NearInitialViewport(s)))
                    {
                        continue;
                    }

                    fontsToWarm?.WarmWhileWaiting(ct);
                    fontsToWarm = null;
                    await s.Session.WaitForPumpAsync(TimeSpan.FromMilliseconds(20), ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    continue;
                }
            }

            if (s.Session.PumpOnce())
            {
                continue;
            }

            if (!checkLazy && s.Images.ResumeLazy(NearInitialViewport(s)))
            {
                continue;
            }

            if (clock.WaitsFor(s.Session, s.Images.HasStreamingMedia || s.Links.HasPendingFetches) || s.Images.HasPendingWork)
            {
                fontsToWarm?.WarmWhileWaiting(ct);
                fontsToWarm = null;
                // A single request can queue a job while another request stays open.
                await s.Session.WaitForPumpAsync(TimeSpan.FromMilliseconds(20), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                continue;
            }

            // A worker may have queued its completion and released its pending
            // count between PumpOnce and the check above. Drain again after
            // observing zero producers so that completion (and any work it
            // starts) cannot be lost at the handoff.
            if (s.Session.PumpOnce())
            {
                continue;
            }

            StarlingEngineLog.PumpSettled(_log, clock.ElapsedMs, iters, clock.FreeRunMs, "quiescent");
            return;
        }

        StarlingEngineLog.PumpCapExceeded(_log, clock.ElapsedMs, iters, clock.FreeRunMs);
    }

    /// <summary>What a load's settle waits for besides the work that delays <c>load</c>.</summary>
    private enum SettleMode
    {
        Unset = 0,

        /// <summary>A page that stays live. As in HTML, <c>load</c> does not wait for <c>fetch</c>,
        /// XMLHttpRequest, sockets, event streams or workers. After <c>load</c> the settle waits for them for at
        /// most <see cref="SettleClock.BackgroundWaitMs"/>, so data a page fetches as it opens is usually there
        /// when the navigation returns. A connection that stays open past that delivers later, as the host pumps
        /// the page.</summary>
        LivePage,

        /// <summary>A one-shot render, which has no later pump: the settle also waits for <c>fetch</c>,
        /// XMLHttpRequest and worker work, and for style sheets that <c>load</c> handlers add, until the
        /// deadline.</summary>
        Snapshot,
    }

    /// <summary>
    /// The clock budget and wall-clock deadline that every settle pass of one load shares, from one start time.
    /// Work that only moves the clock (timers, rAF) may advance it by <see cref="BudgetMs"/>, until a live page
    /// fires <c>load</c> (see <see cref="MayFreeRun"/>). While host work is pending the clock follows real time
    /// instead, so it never leads real time by more than the budget. The
    /// whole settle, before and after <c>load</c>, ends at the deadline however many passes it takes.
    /// </summary>
    private sealed class SettleClock
    {
        private readonly System.Diagnostics.Stopwatch _wall = System.Diagnostics.Stopwatch.StartNew();
        private readonly long _startClockMs;
        private readonly long _deadlineMs;

        private readonly SettleMode _mode;
        private long? _loadFiredMs;
        private long _freeRunAtLoadMs;

        /// <summary>How long a live page's settle waits after <c>load</c> for work that does not delay it.</summary>
        public const long BackgroundWaitMs = 2000;

        public SettleClock(long startClockMs, SettleMode mode)
        {
            _startClockMs = startClockMs;
            _mode = mode;
            // The budget lets snapshots capture entrance timers and animations of
            // ~1–2 s in their final state, and lets a live page's first frame
            // show what its scripts reveal before load.
            BudgetMs = 2000;
            if (int.TryParse(Environment.GetEnvironmentVariable("STARLING_SETTLE_CLOCK_MS"), out var budgetOverride) && budgetOverride > 0)
            {
                BudgetMs = budgetOverride;
            }

            // STARLING_PUMP_MAX_MS lengthens it for content-heavy SPAs whose data requests need longer.
            _deadlineMs = 8000;
            if (int.TryParse(Environment.GetEnvironmentVariable("STARLING_PUMP_MAX_MS"), out var capOverride) && capOverride > 0)
            {
                _deadlineMs = capOverride;
            }
        }

        public long BudgetMs { get; }

        public long FreeRunMs { get; set; }

        public long ElapsedMs => _wall.ElapsedMilliseconds;

        /// <summary>True while work that only moves the clock may advance it without a host wait. A live page
        /// stops running ahead once <c>load</c> has fired: its host then moves the clock frame by frame, so
        /// timers and animations that <c>load</c> listeners start keep to real time. Its clock may still lead
        /// the time since <c>load</c> by one pump step, which runs timers that are already due.</summary>
        public bool MayFreeRun => _mode switch
        {
            SettleMode.LivePage when _loadFiredMs is { } loaded => FreeRunMs < BudgetMs
                && FreeRunMs - _freeRunAtLoadMs <= _wall.ElapsedMilliseconds - loaded,
            SettleMode.LivePage or SettleMode.Snapshot => FreeRunMs < BudgetMs,
            _ => throw new InvalidOperationException($"Unknown settle mode {_mode}."),
        };

        public bool AfterLoad => _loadFiredMs.HasValue;

        public void LoadFired()
        {
            _loadFiredMs = _wall.ElapsedMilliseconds;
            _freeRunAtLoadMs = FreeRunMs;
        }

        /// <summary>True while <paramref name="session"/> has host work this settle waits for.
        /// <paramref name="backgroundLoads"/> includes preloads and streaming media before
        /// <c>canplaythrough</c>. A live page can wait for these after <c>load</c>.</summary>
        public bool WaitsFor(IScriptSession session, bool backgroundLoads) => _mode switch
        {
            SettleMode.LivePage => session.HasPendingLoadDelayingWork
                || (_loadFiredMs is { } loaded && _wall.ElapsedMilliseconds - loaded < BackgroundWaitMs
                    && (session.HasPendingHostAsyncWork || backgroundLoads)),
            SettleMode.Snapshot => session.HasPendingHostAsyncWork,
            _ => throw new InvalidOperationException($"Unknown settle mode {_mode}."),
        };

        public bool PastDeadline => _wall.ElapsedMilliseconds >= _deadlineMs;

        /// <summary>The wall-clock time left before the deadline, at least zero.</summary>
        public TimeSpan Remaining => TimeSpan.FromMilliseconds(Math.Max(0, _deadlineMs - _wall.ElapsedMilliseconds));

        /// <summary>How far advances made during host waits lead real time.</summary>
        public long WaitAdvanceMs(long clockMs) => clockMs - _startClockMs - FreeRunMs - _wall.ElapsedMilliseconds;
    }

    /// <summary>
    /// Yields every author stylesheet visible on the document — inline
    /// <c>&lt;style&gt;</c> blocks (whose base URL is the document base URL) and
    /// every fetched <c>&lt;link rel="stylesheet"&gt;</c> (whose base URL is
    /// the absolute URL it was fetched from). The font-face fetcher needs the
    /// per-sheet base URL so a <c>url("foo.woff2")</c> declared in a remote
    /// CSS resolves against that CSS's origin, not the document's.
    /// </summary>
    /// <summary>The font requests of the text in <paramref name="doc"/>,
    /// from a cascade over its loaded stylesheets.</summary>
    internal Func<IReadOnlyList<FontUse>> FontUsesOf(Document doc, StylesheetFetcher stylesheets, RenderOptions options) =>
        () =>
        {
            using var _ = StarlingTelemetry.Span("engine", "font_uses");
            var style = _layout.BuildStyleEngine(
                doc, options.FontSize, stylesheets.Resolve, options.MediaFor(), webFonts: null);
            return DocumentFontUses.Collect(doc, style);
        };

    // A fragment, autofocus or a resource can need geometry during load. At-rules
    // can start animations or load fonts before the host requests a frame.
    private static bool CanDeferLayout(Document document, string url)
    {
        if (url.Contains('#'))
        {
            return false;
        }

        foreach (var element in document.DescendantElements())
        {
            if (element.LocalName is "link" or "img" or "video" or "audio" or "svg" or "object" or "embed"
                || element.LocalName == "meta" && element.HasAttribute("http-equiv")
                || element.HasAttribute("autofocus") || element.ShadowRoot is not null
                || element.LocalName == "style" && element.ChildText.Contains('@'))
            {
                return false;
            }
        }

        return true;
    }

    private IEnumerable<(StyleSheet Sheet, StarlingUrl? BaseUrl)> EnumerateAuthorSheets(
        Document doc, StylesheetFetcher stylesheets)
    {
        foreach (var styleElement in doc.ElementsByTagName("style"))
        {
            // HTML §4.12.2 — <noscript> content is inert when scripting is
            // enabled (always, in this engine); its fallback CSS must not
            // contribute fonts/backgrounds any more than it contributes rules.
            if (HasNoscriptAncestor(styleElement) || !HtmlStyleElements.IsReady(styleElement))
            {
                continue;
            }

            var source = styleElement.ChildText;
            if (string.IsNullOrWhiteSpace(source) || !InlineStylePolicy.Allows(styleElement, InlineStyleKind.StyleElement, source))
            {
                continue;
            }

            yield return (CssParser.ParseStyleSheet(source, StyleOrigin.Author), doc.BaseUrl);
        }
        foreach (var entry in stylesheets.EnumerateLoaded())
        {
            yield return (entry.Sheet, entry.BaseUrl);
        }
    }

    private static bool HasNoscriptAncestor(Element element)
    {
        for (var p = element.ParentNode; p is not null; p = p.ParentNode)
        {
            if (p is Element { LocalName: "noscript" })
            {
                return true;
            }
        }

        return false;
    }

    private static void EnsureOutputDirectory(string outputPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    /// <summary>The decoder <see cref="HtmlEncodingSniffer"/> selects for a document response.</summary>
    internal static Encoding ResolveEncoding(string? contentType, ReadOnlySpan<byte> body)
        => HtmlEncodingSniffer.DecoderFor(HtmlDecoding.DetermineEncodingName(contentType, body, parentEncoding: null));

    internal static string ExtractDisplayText(Document doc)
    {
        // Prefer the body; fall back to the whole document so single-line input
        // fragments still render.
        var source = (Node?)doc.Body ?? doc;
        var raw = new StringBuilder();
        AppendDisplayText(source, raw);
        return NormalizeDisplayText(raw.ToString());
    }

    private static void AppendDisplayText(Node node, StringBuilder buffer)
    {
        switch (node)
        {
            case Text text:
                buffer.Append(text.Data);
                return;
            // These elements are `display: none` in the UA stylesheet so they
            // contribute no rendered text. `noscript` is hidden when scripting
            // is enabled (WHATWG HTML §15.3.1) — the engine always runs JS, so
            // its contents (parsed as inert raw text) must not surface here.
            case Element { LocalName: "script" or "style" or "head" or "noscript" }:
                return;
        }

        var isBlock = node is Element element && IsTextBoundaryElement(element.LocalName);
        if (isBlock && buffer.Length > 0)
        {
            buffer.Append(' ');
        }

        for (var child = node.FirstChild; child is not null; child = child.NextSibling)
        {
            AppendDisplayText(child, buffer);
        }

        if (isBlock && buffer.Length > 0)
        {
            buffer.Append(' ');
        }
    }

    private static bool IsTextBoundaryElement(string localName) => localName.ToLowerInvariant() switch
    {
        "address" or "article" or "aside" or "blockquote" or "body" or "br"
            or "dd" or "details" or "dialog" or "div" or "dl" or "dt"
            or "figcaption" or "figure" or "footer" or "form" or "h1"
            or "h2" or "h3" or "h4" or "h5" or "h6" or "header"
            or "hr" or "li" or "main" or "nav" or "ol" or "p"
            or "pre" or "section" or "summary" or "table" or "tbody"
            or "td" or "tfoot" or "th" or "thead" or "tr" or "ul" => true,
        _ => false,
    };

    private static string NormalizeDisplayText(string raw)
    {
        if (raw.Length == 0)
        {
            return string.Empty;
        }

        var buf = new StringBuilder(raw.Length);
        var prevWs = false;
        foreach (var ch in raw)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevWs && buf.Length > 0)
                {
                    buf.Append(' ');
                }

                prevWs = true;
            }
            else
            {
                buf.Append(ch);
                prevWs = false;
            }
        }
        return buf.ToString().TrimEnd();
    }
}

/// <summary>Viewport dimensions in whole CSS pixels, independent of the paint backend.</summary>
public readonly record struct ViewportSize(int Width, int Height);

/// <summary>Options for a single engine render: viewport and default font size.</summary>
/// <param name="Viewport">The render viewport size in CSS px.</param>
/// <param name="FontSize">The document's default font size in CSS px.</param>
public sealed record RenderOptions(ViewportSize Viewport, float FontSize = RenderOptions.DefaultFontSize)
{
    /// <summary>The size of <c>font-size: medium</c> in CSS px, as in desktop browsers.</summary>
    public const float DefaultFontSize = 16f;

    internal Func<string, SessionHistory>? HistoryForDocument { get; init; }

    internal string ReplacesClientId { get; init; } = "";

    /// <summary>Receives the navigations to another document that the top-level page starts.</summary>
    internal Action<DocumentNavigationRequest>? NavigationRequested { get; init; }

    /// <summary>The cameras the top-level page may ask for, with the consent prompt that guards them. Null, the
    /// default, offers no device: <c>enumerateDevices()</c> lists nothing and <c>getUserMedia()</c> rejects.</summary>
    public Starling.Common.Media.MediaCaptureHost? MediaCapture { get; init; }

    /// <summary>The authenticator and consent prompt that WebAuthn ceremonies of the page and its permitted
    /// frames may use. Null, the default, offers none: <c>create()</c> and <c>get()</c> wait for their timer.</summary>
    public Starling.Js.Hosting.WebAuthnHost? WebAuthn { get; init; }

    /// <summary>Receives user requests for another tab on the engine thread. Queue the request without
    /// calling back into the session. Null leaves new tabs disabled.</summary>
    public Action<TabNavigation>? OpenTab { get; init; }

    /// <summary>The stop of the top-level document a live load opens, which the host can request. Null makes
    /// the load create its own.</summary>
    internal DocumentStop? Stop { get; init; }

    /// <summary>The turns of a live load after its first frame. The load hands the page over at its first frame and
    /// runs the rest in the turns the host gives. Null runs the whole load before it returns.</summary>
    internal LoadTail? Tail { get; init; }

    /// <summary>The host's visibility, which a new document starts with.</summary>
    internal DocumentVisibilityState Visibility { get; init; }

    /// <summary>True when the host's view does not hold system focus, which a new document starts with.</summary>
    internal bool Unfocused { get; init; }

    /// <summary>The session's keepalive requests, which outlive their documents. Null for a one-shot load.</summary>
    internal Net.Fetch.KeepaliveFetches? Keepalive { get; init; }

    /// <summary>Called from any thread when another thread queues work for a live page, or changes what its load
    /// waits for, so the page's loop runs it. Null for none.</summary>
    internal Action? WorkQueued { get; init; }

    public static RenderOptions Default { get; } = new(new ViewportSize(800, 600));

    /// <summary>
    /// The UA's preferred <c>color-scheme</c>, surfaced to the page through
    /// <c>@media (prefers-color-scheme: …)</c>. The interactive shell binds
    /// this to its light/dark theme toggle so sites with dark-mode rules
    /// re-cascade when the user flips the theme.
    /// </summary>
    public Starling.Css.Media.ColorScheme PreferredColorScheme { get; init; } = Starling.Css.Media.ColorScheme.Light;

    /// <summary>The host's media features, including reduced motion, contrast,
    /// forced colors, pointing devices and hover support. The viewport, device
    /// scale and preferred color scheme come from their render options.</summary>
    public Starling.Css.Media.MediaContext? MediaEnvironment { get; init; }

    /// <summary>
    /// What a top-level <c>file:</c> page may read from script and through CORS
    /// requests. <see cref="LocalFileAccess.PageDirectory"/> lets a saved page
    /// read the files beside it, and so lets a hostile one send them out.
    /// </summary>
    public LocalFileAccess LocalFiles { get; init; } = LocalFileAccess.Strict;

    /// <summary>
    /// Whether page script gets <c>RTCPeerConnection</c>. Denied by default: the
    /// interfaces are absent. Allowing it lets the page send UDP to addresses it
    /// or a remote peer chooses and reveals the machine's local IP addresses.
    /// Frames inherit the top-level setting.
    /// </summary>
    public Net.WebRtc.WebRtcNetworkAccess WebRtc { get; init; }

    /// <summary>
    /// The only site the top-level document may come from, or null for any site. A top-level navigation from the
    /// host or a page fails with <see cref="RenderError.OutsideSite"/> when its URL or a redirect location is of
    /// another site, before any request to it. <c>about:blank</c> stays allowed. A URL with an opaque origin, such
    /// as <c>data:</c> or <c>file:</c>, is outside every site. Frames, subresources and new tabs are not limited.
    /// </summary>
    public Net.Site? TopLevelSite { get; init; }

    /// <summary>The only site from which frames may fetch documents, including redirects. Null allows any
    /// site. Refused frames show an error document. Inline srcdoc and about:blank need no fetch.</summary>
    public Net.Site? FrameSite { get; init; }

    /// <summary>
    /// Roz safety budgets for render-time, memory, and DOM growth limits.
    /// </summary>
    public RenderRozOptions Roz { get; init; } = RenderRozOptions.Default;

    /// <summary>
    /// The user's preferred languages as BCP 47 tags, most preferred first. A <see cref="PageSession"/>
    /// sends them in <c>Accept-Language</c> and reports them as <c>navigator.languages</c>. The session reads
    /// them once, when it is created.
    /// </summary>
    public IReadOnlyList<string> Languages { get; init; } = StarlingHttpClientOptions.DefaultLanguages;

    /// <summary>
    /// Answers every HTTP request of a <see cref="PageSession"/> in place of the network, as
    /// <see cref="StarlingHttpClientOptions.Transport"/> describes. Null uses the network. The session reads
    /// it once, when it is created. A <see cref="StarlingEngine"/> takes its clients from its HTTP factory.
    /// </summary>
    public HttpMessageHandler? HttpTransport { get; init; }

    /// <summary>Where a PageSession keeps automatic HTTP responses across sessions. Defaults to memory only.</summary>
    public HttpCachePersistence HttpCachePersistence { get; init; } = new HttpCachePersistence.InMemory();

    /// <summary>
    /// Where a <see cref="PageSession"/> keeps its Cache API storage, as
    /// <see cref="StarlingEngine.CachePersistence"/> describes. The session reads it once, when it is created.
    /// </summary>
    public CacheStoragePersistence CachePersistence { get; init; } = new CacheStoragePersistence.InMemory();

    /// <summary>
    /// Where a <see cref="PageSession"/> keeps its service worker registrations, as
    /// <see cref="StarlingEngine.ServiceWorkerPersistence"/> describes. The session reads it once, when it is created.
    /// </summary>
    public ServiceWorkerPersistence ServiceWorkerPersistence { get; init; } = new ServiceWorkerPersistence.InMemory();

    /// <summary>PageSession binds these factories before the first navigation. Null uses the default CPU services.</summary>
    public RenderServices? Rendering { get; init; }

    /// <summary>Cookie store for a new <see cref="PageSession"/>. Pass the same store to tabs in one
    /// browser window. Null creates a private store.</summary>
    public Starling.Net.Http.Cookies.CookieJar? Cookies { get; init; }

    /// <summary>
    /// Device pixels per CSS pixel. Layout stays in CSS pixels; scripts read it as
    /// <c>window.devicePixelRatio</c> and page outputs paint at this scale.
    /// </summary>
    public double DeviceScaleFactor { get; init; } = 1;

    /// <summary>These options without the hooks that belong to one top-level document load, for state that
    /// outlives the load, such as the document's frames. A hook captures the load, and through it the outgoing
    /// page.</summary>
    internal RenderOptions WithoutLoadHooks() => this with { HistoryForDocument = null, ReplacesClientId = "", NavigationRequested = null, Stop = null, Tail = null };

    internal Starling.Css.Media.MediaContext MediaFor(LayoutSize viewport) => MediaFor(viewport: viewport, current: null);

    /// <summary>The host's media features for a document or frame viewport.
    /// A retained document keeps its other features when no environment was supplied.</summary>
    internal Starling.Css.Media.MediaContext MediaFor(Starling.Css.Media.MediaContext? current = null, LayoutSize? viewport = null)
        => (MediaEnvironment ?? current ?? Starling.Css.Media.MediaContext.Default) with
        {
            ColorScheme = PreferredColorScheme,
            Resolution = DeviceScaleFactor,
            ViewportWidthPx = viewport?.Width ?? Viewport.Width,
            ViewportHeightPx = viewport?.Height ?? Viewport.Height,
        };
}

public sealed record RenderOutcome(string OutputPath, int Width, int Height, string DisplayText)
{
    /// <summary>The HTTP status of the document's response, or null when the document did not come over HTTP.</summary>
    public required int? HttpStatus { get; init; }
}

public sealed record RenderError(string Message)
{
    /// <summary>The <see cref="RenderRozOptions"/> budget the render went over, or null when it failed for another
    /// reason.</summary>
    public RenderLimitExceeded? LimitExceeded { get; init; }

    /// <summary>Set when the navigation reached a URL outside <see cref="RenderOptions.TopLevelSite"/>, or null when
    /// it failed for another reason. The navigation made no request there.</summary>
    public SiteRefusal? OutsideSite { get; init; }
}

/// <summary>A top-level navigation that <see cref="RenderOptions.TopLevelSite"/> refused.</summary>
public sealed record SiteRefusal
{
    /// <summary>The HTTP(S) navigation a session bound to the URL's site may load instead, or null when the URL has
    /// no site another process could load, such as a <c>data:</c>, <c>file:</c> or <c>blob:</c> URL.</summary>
    public required Net.Fetch.CrossSiteNavigation? Handoff { get; init; }
}

internal static partial class StarlingEngineLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "prelayout trigger: {Trigger}")]
    public static partial void PrelayoutTrigger(ILogger logger, string trigger);

    [LoggerMessage(Level = LogLevel.Information, Message = "prelayout done ({Trigger}): {ElapsedMs} ms")]
    public static partial void PrelayoutDone(ILogger logger, string trigger, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Trace, Message = "  layout host: relayouts={Relayouts}, cached reads={FreshHits}")]
    public static partial void LayoutHostStats(ILogger logger, long relayouts, long freshHits);

    [LoggerMessage(Level = LogLevel.Trace, Message = "  attr mutations: {Mutations}")]
    public static partial void AttrMutations(ILogger logger, string mutations);

    [LoggerMessage(Level = LogLevel.Information, Message = "Wrote {OutputPath} ({Width}x{Height}, text length={TextLength}).")]
    public static partial void RenderComplete(ILogger logger, string outputPath, int width, int height, int textLength);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Message}")]
    public static partial void RenderFailed(ILogger logger, string message);

    [LoggerMessage(Level = LogLevel.Information, Message = "phase: {Phase}@{ElapsedMs}ms ({Bytes} bytes)")]
    public static partial void PhaseTimestamp(ILogger logger, string phase, long elapsedMs, int bytes);

    [LoggerMessage(Level = LogLevel.Information, Message = "phase: {Phase}@{ElapsedMs}ms")]
    public static partial void PhaseDone(ILogger logger, string phase, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "phase: {Phase}@{PageElapsedMs}ms ({PhaseElapsedMs}ms)")]
    public static partial void PhaseElapsed(ILogger logger, string phase, long pageElapsedMs, long phaseElapsedMs);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "run_scripts.critical: {ElapsedMs} ms ({ClassicCount} classic + {ModuleCount} module); " +
                  "layout-host: relayouts={Relayouts}, cached-reads={FreshHits}, cascade-only={CascadeOnlyHits}")]
    public static partial void CriticalScriptsDone(ILogger logger, long elapsedMs, int classicCount, int moduleCount,
        long relayouts, long freshHits, long cascadeOnlyHits);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "post-critical: fetch_styles_fonts={FetchMs}ms, build_page={BuildMs}ms (reused_host_layout={ReusedHost})")]
    public static partial void PostCriticalTiming(ILogger logger, long fetchMs, long buildMs, bool reusedHost);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "settle.summary: pump1={Pump1Ms}ms fireLoad={FireLoadMs}ms pump2={Pump2Ms}ms total={TotalMs}ms")]
    public static partial void SettleSummary(ILogger logger, long pump1Ms, long fireLoadMs, long pump2Ms, long totalMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Uncaught script error ({Label}): {Message}\n{JsStack}")]
    public static partial void UncaughtScriptError(ILogger logger, string label, string message, string jsStack);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Script compile/run failure ({Label}): {Message}")]
    public static partial void ScriptRunFailure(ILogger logger, string label, string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Uncaught module error ({Label}): {Message}\n{JsStack}")]
    public static partial void UncaughtModuleError(ILogger logger, string label, string message, string jsStack);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Module compile/run failure ({Label}): {Message}")]
    public static partial void ModuleRunFailure(ILogger logger, string label, string message);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "pump.settle: {WallMs}ms wall, {Iters} iters, {ClockMs}ms clock budget used, exit={Exit}")]
    public static partial void PumpSettled(ILogger logger, long wallMs, int iters, long clockMs, string exit);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "pump.settle: {WallMs}ms wall, {Iters} iters, {ClockMs}ms clock budget used, exit=cap (rendering current DOM)")]
    public static partial void PumpCapExceeded(ILogger logger, long wallMs, int iters, long clockMs);
}

internal static partial class RozRuntimeLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "{Message}")]
    public static partial void LimitExceeded(ILogger logger, string message);
}
