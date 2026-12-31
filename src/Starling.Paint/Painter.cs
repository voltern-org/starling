using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Common.Diagnostics;
using Starling.Common.Image;
using Starling.Css;
using Starling.Css.Animations;
using Starling.Css.Cascade;
using Starling.Css.Cssom;
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Dom;
using Starling.Layout.Tree;
using Starling.Paint.Backend;
using Starling.Paint.DisplayList;
using LayoutEngineImpl = Starling.Layout.LayoutEngine;
using LayoutRect = Starling.Layout.Rect;
using LayoutSize = Starling.Layout.Size;
using PaintList = Starling.Paint.DisplayList.DisplayList;

namespace Starling.Paint;

/// <summary>
/// Paint façade for the full pipeline: parse → style → layout → display list →
/// raster. CPU paint uses managed ImageSharp.Drawing.
/// </summary>
public sealed class Painter : PageLayout
{
    private readonly FontResolver _fonts;

    // Each paint makes a new backend; the tile and shadow rasters outlive it
    // so repeat frames of unchanged content reuse them.
    private readonly Lazy<PaintCaches> _caches = new(static () => new());

    // A page can time its own paint, so the rasters keyed by value, such as
    // box shadows and gradient tiles, are kept per page: each page has its own
    // font registry. Glyph masks are per page already, as they are keyed by
    // the Font objects of the page's registry. The pages share the budgets.
    private readonly Lazy<ConditionalWeakTable<FontFaceRegistry, PaintCaches>> _pageCaches = new();
    private readonly ILogger _log;

    public Painter(FontResolver? fonts = null, ILoggerFactory? loggerFactory = null)
        : base(fonts, loggerFactory, null)
    {
        _fonts = fonts ?? FontResolver.Default;
        _log = _loggerFactory.CreateLogger<Painter>();
    }

    /// <summary>
    /// Run the full pipeline: build a box tree, lay it out, build a paint
    /// display list, and rasterize it with ImageSharp.Drawing. The caller
    /// supplies a parsed <see cref="Document"/> and the viewport size in CSS
    /// px. Pass an <paramref name="images"/> resolver to render
    /// <c>&lt;img&gt;</c> elements; without one, every <c>&lt;img&gt;</c>
    /// degrades to its <c>alt</c> text.
    /// <paramref name="externalStylesheet"/> supplies parsed CSS for each
    /// <c>&lt;link rel="stylesheet"&gt;</c> element — the painter inserts the
    /// returned sheet at that element's position in document order so the
    /// cascade matches what a browser sees. Without it, only inline
    /// <c>&lt;style&gt;</c> blocks contribute.
    /// </summary>
    public RenderedBitmap RenderDocument(
        Document document,
        LayoutSize viewport,
        float? defaultFontSize = null,
        IImageResolver? images = null,
        Func<Element, StyleSheet?>? externalStylesheet = null,
        FontFaceRegistry? webFonts = null,
        ColorScheme colorScheme = ColorScheme.Light)
        => RenderDocument(document, viewport, defaultFontSize, images, externalStylesheet, webFonts, nowMs: null, colorScheme, resolution: 1);

    /// <summary>
    /// Render at a specific frame timestamp — drives CSS animations and
    /// transitions through the cascade so the produced bitmap reflects the
    /// engine state at <paramref name="nowMs"/>. Callers must Tick the
    /// underlying <see cref="StyleEngine.AnimationEngine"/> and
    /// <see cref="StyleEngine.TransitionEngine"/> to <paramref name="nowMs"/>
    /// before calling this — the painter does not own the engines and so
    /// cannot advance them itself. <c>resolution</c> is the device scale in dppx, which the
    /// <c>resolution</c> media feature reports; overloads without it use 1dppx.
    /// </summary>
    public RenderedBitmap RenderDocument(
        Document document,
        LayoutSize viewport,
        float? defaultFontSize,
        IImageResolver? images,
        Func<Element, StyleSheet?>? externalStylesheet,
        FontFaceRegistry? webFonts,
        double? nowMs,
        ColorScheme colorScheme,
        double resolution,
        LayoutRect? clipViewport = null)
        => RenderDocument(document, viewport, defaultFontSize, images, externalStylesheet, webFonts, nowMs, CreateMediaContext(viewport, colorScheme, resolution), clipViewport);

    /// <summary>Renders the document with the host's media features.</summary>
    public RenderedBitmap RenderDocument(
        Document document,
        LayoutSize viewport,
        float? defaultFontSize,
        IImageResolver? images,
        Func<Element, StyleSheet?>? externalStylesheet,
        FontFaceRegistry? webFonts,
        double? nowMs,
        MediaContext media,
        LayoutRect? clipViewport = null)
    {
        ArgumentNullException.ThrowIfNull(document);

        var (root, _) = LayoutDocumentWithStyle(document, viewport, defaultFontSize, images, externalStylesheet, webFonts, nowMs, media);

        PaintList displayList;
        using (StarlingTelemetry.Span("paint", "display_list"))
        {
            // The rendered bitmap covers the clip viewport when one is given,
            // otherwise the layout viewport — that area is the CSS canvas the
            // root (or body) background propagates onto.
            var canvasRect = clipViewport ?? new LayoutRect(0, 0, viewport.Width, viewport.Height);
            displayList = new DisplayListBuilder().Build(root, clipViewport, styleOverride: null, images: images, scrollOffsets: null, canvasRect);
        }

        return Raster(displayList, viewport, clipViewport, webFonts, 1f);
    }

