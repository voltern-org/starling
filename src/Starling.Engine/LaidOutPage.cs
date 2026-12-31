using Microsoft.Extensions.Logging;
using Starling.Css.Cascade;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Incremental;
using Starling.Net;
using Starling.Net.Http;
using Starling.Paint;

namespace Starling.Engine;

/// <summary>
/// A fully laid-out page exposed to interactive shells. Owns the box tree
/// (positions in document-space CSS px), the source DOM, and the resolver
/// objects backing image/stylesheet lookups — disposing the page releases
/// those resources.
/// </summary>
/// <remarks>
/// Interactive callers walk <see cref="Root"/> to render native views, hit-test
/// taps, drive Cmd-F, etc. The headless render path stays on
/// <see cref="StarlingEngine.RenderAsync"/> and goes through the rasterizer.
/// </remarks>
public sealed class LaidOutPage : IDisposable
{
    // Process-wide monotonic source for DisplayListVersion.
    private static int _nextVersion;

    private readonly ImageFetcher _images;
    private readonly StylesheetFetcher _stylesheets;
    private readonly FontFaceRegistry _webFonts;
    // Shared HTTP client backing the fetchers above (one pool / H2 manager / DNS
    // cache for the whole page). The fetchers don't own it, so the page disposes
    // it here — keeping it alive lets late/lazy resource fetches (e.g. images
    // pulled in by a paint host) reuse the page's warm connections. Null for
    // pages whose resources were transferred to a relayout successor.
    private readonly StarlingHttpClient? _http;
    private PageScripting? _scripting;
    // The canvas pixels of a one-shot load. They outlive its realm because the page paints its canvases.
    private readonly Starling.Common.Image.PixelScope? _canvasPixels;
    private LayoutSession? _layoutSession;
    internal readonly record struct PageLayoutResult(BlockBox Root, StyleEngine Style, LayoutInputs? StaticInputs);
    private readonly Lazy<PageLayoutResult> _layout;
    private readonly int _imageVersion;
    private readonly int _webFontVersion;
    private bool _disposed;
    private bool _resourcesTransferred;

    internal LaidOutPage(
        RenderServices services,
        Lazy<PageLayoutResult> layout,
        Document document,
        Size viewport,
        string url,
        string? title,
        ImageFetcher images,
        StylesheetFetcher stylesheets,
        FontFaceRegistry webFonts,
        float? defaultFontSize,
        int? httpStatus,
        StorageArea localStorage,
        StorageArea sessionStorage,
        ConnectionSecurity? security = null,
        StarlingHttpClient? http = null,
        PageScripting? scripting = null,
        Starling.Layout.Scroll.ScrollStateStore? scrollState = null,
        Starling.Common.Image.PixelScope? canvasPixels = null)
    {
        Services = services;
        ScrollState = scrollState ?? new Starling.Layout.Scroll.ScrollStateStore();
        ScrollOffsetLookup = ScrollState.GetOffset;
        StickyShiftLookup = ScrollState.GetStickyShift;
        FrameStyleLookup = FrameStyle;
        _layout = layout;
        Document = document;
        Viewport = viewport;
        Url = url;
        Title = title;
        Security = security;
        HttpStatus = httpStatus;
        LocalStorage = localStorage;
        SessionStorage = sessionStorage;
        _images = images;
        _stylesheets = stylesheets;
        _webFonts = webFonts;
        _http = http;
        _scripting = scripting;
        _canvasPixels = canvasPixels;
        DefaultFontSize = defaultFontSize;
        _imageVersion = images.Version;
        _webFontVersion = webFonts.Version;
        StyleSheetVersion = document.StyleSheetVersion;
        DisplayListVersion = System.Threading.Interlocked.Increment(ref _nextVersion);
    }

    internal bool HasLayout => _layout.IsValueCreated;
    public BlockBox Root => _layout.Value.Root;
    public Document Document { get; }

    // The window's own areas, not a lookup by URL: a document with no storage key has a private area.
    internal StorageArea LocalStorage { get; }
    internal StorageArea SessionStorage { get; }

    /// <summary>True when an image or web font has arrived or gone since <see cref="Root"/> was laid out, which a
    /// layout must take up. A DOM change is not counted.</summary>
    public bool ResourcesChangedSinceLayout => _images.Version != _imageVersion || _webFonts.Version != _webFontVersion;

    private ComputedStyle? FrameStyle(Box box) => FrameStyle(box, Root, Style);

    internal static ComputedStyle? FrameStyle(Box box, BlockBox root, StyleEngine engine)
    {
        // A text box carries its element's style, under any anonymous boxes
        // between them, and animates with it.
        var owner = box;
        while (owner is { Element: null, Parent: { } parent })
        {
            owner = parent;
        }

        // An animation of the source's overflow must not put back the overflow it gave the viewport.
        return owner is { Element: { } element, Style: { } style } && ReferenceEquals(box.Style, style)
            ? root.OverflowPropagation.UsedStyle(element, engine.Compositor.Sample(element, style))
            : box.Style;
    }

    /// <summary>
    /// The one shared scroll store for this document: per-element clamped offsets,
    /// scrollports, and scrollable overflow, refreshed by every layout pass
    /// this page runs. Hosts route wheel input through it and the
    /// bindings read it via <see cref="Starling.Bindings.ILayoutHost"/>.
    /// Owned by the engine session: created with the page and transferred to
    /// relayout successors so offsets survive reflows.
    /// </summary>
    public Starling.Layout.Scroll.ScrollStateStore ScrollState { get; }

    /// <summary>
    /// <see cref="ScrollState"/>'s per-element offset lookup, pre-bound once at
    /// construction in the shape the paint and hit-test paths take
    /// (<c>DisplayListBuilder</c>'s <c>scrollOffsets</c> func,
    /// <c>BoxHitTester.HitTest</c>). Cached so per-frame renders do not
    /// allocate a fresh delegate per present.
    /// </summary>
    public Func<Element, (double X, double Y)> ScrollOffsetLookup { get; }

    /// <summary>
    /// <see cref="ScrollState"/>'s per-element <c>position: sticky</c> paint
    /// shift (<c>GetStickyShift</c>), pre-bound like
    /// <see cref="ScrollOffsetLookup"/> so per-frame renders and hit tests do
    /// not allocate a delegate per present.
    /// </summary>
    public Func<Element, (double X, double Y)> StickyShiftLookup { get; }

    /// <summary>
    /// The style a box paints with at the animation time of the last frame
    /// <see cref="StarlingEngine.RenderFrame"/> prepared: its layout style with
    /// running animations and transitions sampled over it. A frame can paint
    /// a tree rebuilt at that time, so hit tests on <see cref="Root"/> pass
    /// this lookup to meet boxes where that frame painted them.
    /// </summary>
    public Func<Box, ComputedStyle?> FrameStyleLookup { get; }

    /// <summary>
    /// The live context of an interactive page, with or without a script realm yet; null only for a
    /// one-shot render. Owned by the page: disposed in <see cref="Dispose"/> and transferred to a
    /// relayout successor.
    /// </summary>
    public PageScripting? Scripting => _scripting;

    /// <summary>
    /// The persistent incremental-layout session for this page, created lazily on
    /// the first incremental relayout and transferred to relayout successors (so
    /// the retained box tree and its dirty-tracking survive across frames). Null
    /// until incremental layout first runs, or when the feature is off.
    /// </summary>
    internal LayoutSession GetOrCreateLayoutSession(ILoggerFactory loggerFactory)
        => _layoutSession ??= new LayoutSession(Style, _images, loggerFactory) { ScrollState = ScrollState };

    // The session keeps its tree while the viewport and DOM hold, so a change to
    // another media feature must start a new one.
    internal void DiscardLayoutSession() => _layoutSession = null;

    /// <summary>The page's layout session, or null before a relayout made one.</summary>
    internal LayoutSession? LayoutSessionIfAny => _layoutSession;

    /// <summary>Attach the live JS context after construction — used by the
    /// interactive path when the first-paint page is returned unchanged (no
    /// deferred-script DOM mutation), so the already-built page goes live.</summary>
    internal void AttachScripting(PageScripting scripting) => _scripting = scripting;

    /// <summary>
    /// Monotonic version of this page's display list, assigned once at
    /// construction. Every fresh layout is a new <see cref="LaidOutPage"/>, so
    /// re-layout and re-style bump the version while a scroll leaves it stable.
    /// </summary>
    public int DisplayListVersion { get; }

    /// <summary>
    /// The style engine that produced <see cref="Root"/>. Interactive shells
    /// call <c>Style.Compute(element, context)</c> with a hover/focus context
    /// to get an updated <c>ComputedStyle</c> and push the diff onto the
    /// corresponding view — no re-layout needed for cosmetic state changes.
    /// </summary>
    public StyleEngine Style => _layout.Value.Style;

    public Size Viewport { get; }
    public string Url { get; }
    public string? Title { get; }