    /// <summary>Uses ImageSharp CPU unless the caller supplied other render services.</summary>
    public IRenderDevice<BitmapView> CreateBitmapDevice() => Services.CreateBitmapDevice();

    /// <summary>ImageSharp CPU output with transparent black beneath the page's CSS canvas.</summary>
    public IRenderDevice<BitmapView> CreateTransparentBitmapDevice()
        => new BitmapRenderDevice(_fonts, CachesFor, useWebGpu: false) { Transparent = true };

    internal RenderedBitmap Raster(PaintList list, LayoutSize size, LayoutRect? clip, FontFaceRegistry? webFonts, float scale)
    {
        var viewport = clip ?? new LayoutRect(0, 0, size.Width, size.Height);
        using var plan = RenderPlan.Create(list, viewport, scale, webFonts, null, null);
        var selected = PaintBackendSelector.Selected.ToString();
        using var raster = StarlingTelemetry.Span("paint", $"raster:{selected.ToLowerInvariant()}");
        try
        {
            return RenderOwned(PaintBackendSelector.CreateStandaloneDevice(Services, _fonts, CachesFor), plan);
        }
        catch (Exception ex)
        {
            PainterLog.RasterBackendFailed(_log, ex, selected);
            throw;
        }
    }

    private static RenderedBitmap RenderOwned(IRenderDevice<BitmapView> device, RenderPlan plan)
    {
        using var frame = device.SubmitAsync(plan, null, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        return BitmapFrames.TryTake(frame, out var bitmap)
            ? bitmap
            : frame.ExportAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Paint an existing layout to CPU pixels using the page's scroll offsets, at <paramref name="scale"/>
    /// device pixels per CSS pixel, with no scrollbars. The bitmap size is <see cref="CpuViewportPixelSize"/>.
    /// </summary>
    public RenderedBitmap PaintCpuViewport(
        Starling.Layout.Box.BlockBox root,
        LayoutRect viewport,
        float scale,
        IImageResolver? images = null,
        FontFaceRegistry? webFonts = null,
        Starling.Layout.Scroll.ScrollStateStore? scrollState = null)
        => PaintCpuViewport(root, viewport, scale, images, webFonts, scrollState, styleOverride: null, editing: null, paintOrder: null,
            overlay: null, ScrollbarMode.None);

    public RenderedBitmap PaintCpuViewport(
        Starling.Layout.Box.BlockBox root, LayoutRect viewport, float scale, IImageResolver? images,
        FontFaceRegistry? webFonts, Starling.Layout.Scroll.ScrollStateStore? scrollState,
        Func<Starling.Layout.Box.Box, ComputedStyle?>? styleOverride, EditingPaint? editing, RetainedDisplayList? paintOrder,
        IReadOnlyList<DisplayItem>? overlay, ScrollbarMode scrollbars)
    {
        using var plan = PlanViewport(root, viewport, scale, images, webFonts, scrollState,
            styleOverride, editing, paintOrder, overlay, scrollbars, null, null);
        return RenderOwned(CreateBitmapDevice(), plan);
    }

    public RenderPlan PlanViewport(
        Starling.Layout.Box.BlockBox root, LayoutRect viewport, float scale, IImageResolver? images,
        FontFaceRegistry? webFonts, Starling.Layout.Scroll.ScrollStateStore? scrollState,
        LayoutRect? damage, ImageVersion? damageBase)
        => PlanViewport(root, viewport, scale, images, webFonts, scrollState, null, null, null, null,
            ScrollbarMode.None, damage, damageBase);

    /// <summary>A null override for a box preserves its laid-out style. Overrides must preserve geometry.
    /// A null <paramref name="editing"/> draws no selection, composition or caret. A frame with neither
    /// records its paint order in <paramref name="paintOrder"/> for region repaints of the same boxes;
    /// any other frame drops the order there. <paramref name="overlay"/> paints over the whole page, in page
    /// coordinates, as a select's picker does; null paints nothing more. <paramref name="scrollbars"/> set to
    /// <see cref="ScrollbarMode.Overlay"/> paints overlay scrollbars for the scroll containers and the document
    /// scroller of <paramref name="scrollState"/>.</summary>
    public RenderPlan PlanViewport(
        Starling.Layout.Box.BlockBox root, LayoutRect viewport, float scale, IImageResolver? images,
        FontFaceRegistry? webFonts, Starling.Layout.Scroll.ScrollStateStore? scrollState,
        Func<Starling.Layout.Box.Box, ComputedStyle?>? styleOverride, EditingPaint? editing, RetainedDisplayList? paintOrder,
        IReadOnlyList<DisplayItem>? overlay, ScrollbarMode scrollbars, LayoutRect? damage, ImageVersion? damageBase)
    {
        ArgumentNullException.ThrowIfNull(root);
        var bars = OverlayScrollbarState(scrollbars, scrollState);
        PaintList list;
        if (paintOrder is not null && styleOverride is null && editing is null)
        {
            list = new DisplayListBuilder { OverlayScrollbars = bars }.BuildRetained(paintOrder.PaintOrder, root, cull: null, viewport, images,
                scrollOffsets: scrollState is null ? null : scrollState.GetOffset,
                stickyShifts: scrollState is null ? null : scrollState.GetStickyShift);
        }
        else
        {
            paintOrder?.ForgetPaintOrder();
            list = BuildViewport(root, viewport, images, scrollState, styleOverride, editing, bars, transparent: false);
        }

        AddOverlay(list, overlay);
        return RenderPlan.Create(list, viewport, scale, webFonts, damage, damageBase);
    }

    /// <summary>Plans a frame over its embedding element. Different used color
    /// schemes require the embedded document's own opaque canvas.</summary>
    public DocumentImage PlanEmbeddedDocument(
        Starling.Layout.Box.BlockBox root, LayoutRect viewport, float scale, IImageResolver? images,
        FontFaceRegistry? webFonts, Starling.Layout.Scroll.ScrollStateStore? scrollState,
        ScrollbarMode scrollbars, bool embeddingDark)
    {
        ArgumentNullException.ThrowIfNull(root);
        // CSS Color Adjustment 1 §2.4. Both the scene and its raster device
        // must preserve transparency when the schemes match.
        bool transparent = (root.Style?.UsesDarkColorScheme == true) == embeddingDark;
        var list = BuildViewport(root, viewport, images, scrollState, null, null,
            OverlayScrollbarState(scrollbars, scrollState), transparent);
        var plan = RenderPlan.Create(list, viewport, scale, webFonts, null, null);
        return new DocumentImage(plan, transparent ? CreateTransparentBitmapDevice() : CreateBitmapDevice());
    }

    private static PaintList BuildViewport(
        Starling.Layout.Box.BlockBox root, LayoutRect viewport, IImageResolver? images,
        Starling.Layout.Scroll.ScrollStateStore? scrollState, Func<Starling.Layout.Box.Box, ComputedStyle?>? styleOverride,
        EditingPaint? editing, Starling.Layout.Scroll.ScrollStateStore? bars, bool transparent)
        => new DisplayListBuilder { Editing = editing, OverlayScrollbars = bars, TransparentCanvas = transparent }.Build(
            root, viewport, styleOverride, images,
            scrollOffsets: scrollState is null ? null : scrollState.GetOffset,
            canvasRect: viewport,
            stickyShifts: scrollState is null ? null : scrollState.GetStickyShift);

    internal PaintCaches CachesFor(FontFaceRegistry? webFonts)
    {
        if (webFonts is null)
        {
            return _caches.Value;
        }

        var pages = _pageCaches.Value;
        return pages.TryGetValue(webFonts, out var page)
            ? page
            : pages.GetValue(webFonts, _ => new PaintCaches
            {
                BackgroundTiles = _caches.Value.BackgroundTiles,
                BoxShadows = _caches.Value.BoxShadows,
                Glyphs = _caches.Value.Glyphs,
                Partition = new object(),
            });
    }

    internal int BoxShadowRastersForTest => _caches.Value.BoxShadows.Count;

    private static Starling.Layout.Scroll.ScrollStateStore? OverlayScrollbarState(ScrollbarMode scrollbars, Starling.Layout.Scroll.ScrollStateStore? scrollState)
        => scrollbars is ScrollbarMode.Overlay ? scrollState : null;

    private static void AddOverlay(PaintList list, IReadOnlyList<DisplayItem>? overlay)
    {
        if (overlay is null)
        {
            return;
        }

        foreach (var item in overlay)
        {
            list.Add(item);
        }
    }

    /// <summary>Reuses the last animation frame's display list when the changed properties permit it.</summary>
    public RenderPlan PlanViewport(
        RetainedDisplayList displayList, object builtFrom, IReadOnlySet<Element>? changing,
        Starling.Layout.Box.BlockBox root, LayoutRect viewport, float scale, IImageResolver? images,
        FontFaceRegistry? webFonts, Starling.Layout.Scroll.ScrollStateStore? scrollState,
        Func<Starling.Layout.Box.Box, ComputedStyle?> styleOf, ScrollbarMode scrollbars,
        LayoutRect? damage, ImageVersion? damageBase)
    {
        ArgumentNullException.ThrowIfNull(displayList);
        var list = displayList.Frame(builtFrom, changing, root, viewport, styleOf, images,
            scrollOffsets: scrollState is null ? null : scrollState.GetOffset,
            canvasRect: viewport,
            stickyShifts: scrollState is null ? null : scrollState.GetStickyShift,
            overlayScrollbars: OverlayScrollbarState(scrollbars, scrollState));
        return RenderPlan.Create(list, viewport, scale, webFonts, damage, damageBase);
    }

    /// <summary>Width and height in device pixels of a CPU viewport bitmap, without painting.</summary>
    public static (int Width, int Height) CpuViewportPixelSize(double width, double height, float scale)
        => (ImageSharpBackend.DeviceExtent(width, scale), ImageSharpBackend.DeviceExtent(height, scale));

    /// <summary>
    /// Paint an existing box tree without running cascade or layout. With a
    /// <paramref name="scrollState"/>, scroll containers paint at their stored
    /// offsets and sticky boxes at their shifts; null paints everything unscrolled.
    /// <paramref name="styleOverride"/> gives the style a box paints with in
    /// place of its own; null from it, or no function, paints the box's own.
    /// </summary>
    public RenderedBitmap PaintLaidOut(
        Starling.Layout.Box.BlockBox root,
        LayoutSize viewport,
        Starling.Layout.Scroll.ScrollStateStore? scrollState,
        IImageResolver? images = null,
        FontFaceRegistry? webFonts = null,
        LayoutRect? clipViewport = null,
        Func<Starling.Layout.Box.Box, ComputedStyle?>? styleOverride = null)
    {
        ArgumentNullException.ThrowIfNull(root);

        PaintList displayList;
        using (StarlingTelemetry.Span("paint", "display_list"))
        {
            // The rendered bitmap covers the clip viewport when one is given,
            // otherwise the layout viewport — that area is the CSS canvas the
            // root (or body) background propagates onto.
            var canvasRect = clipViewport ?? new LayoutRect(0, 0, viewport.Width, viewport.Height);
            displayList = new DisplayListBuilder().Build(
                root, clipViewport, styleOverride, images: images,
                scrollOffsets: scrollState is null ? null : scrollState.GetOffset, canvasRect,
                stickyShifts: scrollState is null ? null : scrollState.GetStickyShift);
        }

        return Raster(displayList, viewport, clipViewport, webFonts, 1f);
    }

    /// <summary>
    /// Rasterize a display list the caller built itself, with no document,
    /// cascade or layout. <paramref name="size"/> is in CSS pixels; the bitmap
    /// is <paramref name="scale"/> times larger and starts opaque white.
    /// </summary>
    public RenderedBitmap PaintDisplayList(PaintList displayList, LayoutSize size, float scale)
        => Raster(displayList, size, null, null, scale);
}

/// <summary>Style and layout share the page's text and canvas services before it needs a frame.</summary>
public class PageLayout
{
    private protected readonly ILoggerFactory _loggerFactory;
    private readonly Lazy<Painter> _renderer;

    public PageLayout(FontResolver? fonts, ILoggerFactory? loggerFactory, RenderServices? services)
    {
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        Services = services ?? RenderServices.Default(fonts ?? FontResolver.Default, registry => Renderer.CachesFor(registry));
        _renderer = this is Painter painter
            ? new(painter)
            : new(() => new Painter(fonts, _loggerFactory) { Services = Services });
    }

    public RenderServices Services { get; init; }
    public Painter Renderer => _renderer.Value;

    /// <summary>The persistent animation timeline survives style rebuilds.</summary>
    public AnimationTimeline GetAnimationTimeline(Document document) => AnimationTimeline.For(document);

    /// <summary>
    /// Run cascade + layout without rasterizing. Returns the laid-out box tree
    /// for callers that want to walk it themselves — interactive shells (a real
    /// browser frame) consume this so taps, selection, and Cmd-F can resolve
    /// against structure instead of pixels.
    /// </summary>
    public Starling.Layout.Box.BlockBox LayoutDocument(
        Document document,
        LayoutSize viewport,
        float? defaultFontSize = null,
        IImageResolver? images = null,
        Func<Element, StyleSheet?>? externalStylesheet = null,
        FontFaceRegistry? webFonts = null,
        ColorScheme colorScheme = ColorScheme.Light)
        => LayoutDocument(document, viewport, defaultFontSize, images, externalStylesheet, webFonts, nowMs: null, colorScheme, resolution: 1);

    /// <summary>Layout at a frame timestamp — see the matching RenderDocument
    /// overload for semantics.</summary>
    public Starling.Layout.Box.BlockBox LayoutDocument(
        Document document,
        LayoutSize viewport,
        float? defaultFontSize,
        IImageResolver? images,
        Func<Element, StyleSheet?>? externalStylesheet,
        FontFaceRegistry? webFonts,
        double? nowMs,
        ColorScheme colorScheme,
        double resolution)
    {
        var (root, _) = LayoutDocumentWithStyle(document, viewport, defaultFontSize, images, externalStylesheet, webFonts, nowMs, colorScheme, resolution);
        return root;
    }

    /// <summary>
    /// Same as <see cref="LayoutDocument(Document, LayoutSize, float?, IImageResolver?, Func{Element, StyleSheet?}?, FontFaceRegistry?, ColorScheme)"/> but also returns the
    /// <see cref="StyleEngine"/> used for the cascade, so interactive callers
    /// can recompute styles for individual elements when state changes
    /// (<c>:hover</c>, <c>:focus</c>, <c>:active</c>) without re-running layout.
    /// </summary>
    public (Starling.Layout.Box.BlockBox Root, StyleEngine Style) LayoutDocumentWithStyle(
        Document document,
        LayoutSize viewport,
        float? defaultFontSize = null,
        IImageResolver? images = null,
        Func<Element, StyleSheet?>? externalStylesheet = null,
        FontFaceRegistry? webFonts = null,
        ColorScheme colorScheme = ColorScheme.Light,
        CancellationToken ct = default,
        Starling.Layout.Scroll.ScrollStateStore? scrollState = null)
        => LayoutDocumentWithStyle(document, viewport, defaultFontSize, images, externalStylesheet, webFonts, nowMs: null, colorScheme, resolution: 1, ct, scrollState);

    /// <summary>Layout overload that threads a frame timestamp through the
    /// cascade. See the matching RenderDocument overload for semantics. The
    /// optional <paramref name="ct"/> is observed by the block-layout pass so a
    /// host's Stop signal interrupts a heavy reflow between sibling boxes.</summary>
    public (Starling.Layout.Box.BlockBox Root, StyleEngine Style) LayoutDocumentWithStyle(
        Document document,
        LayoutSize viewport,
        float? defaultFontSize,
        IImageResolver? images,
        Func<Element, StyleSheet?>? externalStylesheet,
        FontFaceRegistry? webFonts,
        double? nowMs,
        ColorScheme colorScheme,
        double resolution,
        CancellationToken ct = default,
        Starling.Layout.Scroll.ScrollStateStore? scrollState = null)
        => LayoutDocumentWithStyle(document, viewport, defaultFontSize, images, externalStylesheet, webFonts, nowMs, CreateMediaContext(viewport, colorScheme, resolution), ct, scrollState);

    /// <summary>Builds the document's layout and cascade with the host's media features.</summary>
    public (Starling.Layout.Box.BlockBox Root, StyleEngine Style) LayoutDocumentWithStyle(
        Document document,
        LayoutSize viewport,
        float? defaultFontSize,
        IImageResolver? images,
        Func<Element, StyleSheet?>? externalStylesheet,
        FontFaceRegistry? webFonts,
        double? nowMs,
        MediaContext media,
        CancellationToken ct = default,
        Starling.Layout.Scroll.ScrollStateStore? scrollState = null)
    {
        ArgumentNullException.ThrowIfNull(document);

        StyleEngine style;
        using (StarlingTelemetry.Span("paint", "style_cascade"))
        {
            style = CreateStyleEngine(document, defaultFontSize, externalStylesheet, _loggerFactory, media);
        }

        // The layout measurer is disposed when this pass ends, but the style
        // engine keeps computing styles for script reads, so the metrics come
        // from the cached measurer for the same fonts.
        style.FontMetrics = MeasurementsFor(webFonts).Metrics;
        var measurer = Services.CreateMeasurer(webFonts);
        try
        {
            // The engine session's per-document scroll store rides along so
            // this pass refreshes scrollports + scrollable overflow and
            // re-clamps stored offsets. Null for
            // callers without a session (one-shot raster paths).
            var layoutEngine = new LayoutEngineImpl(style, measurer, images, _loggerFactory, ct) { ScrollState = scrollState };
            Starling.Layout.Box.BlockBox root;
            using (StarlingTelemetry.Span("paint", "layout"))
            {
                root = layoutEngine.LayoutDocument(document, viewport, nowMs);
            }

            return (root, style);
        }
        finally
        {
            (measurer as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Lay <paramref name="document"/> out for script reads of geometry and
    /// computed style through <paramref name="session"/>, as
    /// <see cref="Starling.Layout.Incremental.LayoutSession.LayoutForScript"/>
    /// describes. A null session, or one whose style engine no longer has the
    /// rules a new engine for the document has, is replaced. Pass the returned
    /// session to the next call; it owns the returned tree, which its next
    /// layout changes in place.
    /// </summary>
    public (Starling.Layout.Box.BlockBox Root, StyleEngine Style, Starling.Layout.Incremental.LayoutSession Session) LayoutDocumentForScript(
        Starling.Layout.Incremental.LayoutSession? session,
        Document document,
        LayoutSize viewport,
        float? defaultFontSize,
        IImageResolver images,
        Func<Element, StyleSheet?>? externalStylesheet,
        FontFaceRegistry? webFonts,
        ColorScheme colorScheme,
        double resolution,
        Starling.Layout.Scroll.ScrollStateStore? scrollState,
        CancellationToken ct)
        => LayoutDocumentForScript(session, document, viewport, defaultFontSize, images, externalStylesheet, webFonts, CreateMediaContext(viewport, colorScheme, resolution), scrollState, ct);

    /// <summary>Updates the script-visible layout under the host's media features.</summary>
    public (Starling.Layout.Box.BlockBox Root, StyleEngine Style, Starling.Layout.Incremental.LayoutSession Session) LayoutDocumentForScript(
        Starling.Layout.Incremental.LayoutSession? session,
        Document document,
        LayoutSize viewport,
        float? defaultFontSize,
        IImageResolver images,
        Func<Element, StyleSheet?>? externalStylesheet,
        FontFaceRegistry? webFonts,
        MediaContext media,
        Starling.Layout.Scroll.ScrollStateStore? scrollState,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(images);

        var fontMetrics = MeasurementsFor(webFonts).Metrics;
        StyleEngine style;
        using (StarlingTelemetry.Span("paint", "style_cascade"))
        {
            // A new engine for an unchanged document would add the sheets
            // the session's engine holds.
            style = session is not null && HoldsDocumentSheets(session.Style, document, defaultFontSize, externalStylesheet, media, fontMetrics)
                ? session.Style
                : CreateStyleEngine(document, defaultFontSize, externalStylesheet, _loggerFactory, media);
        }

        style.FontMetrics = fontMetrics;
        if (session is null
            || (!style.HasRuleInputs(session.Style.CaptureRuleInputs())
                && !session.TryAdoptStyle(style, document)))
        {
            session = new Starling.Layout.Incremental.LayoutSession(style, images, _loggerFactory) { ScrollState = scrollState };
        }

        var measurer = MeasurementsFor(webFonts).Measurer;
        Starling.Layout.Box.BlockBox root;
        using (StarlingTelemetry.Span("paint", "layout"))
        {
            root = session.LayoutForScript(document, viewport, measurer, ct);
        }

        return (root, session.Style, session);
    }

    /// <summary>
    /// Re-layout and paint <paramref name="document"/> using the caller's
    /// pre-built <see cref="StyleEngine"/> at frame timestamp
    /// <paramref name="nowMs"/>. Used by the frame loop so the
    /// <see cref="StyleEngine.AnimationEngine"/> / <see cref="StyleEngine.TransitionEngine"/>
    /// state seeded on a retained engine survives across paints (the
    /// fresh-engine path of <c>Painter.RenderDocument</c>
    /// would reseed every call, restarting animations on each frame).
    /// Callers tick the engines before invoking this.
    /// </summary>
    public RenderedBitmap RenderWithStyle(
        Document document,
        StyleEngine style,
        LayoutSize viewport,
        IImageResolver? images,
        FontFaceRegistry? webFonts,
        double nowMs,
        LayoutRect? clipViewport = null,
        Starling.Layout.Scroll.ScrollStateStore? scrollState = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(style);

        var measurer = Services.CreateMeasurer(webFonts);
        try
        {
            // The page's scroll store rides through the per-frame relayout so
            // scrollports + scrollable overflow stay fresh during pure
            // animation frames, and the display list
            // paints each scroll container's subtree at its stored offset.
            var layoutEngine = new LayoutEngineImpl(style, measurer, images, _loggerFactory) { ScrollState = scrollState };
            Starling.Layout.Box.BlockBox root;
            using (StarlingTelemetry.Span("paint", "layout"))
            {
                root = layoutEngine.LayoutDocument(document, viewport, nowMs);
            }

            PaintList displayList;
            using (StarlingTelemetry.Span("paint", "display_list"))
            {
                var canvasRect = clipViewport ?? new LayoutRect(0, 0, viewport.Width, viewport.Height);
                displayList = new DisplayListBuilder().Build(
                    root, clipViewport, styleOverride: null, images: images,
                    scrollOffsets: scrollState is null ? null : scrollState.GetOffset, canvasRect,
                    stickyShifts: scrollState is null ? null : scrollState.GetStickyShift);
            }

            return Renderer.Raster(displayList, viewport, clipViewport, webFonts, 1f);
        }
        finally
        {
            (measurer as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Lay <paramref name="document"/> out through a persistent
    /// <see cref="Starling.Layout.Incremental.LayoutSession"/>, reusing the
    /// session's retained box tree where the per-frame mutation batch allows and
    /// rebuilding only the changed subtrees. The session owns the tree across
    /// frames. Returns the laid-out root. Used by the engine's incremental
    /// relayout path; falls back internally to a full rebuild when reuse isn't
    /// safe.
    /// </summary>
    public Starling.Layout.Box.BlockBox LayoutDocumentIncremental(
        Starling.Layout.Incremental.LayoutSession session,
        Document document,
        LayoutSize viewport,
        FontFaceRegistry? webFonts,
        double? nowMs = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(document);

        var measurer = MeasurementsFor(webFonts).Measurer;
        using (StarlingTelemetry.Span("paint", "layout.incremental"))
        {
            return session.Layout(document, viewport, measurer, nowMs, ct);
        }
    }

    /// <summary>
    /// Lay <paramref name="document"/> out for a frame through
    /// <paramref name="session"/>'s <see cref="Starling.Layout.Incremental.LayoutSession.LayoutFrame"/>,
    /// which rebuilds only the boxes the changes since its last frame reach.
    /// </summary>
    public Starling.Layout.Box.BlockBox LayoutDocumentFrame(
        Starling.Layout.Incremental.LayoutSession session,
        Document document,
        LayoutSize viewport,
        FontFaceRegistry? webFonts,
        double? nowMs,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(document);

        var measurer = MeasurementsFor(webFonts).Measurer;
        using (StarlingTelemetry.Span("paint", "layout.frame"))
        {
            return session.LayoutFrame(document, viewport, measurer, nowMs, ct);
        }
    }

    // Style engines can keep reading measured lengths after a new font loads.
    // Each provider uses the selector and measurements for its original version.
    // A long-lived painter must not keep a closed page's registry alive.
    private readonly ConditionalWeakTable<FontFaceRegistry, FontMeasurements> _pageMeasurements = new();
    private FontMeasurements? _installedMeasurements;
    private readonly Lock _measurerGate = new();

    private sealed record FontMeasurements(
        int Version, Starling.Layout.Text.ITextMeasurer Measurer, MeasuredFontMetricsProvider Metrics);

    private FontMeasurements MeasurementsFor(FontFaceRegistry? webFonts)
    {
        lock (_measurerGate)
        {
            if (webFonts is null)
            {
                return _installedMeasurements ??= CreateMeasurements(null);
            }

            if (_pageMeasurements.TryGetValue(webFonts, out var cached) && cached.Version == webFonts.Version)
            {
                return cached;
            }

            var current = CreateMeasurements(webFonts);
            _pageMeasurements.AddOrUpdate(webFonts, current);
            return current;
        }
    }

    private FontMeasurements CreateMeasurements(FontFaceRegistry? webFonts)
    {
        var measurer = Services.CreateMeasurer(webFonts);
        return new FontMeasurements(webFonts?.Version ?? 0, measurer, new MeasuredFontMetricsProvider(measurer));
    }

    /// <summary>Build only the cascade — no layout, no display list. Used by
    /// <c>BoxLayoutHost</c> (in <c>Starling.Engine</c>) to answer
    /// <c>getComputedStyle</c> reads for purely-cascaded properties
    /// (<c>visibility</c>, <c>opacity</c>, <c>display</c>, …) without paying the
    /// full layout pass. On google.com this saves ~210 ms — the trace shows
    /// the page's startup script reads <c>getComputedStyle(el).visibility</c>
    /// before any geometry is needed, and the engine previously forced layout
    /// to answer that.</summary>
    public StyleEngine BuildStyleEngine(
        Document document,
        LayoutSize viewport,
        float? defaultFontSize,
        Func<Element, StyleSheet?>? externalStylesheet,
        ColorScheme colorScheme,
        double resolution)
        => BuildStyleEngine(document, defaultFontSize, externalStylesheet, CreateMediaContext(viewport, colorScheme, resolution), webFonts: null);

    /// <summary>Builds the document's cascade with the host's media features. Pass the
    /// <paramref name="webFonts"/> that layout uses, so font-relative lengths resolve
    /// with the same measured metrics as the laid-out styles.</summary>
    public StyleEngine BuildStyleEngine(
        Document document,
        float? defaultFontSize,
        Func<Element, StyleSheet?>? externalStylesheet,
        MediaContext media,
        FontFaceRegistry? webFonts)
    {
        ArgumentNullException.ThrowIfNull(document);
        using (StarlingTelemetry.Span("paint", "style_cascade.standalone"))
        {
            var style = CreateStyleEngine(document, defaultFontSize, externalStylesheet, _loggerFactory, media);
            style.FontMetrics = MeasurementsFor(webFonts).Metrics;
            return style;
        }
    }

    private static bool HoldsDocumentSheets(
        StyleEngine style,
        Document document,
        float? defaultFontSize,
        Func<Element, StyleSheet?>? externalStylesheet,
        MediaContext media,
        Starling.Css.Values.IFontMetricsProvider fontMetrics)
    {
        List<StyleSheet> documentSheets = [];
        if (defaultFontSize is > 0)
        {
            documentSheets.Add(FontSizeSheet(defaultFontSize.Value));
        }

        List<(StyleSheet Sheet, ShadowRoot Scope)> shadowSheets = [];
        AddAuthorStylesheets(document, scope: null, externalStylesheet, (sheet, scope) =>
        {
            if (scope is null)
            {
                documentSheets.Add(sheet);
            }
            else
            {
                shadowSheets.Add((sheet, scope));
            }
        });
        return style.HasSheets(media.ForDocument(document), fontMetrics, documentSheets, shadowSheets);
    }

    /// <summary>The media features a layout of <paramref name="viewport"/> evaluates <c>@media</c> against.</summary>
    public static MediaContext CreateMediaContext(LayoutSize viewport, ColorScheme colorScheme, double resolution) => MediaContext.Default with
    {
        ColorScheme = colorScheme,
        Resolution = resolution,
        ViewportWidthPx = viewport.Width,
        ViewportHeightPx = viewport.Height,
    };

    // The user-stylesheet override is content-addressable by font size.
    // Parse once per distinct size and reuse across layouts so repeated
    // re-layouts during script execution don't re-parse a constant sheet.
    private static StyleSheet FontSizeSheet(float size) => s_userFontSizeSheetCache.GetOrAdd(
        size,
        size => CssParser.ParseStyleSheet(
            FormattableString.Invariant($"html {{ font-size: {size}px; }}"),
            StyleOrigin.User));

    private StyleEngine CreateStyleEngine(
        Document document,
        float? defaultFontSize,
        Func<Element, StyleSheet?>? externalStylesheet,
        ILoggerFactory loggerFactory,
        MediaContext media)
    {
        // Reuse the document's persistent timeline so animation/transition state
        // outlives this (per-layout) StyleEngine.
        var style = new StyleEngine(
            Css.PropertiesValues.CustomPropertyRegistry.For(document),
            includeUserAgentStyleSheet: true,
            loggerFactory: loggerFactory,
            timeline: GetAnimationTimeline(document));
        style.MediaContext = media.ForDocument(document);

        if (defaultFontSize is > 0)
        {
            style.AddStyleSheet(FontSizeSheet(defaultFontSize.Value));
        }

        // Walk the tree in document order so `<style>` and `<link rel=stylesheet>`
        // contribute to the cascade in source order — required by [CSS Cascade
        // 4 §6.3]: tree order is the tiebreaker after origin/importance/specificity.
        AddAuthorStylesheets(document, scope: null, externalStylesheet, (sheet, scope) => AddScoped(style, sheet, scope));

        // An engine can answer style and geometry reads without a full box tree build, so the
        // document takes its set here as well as at layout.
        document.StyleReferencedAttributes = style.ReferencedAttributeNames;

        return style;
    }

    /// <summary>Replaces the author sheets of <paramref name="style"/> with the
    /// document's current ones, after a CSSOM edit.</summary>
    public void RefreshAuthorStylesheets(Document document, StyleEngine style, Func<Element, StyleSheet?>? externalStylesheet)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(style);
        style.ClearAuthorStyleSheets();
        style.MediaContext = style.MediaContext.ForDocument(document);
        AddAuthorStylesheets(document, scope: null, externalStylesheet, (sheet, scope) => AddScoped(style, sheet, scope));
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<float, StyleSheet> s_userFontSizeSheetCache = new();

    // `scope` is the shadow root whose tree holds `node`, or null in the
    // document tree. A sheet applies to the tree of its owner element.
    private static void AddAuthorStylesheets(
        Node node,
        ShadowRoot? scope,
        Func<Element, StyleSheet?>? externalStylesheet,
        Action<StyleSheet, ShadowRoot?> add)
    {
        if (node is Element element)
        {
            // HTML §4.12.2 — with scripting enabled <noscript> content is inert
            // fallback. The engine always has scripting, so a <style>/<link>
            // inside <noscript> must not join the cascade: x.com's no-JS block
            // is `#react-root{display:none!important}` + a white body — applying
            // it blanks the whole app.
            if (element.LocalName == "noscript")
            {
                return;
            }

            if (element.LocalName == "style")
            {
                // The CSSOM sheet is cached per element and source text, and
                // its cascade form carries every CSSOM edit and its media list.
                if (element.Sheet is { } sheet)
                {
                    add(sheet.CascadeSheet, scope);
                }
            }
            else if (element.LocalName == "link" && externalStylesheet is not null)
            {
                var sheet = externalStylesheet(element);
                if (sheet is not null)
                {
                    // A CSSOM sheet carries its own media list.
                    add(element.Sheet is null ? WithMediaAttribute(sheet, element) : sheet, scope);
                }
            }

            if (element.ShadowRoot is { } shadow)
            {
                AddAuthorStylesheets(shadow, shadow, externalStylesheet, add);
            }
        }

        for (var child = node.FirstChild; child is not null; child = child.NextSibling)
        {
            AddAuthorStylesheets(child, scope, externalStylesheet, add);
        }

        // CSSOM §6.1.4: adopted sheets follow the root's other author sheets.
        if (node is Document or ShadowRoot)
        {
            foreach (var adopted in DocumentOrShadowRoot.GetAdoptedStyleSheets(node))
            {
                add(adopted.CascadeSheet, node as ShadowRoot);
            }
        }
    }

    private static readonly ConditionalWeakTable<StyleSheet, StyleSheet> s_mediaSheets = new();

    /// <summary>HTML §4.2.4, §4.2.6: the <c>media</c> attribute of a
    /// <c>&lt;style&gt;</c> or <c>&lt;link&gt;</c> element conditions its
    /// sheet; an absent or empty attribute means all media. The conditioned
    /// copy is cached per sheet, so the cascade keeps reusing its index.</summary>
    private static StyleSheet WithMediaAttribute(StyleSheet sheet, Element owner)
    {
        if (owner.GetAttribute("media") is not { } media || string.IsNullOrWhiteSpace(media))
        {
            return sheet;
        }

        if (s_mediaSheets.TryGetValue(sheet, out var cached) && cached.Media == media)
        {
            return cached;
        }

        var conditioned = sheet with { Media = media };
        s_mediaSheets.AddOrUpdate(sheet, conditioned);
        return conditioned;
    }

    private static void AddScoped(StyleEngine style, StyleSheet sheet, ShadowRoot? scope)
    {
        if (scope is null)
        {
            style.AddStyleSheet(sheet);
        }
        else
        {
            style.AddStyleSheet(sheet, scope);
        }
    }
}

internal static partial class PainterLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "raster backend '{Backend}' failed")]
    public static partial void RasterBackendFailed(ILogger logger, Exception ex, string backend);
}