    /// <summary>
    /// Security context of the main-document fetch (HTTP version, encryption,
    /// certificate) — backs the shell's lock affordance. Null for non-network
    /// documents (file://) or when the fetch didn't record it.
    /// </summary>
    public ConnectionSecurity? Security { get; }

    /// <summary>The HTTP status of the document's response, or null when the document did not come
    /// over HTTP. A page with an error status, such as 404, still shows its body.</summary>
    public int? HttpStatus { get; }

    /// <summary>The initiator of a navigation the user starts from this page: by activating
    /// <paramref name="source"/>, a link or form, or from the page itself when it is null.</summary>
    public Js.Hosting.NavigationInitiator InitiatorFor(Element? source)
    {
        var parsed = Starling.Url.UrlParser.Parse(Url);
        var origin = parsed.IsOk ? Starling.Url.Origin.Of(parsed.Value) : Starling.Url.Origin.NewOpaque();
        var referrer = parsed is { IsOk: true, Value: { IsHttp: true } or { IsHttps: true } } ? parsed.Value : null;
        var policy = source is null ? Js.Hosting.DocumentReferrers.PolicyOf(Document) : Js.Hosting.DocumentReferrers.ForHyperlink(source);
        var url = parsed.IsOk ? parsed.Value : Starling.Url.UrlParser.Parse("about:blank").Value;
        return new Js.Hosting.NavigationInitiator(origin, referrer, policy, UserActivation: true)
        {
            SourceDocument = new WeakReference<Document>(Document),
            Creator = new Js.Hosting.CreatorEnvironment(origin, url, Document.BaseUrl),
        };
    }

    /// <summary>
    /// The full laid-out page height in CSS px — typically taller than the
    /// viewport. The shell sizes its scroll surface to this value.
    /// </summary>
    public double DocumentHeight => Root.Frame.Height;

    /// <summary>Default font size used when the page was first laid out.
    /// Re-paints (e.g. via <see cref="StarlingEngine.RenderFrame"/>) reuse
    /// it so frame-to-frame rasters stay consistent.</summary>
    internal float? DefaultFontSize { get; }

    internal ImageFetcher Images => _images;

    /// <summary>The <see cref="Document.StyleSheetVersion"/> whose author rules
    /// <see cref="Style"/> holds.</summary>
    internal int StyleSheetVersion { get; set; }

    /// <summary>
    /// True while <see cref="Root"/> is the tree a layout of <see cref="Document"/>
    /// at <see cref="Viewport"/> with no frame timestamp would build now.
    /// </summary>
    internal bool RootIsCurrentStaticLayout
        => _layout.Value.StaticInputs is { } inputs
            && inputs == LayoutInputs.Current(Document, _images, _webFonts, Style);

    internal StylesheetFetcher Stylesheets => _stylesheets;
    internal RenderServices Services { get; }
    internal FontFaceRegistry WebFonts => _webFonts;

    /// <summary>
    /// Produces a successor page from a fresh box tree / style engine laid out
    /// over the <em>same</em> <see cref="Document"/> and resource resolvers —
    /// the relayout path used when the viewport changes (window resize) without
    /// a navigation. The already-fetched images, stylesheets, and web fonts are
    /// handed to the successor, so disposing this page afterward leaves them
    /// alone (the successor owns them now). The caller must show the returned
    /// page and dispose this one.
    /// </summary>
    internal LaidOutPage Relayout(BlockBox root, StyleEngine style, Size viewport)
    {
        _resourcesTransferred = true;
        var successor = new LaidOutPage(
            Services, new Lazy<PageLayoutResult>(new PageLayoutResult(root, style, null)), Document, viewport, Url, Title,
            _images, _stylesheets, _webFonts, DefaultFontSize,
            HttpStatus, localStorage: LocalStorage, sessionStorage: SessionStorage, Security, _http, _scripting, ScrollState, _canvasPixels);
        // The incremental session owns the retained tree across reflows, so it
        // rides along to the successor (which now exposes that tree as its Root).
        successor._layoutSession = _layoutSession;
        return successor;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        // A page whose resources were handed to a relayout successor must not
        // release them — they are still in use by that successor. (The live JS
        // context rides along under the same transfer flag.)
        if (_resourcesTransferred)
        {
            return;
        }

        _scripting?.Dispose();
        _canvasPixels?.End();
        _images.Dispose();
        _stylesheets.Dispose();
        _webFonts.Dispose();
        // Disposed last: the fetchers may flush in-flight work on dispose, and
        // they share this client. A relayout successor took ownership instead
        // (transferred above), so this only fires for the terminal page.
        _http?.Dispose();
    }
}
