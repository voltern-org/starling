using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Starling.Bindings;
using Starling.Js.Hosting;
using Starling.Css.Animations;
using Starling.Css.Cascade;
using Starling.Css.FontLoading;
using Starling.Css.Media;
using Starling.Css.Properties;
using Starling.Css.Selectors;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Css.WebAnimations;
using Starling.Dom;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Compositor;
using Starling.Layout.Incremental;
using Starling.Layout.Position;
using Starling.Layout.Scroll;
using Starling.Layout.Tree;
using Starling.Paint;
using Starling.Paint.Svg;

namespace Starling.Engine;

/// <summary>
/// <see cref="ILayoutHost"/> implementation backed by
/// <c>Painter.LayoutDocumentWithStyle</c>. The engine builds the host against
/// the parsed (pre-script) DOM, hands it to <c>WindowBinding</c>, and the
/// bindings answer rect / offset / computed-style queries from it for the
/// duration of script execution.
/// </summary>
/// <remarks>
/// <para><b>Incremental re-layout:</b> the host tracks the document's
/// <see cref="Document.LayoutInvalidationVersion"/>. Each readback first checks whether a
/// DOM mutation has bumped the version since the last layout; if so it lazily
/// re-runs the cascade + layout via the recompute delegate and rebuilds its
/// element→box index before answering. This makes mutate-then-measure idioms
/// (append sized content, then read <c>getBoundingClientRect</c> /
/// <c>offsetTop</c> on the new node or a following sibling) reflect the
/// post-mutation layout rather than the pre-script snapshot. Layout runs at
/// most once per quiescent batch of mutations because the version only advances
/// on the next mutation.</para>
/// </remarks>
internal sealed class BoxLayoutHost : ILayoutHost
{
    private readonly Dictionary<Element, Box> _indexedElements = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Text, TextBox> _indexedTexts = new(ReferenceEqualityComparer.Instance);
    // The second and later boxes of an element whose inline box splits around
    // a block-level child.
    private readonly Dictionary<Element, List<Box>> _indexedSplits = new(ReferenceEqualityComparer.Instance);
    // The boxes of ::before and ::after, by originating element.
    private readonly Dictionary<(Element Element, PseudoElement Pseudo), Box> _indexedGenerated = [];
    private readonly BoxGeometry _geometry;
    private readonly BoxGeometry _unshiftedGeometry;
    private readonly List<Box> _moved = [];
    private readonly HashSet<Box> _containers = new(ReferenceEqualityComparer.Instance);
    private TransformInputs? _frameTransforms;
    private double? _sampledAt;
    private readonly List<Rect> _fragmentScratch = [];
    private readonly List<int> _sourceIndexScratch = [];
    private readonly List<ViewportRect> _rectScratch = [];
    private readonly Document? _document;
    private readonly StarlingEngine.LiveFrames? _frames;
    private List<FontFace>? _requestedFonts;
    /// <summary>Recompute delegate. The string argument is the trigger reason
    /// — the binding entry that forced layout (e.g. <c>"offsetWidth"</c>,
    /// <c>"getBoundingClientRect"</c>, <c>"getComputedStyle:visibility"</c>).
    /// Engine.cs passes this through to <c>Activity.Current?.SetTag</c> on the
    /// <c>engine.prelayout_for_js</c> span so the trace identifies the
    /// forced-reflow culprit without needing to dump the script source.</summary>
    private Func<string?, (BlockBox Root, StyleEngine Style)>? _relayout;

    /// <summary>Optional lightweight delegate that builds only the cascade
    /// (no layout). When set, <see cref="GetComputedProperty"/> uses it for
    /// purely-cascaded properties (visibility/opacity/display/…) instead of
    /// forcing a full layout via <see cref="_relayout"/>. Cheap: ~21 ms on
    /// google.com vs ~400 ms for the layout pass that the visibility read
    /// used to drag in.</summary>
    private Func<StyleEngine>? _cascadeOnlyBuilder;

    /// <summary>The engine session's per-document scroll store.
    /// Layout passes triggered through this
    /// host refresh it (the recompute delegate threads it into
    /// <c>Painter.LayoutDocumentWithStyle</c>), and the scroll-metric reads
    /// below answer from it. Null when the owner has no store (legacy static
    /// snapshots) — reads then report "not a scroll container".</summary>
    private readonly Starling.Layout.Scroll.ScrollStateStore? _scrollState;

    private BlockBox? _root;
    private StyleEngine? _style;
    private int _laidOutVersion;
    // Lays out in place the text control values written since the held layout; null for a host that
    // always lays out again. With the document's LayoutVersionOutsideControlValues when the held
    // layout was made.
    private Func<BlockBox, bool>? _relayoutValues;
    private int _laidOutOutsideValues;
    // The inputs besides the DOM that the held layout read.
    private Func<HeldLayoutInputs>? _heldInputs;
    private HeldLayoutInputs _laidOutInputs;
    // The frame inputs that the held cascade read. A cascade built without a layout reads them too.
    private FrameLayoutInputs _cascadeFrameInputs;
    // Counts layouts and animation samples that can move an observer target.
    private int _layoutGeneration;
    private bool _laidOut;
    /// <summary>Document mutation version the current <see cref="_style"/>
    /// reflects. May equal <see cref="_laidOutVersion"/> (cascade built as a
    /// side effect of a layout) or be a newer version when only a cascade-only
    /// rebuild happened since the last layout. -1 means no cascade has been
    /// built yet. Tracked so repeat cascade-only reads inside one script
    /// hit the cache instead of re-running the cascade.</summary>
    private int _cascadeReadyVersion = -1;

    /// <summary>Shared cascade cache that lives alongside the held layout.
    /// Without this, every <see cref="GetComputedProperty"/> call walks the
    /// full ancestor cascade from scratch — on Google's homepage each
    /// <c>getComputedStyle(el).visibility</c> read costs ~200&#160;ms because
    /// it re-cascades a deep ancestor chain. Reset by <see cref="EnsureFresh"/>
    /// when a DOM mutation forces a re-layout.</summary>
    private CascadeCache _cascadeCache = new();

    /// <summary>Diagnostic counters — number of times <see cref="EnsureFresh"/>
    /// actually re-ran layout vs short-circuited via the
    /// <see cref="Document.LayoutInvalidationVersion"/> check. Useful for confirming the
    /// cache is doing its job on a real page: each layout run is ~200 ms on a
    /// medium page, so a count &gt; 1 inside one script means
    /// <see cref="Document.LayoutInvalidationVersion"/> is being bumped mid-execution.</summary>
    public long RelayoutCount;
    /// <summary>Reads that hit the cached layout (no re-run).</summary>
    public long FreshHits;

    /// <summary>
    /// Build a host over an already-computed layout. Without a
    /// <paramref name="document"/>/<paramref name="relayout"/> pair the host is
    /// a static snapshot — DOM mutations are not reflected.
    /// </summary>
    public BoxLayoutHost(BlockBox root, StyleEngine style,
        Document? document = null, Func<string?, (BlockBox Root, StyleEngine Style)>? relayout = null,
        Starling.Layout.Scroll.ScrollStateStore? scrollState = null)
    {
        _scrollState = scrollState;
        _geometry = new BoxGeometry(scrollState, false, FrameStyle);
        _unshiftedGeometry = new BoxGeometry(scrollState, true, FrameStyle);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(style);
        _root = root;
        _style = style;
        _document = document;
        _relayout = relayout;
        _laidOutVersion = document?.LayoutInvalidationVersion ?? 0;
        _laidOut = true;
        if (document is not null)
        {
            HtmlFocus.SetRevealer(document, RevealFocused);
            document.IsLabelFocusRendered = IsLabelFocusRendered;
            document.SvgLengthContext = SvgLengthContext;
            document.ReverseSliderArrow = ReverseSliderArrow;
            document.ResetInputScroll = ResetInputScroll;
        }
    }

    /// <summary>
    /// Build a host that <b>defers</b> its first layout until a script actually
    /// reads geometry or computed style. Pages whose scripts never touch layout
    /// (analytics beacons, feature-detection, etc.) skip the pre-script layout
    /// pass entirely — the only layout that runs is the final render pass. The
    /// first geometry/computed-style read triggers the <paramref name="relayout"/>
    /// delegate; subsequent reads reuse it until a DOM mutation bumps the
    /// document's <see cref="Document.LayoutInvalidationVersion"/>.
    /// </summary>
    /// <remarks><paramref name="frames"/> lays out the documents that the document's frame elements show, for
    /// script in their windows; null gives those windows no layout. <paramref name="heldInputs"/> returns the
    /// inputs besides the DOM that <paramref name="relayout"/> reads; defaults to the document timeline.</remarks>
    public BoxLayoutHost(Document document, Func<string?, (BlockBox Root, StyleEngine Style)> relayout,
        Func<StyleEngine>? cascadeOnlyBuilder = null,
        Starling.Layout.Scroll.ScrollStateStore? scrollState = null,
        StarlingEngine.LiveFrames? frames = null,
        Func<HeldLayoutInputs>? heldInputs = null)
    {
        _scrollState = scrollState;
        _geometry = new BoxGeometry(scrollState, false, FrameStyle);
        _unshiftedGeometry = new BoxGeometry(scrollState, true, FrameStyle);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(relayout);
        _document = document;
        _relayout = relayout;
        _cascadeOnlyBuilder = cascadeOnlyBuilder;
        _frames = frames;
        _heldInputs = heldInputs ?? (() =>
        {
            var (version, time) = AnimationTimeline.For(document).Animations.ScriptLayoutInputs;
            return new HeldLayoutInputs(version, time, 0, 0);
        });
        _laidOutVersion = document.LayoutInvalidationVersion;
        _laidOut = false;
        HtmlFocus.SetRevealer(document, RevealFocused);
        document.IsLabelFocusRendered = IsLabelFocusRendered;
        document.SvgLengthContext = SvgLengthContext;
        document.ReverseSliderArrow = ReverseSliderArrow;
        document.ResetInputScroll = ResetInputScroll;
    }

    private void ResetInputScroll(Element input) => _scrollState?.Write(input, 0, 0);

    private bool ReverseSliderArrow(Element input, bool horizontal)
    {
        EnsureFresh("range-key");
        if (FirstBox(input)?.Style is not { } style)
        {
            return horizontal && HtmlDirectionality.IsRightToLeft(input);
        }

        var axis = ControlAxis.For(style);
        return horizontal
            ? (axis.Vertical ? style.Get(PropertyId.WritingMode) is CssKeyword { Name: "sideways-lr" } : axis.Reversed)
            : axis.Vertical && !axis.Reversed;
    }

    public ILayoutHost? ForFrame(Element frame, Document document)
        => _document is { } owner && ReferenceEquals(frame.OwnerDocument, owner) ? _frames?.LayoutHostFor(frame, document, this) : null;

    /// <summary>Releases the layout: reads then find no boxes and no computed style, as for a document
    /// that is not rendered. For a host whose document's resources are released while script can still
    /// reach it.</summary>
    internal void Detach()
    {
        _relayout = null;
        _cascadeOnlyBuilder = null;
        _relayoutValues = null;
        _heldInputs = null;
        ResetAnimationSample();
        _root = null;
        _style = null;
        _laidOut = false;
        _indexed = false;
        _cascadeCache = new CascadeCache();
    }

    // Browsers leave an element that is already in view where it is, and center one that is not.
    private void RevealFocused(Element element)
    {
        if (!TryGetBoundingClientRectWithoutSticky(element, out var rect))
        {
            return;
        }

        var root = GetRootScrollMetrics();
        var inView = rect.X >= 0 && rect.Y >= 0 && rect.X + rect.Width <= root.ClientWidth && rect.Y + rect.Height <= root.ClientHeight;
        if (!inView)
        {
            ElementScrolling.IntoView(this, element, ScrollAlign.Center, ScrollAlign.Center);
        }

        if (element.SelectionStart == element.SelectionEnd && FirstBox(element) is { ScrollsInput: true } control)
        {
            TextControlGeometry.ForBox(control, _scrollState)?.RevealCaret();
        }
    }

    /// <summary>Resolved-value properties whose getComputedStyle return is
    /// determined by the cascade alone (no used-value layout step). Reading
    /// these via <see cref="GetComputedProperty"/> skips the forced layout
    /// pass when a <see cref="_cascadeOnlyBuilder"/> was supplied. Conservative
    /// allowlist — anything not here forces layout, matching the previous
    /// behavior.</summary>
    private static readonly FrozenSet<string> s_cascadeOnlyProperties = FrozenSet.ToFrozenSet(
    [
        "visibility",
        "opacity",
        "color",
        "background-color",
        "background-image",
        "cursor",
        "display",
        "position",
        "z-index",
        "font-family",
        "font-style",
        "font-weight",
        "font-variant",
        "font-size",
        "line-height",
        "text-align",
        "text-decoration",
        "text-decoration-line",
        "text-decoration-color",
        "text-transform",
        "white-space",
        "white-space-collapse",
        "word-break",
        "overflow-wrap",
        "direction",
        "pointer-events",
        "user-select",
        "list-style-type",
        "list-style-image",
        "list-style-position",
        "vertical-align",
        "box-sizing",
        "float",
        "clear",
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>Diagnostic counter — number of <see cref="GetComputedProperty"/>
    /// reads answered via the cascade-only fast path. Reads tied to a layout
    /// pass count toward <see cref="RelayoutCount"/> / <see cref="FreshHits"/>
    /// instead.</summary>
    public long CascadeOnlyHits;

    /// <summary>
    /// Whether a layout has actually been materialized yet. False for a deferred
    /// host whose geometry was never read — in that case there is no box tree to
    /// reuse and the engine must run its own layout for the final paint.
    /// </summary>
    public bool HasLayout => _laidOut;

    /// <summary>The document mutation version the held layout reflects.</summary>
    public int LaidOutVersion => _laidOutVersion;

    // Snapshot paint reads the boxes themselves, without the script host's style lookup.
    internal (BlockBox Root, StyleEngine Style) MaterializeForPaint()
    {
        if (_relayout is not null && (!_laidOut || _root?.NeedsAnchorLayout(_scrollState) == true || _document?.LayoutInvalidationVersion != _laidOutVersion
            || (_heldInputs is not null && _heldInputs() != _laidOutInputs)))
        {
            Relayout("paint");
        }

        return (_root!, _style!);
    }

    public void RequestFontsForLayout()
    {
        if (_document is null)
        {
            return;
        }

        var faces = _document.Fonts.Entries;
        if (!faces.Any(static face => face.Status == FontFaceLoadStatus.Unloaded))
        {
            return;
        }

        EnsureComputedStyleFresh("document.fonts.ready");
        if (_style is null)
        {
            return;
        }

        var uses = DocumentFontUses.Collect(_document, _style);
        var needed = FontFaceDemand.Needed(faces, static face => face.FamilyName, static face => face.UnicodeRanges, uses);
        for (var i = 0; i < faces.Count; i++)
        {
            if (needed[i] && faces[i].TryBeginLoad())
            {
                (_requestedFonts ??= []).Add(faces[i]);
            }
        }
    }

    /// <summary>True when layout asked for faces that <see cref="TakeRequestedFonts"/> has not taken.</summary>
    internal bool HasRequestedFonts => _requestedFonts is not null;

    // The getter starts the ready cycle on the script thread. The page's font loader owns the fetches.
    internal List<FontFace>? TakeRequestedFonts()
    {
        var requested = _requestedFonts;
        _requestedFonts = null;
        return requested;
    }

    /// <summary>Lays the document out when its layout is stale, so text
    /// measurement records the font families the page uses.</summary>
    internal void EnsureLaidOut() => EnsureFresh("font-loading");

    internal void AdoptLayout(BlockBox root, StyleEngine style,
        Func<string?, (BlockBox Root, StyleEngine Style)> relayout, Func<HeldLayoutInputs> heldInputs,
        Func<BlockBox, bool>? relayoutValues = null)
    {
        _relayoutValues = relayoutValues;
        _heldInputs = heldInputs;
        ResetAnimationSample();
        _laidOutInputs = heldInputs();
        _cascadeFrameInputs = _laidOutInputs.Frame;
        // Live sessions replace the load-time callback, which captured the
        // original viewport and navigation cancellation token.
        _relayout = relayout;
        _cascadeOnlyBuilder = null;
        _root = root;
        _style = style;
        _indexed = false;
        _cascadeCache = new CascadeCache();
        _laidOutVersion = _document?.LayoutInvalidationVersion ?? 0;
        _laidOutOutsideValues = _document?.LayoutVersionOutsideControlValues ?? 0;
        _cascadeReadyVersion = _laidOutVersion;
        _laidOut = true;
        _layoutGeneration++;
    }

    /// <summary>
    /// If a DOM mutation has advanced the document's mutation version since the
    /// last layout, re-run layout and rebuild the element→box index. No-op for a
    /// static snapshot (no recompute delegate) or when nothing has mutated.
    /// <paramref name="trigger"/> identifies which binding entry forced this
    /// layout (e.g. <c>"offsetWidth"</c>); the engine forwards it to a tag on
    /// the emitted span so the trace pinpoints the forced-reflow culprit.
    /// </summary>
    private void EnsureFresh(string trigger)
    {
        if (_relayout is null)
        {
            return; // static snapshot — indexed at construction
        }

        if (IsLayoutCurrent)
        {
            FreshHits++;
            return;
        }
        if (_relayoutValues is not null && _root is not null && _document is not null && _laidOut
            && !_root.NeedsAnchorLayout(_scrollState)
            && _document.LayoutVersionOutsideControlValues == _laidOutOutsideValues
            && (_heldInputs is null || _heldInputs() == _laidOutInputs)
            && _relayoutValues(_root))
        {
            // The boxes stay the same objects, so the index holds.
            _laidOutVersion = _document.LayoutInvalidationVersion;
            _cascadeReadyVersion = _laidOutVersion;
            _cascadeFrameInputs = _laidOutInputs.Frame;
            _layoutGeneration++;
            return;
        }

        Relayout(trigger);
    }

    private void Relayout(string trigger)
    {
        RelayoutCount++;
        var (root, style) = _relayout!(trigger);
        ResetAnimationSample();
        _root = root;
        _style = style;
        _indexed = false;
        // A fresh StyleEngine means every ancestor cascade we previously
        // cached is stale — entries are tied to the old engine's selector
        // index / sheet ordering. Drop the cache so it rebuilds against the
        // new engine on the next computed-style read.
        _cascadeCache = new CascadeCache();
        _laidOutVersion = _document?.LayoutInvalidationVersion ?? 0;
        _laidOutOutsideValues = _document?.LayoutVersionOutsideControlValues ?? 0;
        _laidOut = true;
        _cascadeReadyVersion = _laidOutVersion;
        _layoutGeneration++;
        if (_heldInputs is not null)
        {
            _laidOutInputs = _heldInputs();
            _cascadeFrameInputs = _laidOutInputs.Frame;
        }
        if (_intrinsicSizes?.HasSizes == true)
        {
            _intrinsicSizes.Prune(BoxByElement, rendering: false);
        }
    }

    /// <summary>Ensure a <see cref="StyleEngine"/> is current for the document's
    /// present mutation version, WITHOUT running layout. Falls back to
    /// <see cref="EnsureFresh"/> when no cheap cascade builder was supplied.
    /// </summary>
    private void EnsureCascadeFresh(string trigger)
    {
        if (_relayout is null)
        {
            return; // static snapshot — indexed at construction
        }

        var current = _document?.LayoutInvalidationVersion ?? 0;
        // A frame document's media queries and viewport units read the size
        // of its frame element, which changes without a mutation of the
        // frame document.
        var frameInputs = _heldInputs?.Invoke().Frame ?? default;
        // Already have a fresh cascade for this mutation version (either from
        // a previous layout or a previous cascade-only build).
        if (_style is not null && _cascadeReadyVersion == current && frameInputs == _cascadeFrameInputs)
        {
            FreshHits++;
            return;
        }
        if (_cascadeOnlyBuilder is not null)
        {
            _style = _cascadeOnlyBuilder();
            // A cq* unit can enter any property through var() or a math
            // function. Track actual reads, including reads by ancestors.
            _style.ContainerSizeReads ??= new(concurrencyLevel: 1, capacity: 1);
            _cascadeCache = new CascadeCache();
            _cascadeReadyVersion = current;
            _cascadeFrameInputs = frameInputs;
            CascadeOnlyHits++;
            return;
        }
        // No cascade-only path available — fall back to the full layout so the
        // read can still be answered.
        EnsureFresh(trigger);
    }

    private void EnsureComputedStyleFresh(string trigger)
    {
        EnsureCascadeFresh(trigger);
        if (_style?.HasSizeQueries == true)
        {
            EnsureFresh(trigger);
        }
    }

    private bool MeasureContainerUnits(string trigger)
    {
        if (_style?.ContainerSizeReads is not { IsEmpty: false } || IsLayoutCurrent)
        {
            return false;
        }

        EnsureFresh(trigger);
        return true;
    }

    // A frame that only repaints adopts the same tree again, so the index is built at the first read.
    private bool _indexed;

    private Dictionary<Element, Box> BoxByElement
    {
        get
        {
            EnsureIndexed();
            return _indexedElements;
        }
    }

    private Dictionary<Text, TextBox> BoxByText
    {
        get
        {
            EnsureIndexed();
            return _indexedTexts;
        }
    }

    private Dictionary<(Element Element, PseudoElement Pseudo), Box> GeneratedBoxes
    {
        get
        {
            EnsureIndexed();
            return _indexedGenerated;
        }
    }

    private Dictionary<Element, List<Box>> SplitBoxes
    {
        get
        {
            EnsureIndexed();
            return _indexedSplits;
        }
    }

    private void EnsureIndexed()
    {
        if (_indexed)
        {
            return;
        }

        _indexedElements.Clear();
        _indexedTexts.Clear();
        _indexedSplits.Clear();
        _indexedGenerated.Clear();
        if (_root is not null)
        {
            Index(_root);
        }

        _indexed = true;
    }

    private void Index(Box box)
    {
        if (box.Element is { } e && !_indexedElements.TryAdd(e, box))
        {
            if (!_indexedSplits.TryGetValue(e, out var pieces))
            {
                pieces = [];
                _indexedSplits.Add(e, pieces);
            }

            pieces.Add(box);
        }

        if (box.Generated is { } pseudo)
        {
            _indexedGenerated.TryAdd((pseudo.Origin, pseudo.Kind), box);
        }
        else if (box.BackdropOf is { } origin)
        {
            _indexedGenerated.TryAdd((origin, PseudoElement.Backdrop), box);
        }

        if (box is TextBox { TextNode: { } text } textBox)
        {
            _indexedTexts[text] = textBox;
        }

        foreach (var child in box.Children)
        {
            Index(child);
        }
    }

    // CSSOM View §7 getBoundingClientRect: the union of the client rects
    // that have an area, or the first one when none has.
    public bool TryGetBoundingClientRect(Element element, out ViewportRect rect)
        => TryGetBoundingClientRectWith(element, _geometry, out rect);

    public bool TryGetBoundingClientRectWithoutSticky(Element element, out ViewportRect rect)
        => TryGetBoundingClientRectWith(element, _unshiftedGeometry, out rect);

    private bool TryGetBoundingClientRectWith(Element element, BoxGeometry geometry, out ViewportRect rect)
    {
        _rectScratch.Clear();
        GetClientRectsWith(element, geometry, _rectScratch);
        if (_rectScratch.Count == 0)
        {
            rect = default;
            return false;
        }

        rect = Union(_rectScratch);
        return true;
    }

    private static ViewportRect Union(List<ViewportRect> rects)
    {
        // Preserve the size of a single fragment. Subtracting its
        // translated edges can lose precision at larger offsets.
        if (rects.Count == 1)
        {
            return rects[0];
        }

        double left = double.PositiveInfinity, top = double.PositiveInfinity;
        double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
        foreach (var r in rects)
        {
            if (r.Width == 0 || r.Height == 0)
            {
                continue;
            }

            left = Math.Min(left, r.Left);
            top = Math.Min(top, r.Top);
            right = Math.Max(right, r.Right);
            bottom = Math.Max(bottom, r.Bottom);
        }

        return double.IsPositiveInfinity(left) ? rects[0] : new ViewportRect(left, top, right - left, bottom - top);
    }

    public void GetClientRects(Element element, List<ViewportRect> rects)
        => GetClientRectsWith(element, _geometry, rects);

    private void GetClientRectsWith(Element element, BoxGeometry geometry, List<ViewportRect> rects)
    {
        EnsureFresh("getClientRects");
        if (!BoxByElement.TryGetValue(element, out var box))
        {
            AppendSvgClientRect(element, geometry, rects);
            return;
        }

        AppendClientRects(box, geometry, rects);
        if (SplitBoxes.TryGetValue(element, out var pieces))
        {
            foreach (var piece in pieces)
            {
                AppendClientRects(piece, geometry, rects);
            }
        }
    }

    // CSSOM View §7: each fragment's border box after every transform, as
    // the axis-aligned bounds of its quad.
    private void AppendClientRects(Box box, BoxGeometry geometry, List<ViewportRect> rects)
    {
        _fragmentScratch.Clear();
        BoxGeometry.AppendFragments(box, _fragmentScratch);
        var map = geometry.ToViewport(box);
        foreach (var fragment in _fragmentScratch)
        {
            rects.Add(BoxGeometry.ToViewportRect(map.MapBounds(fragment)));
        }
    }

    // An element inside an inline svg has no box: its client rect is its
    // bounding box in the svg's content box, through the svg box's map.
    private void AppendSvgClientRect(Element element, BoxGeometry geometry, List<ViewportRect> rects)
    {
        if (TryGetSvgChildBounds(element, out var svgBox, out var local))
        {
            rects.Add(geometry.ToViewport(svgBox, local));
        }
    }

    // The bounding box of an element inside an inline svg, in the border-box
    // space of the svg's box.
    private bool TryGetSvgChildBounds(Element element, [NotNullWhen(true)] out Box? svgBox, out Rect bounds)
    {
        bounds = default;
        svgBox = null;
        if (InlineSvgScene.OutermostSvg(element) is not { } svg || ReferenceEquals(svg, element)
            || svg.OwnerDocument is not { } document || !BoxByElement.TryGetValue(svg, out svgBox))
        {
            return false;
        }

        var (x, y, width, height) = InlineSvgHitTest.ContentBox(svgBox);
        if (InlineSvgScene.For(document).Geometry(element, width, height, Dom.Svg.SvgGeometryQuery.LayoutBox) is not { } geometry)
        {
            return false;
        }

        var local = geometry.Bounds;
        bounds = new Rect(x + local.X, y + local.Y, local.Width, local.Height);
        return true;
    }

    private (double Width, double Height, double FontSize)? SvgLengthContext(Element element)
    {
        EnsureFresh("SVGLength.value");
        if (_style?.Compute(element, context: null, _cascadeCache)?.Get(PropertyId.FontSize) is not CssLength font)
        {
            return null;
        }

        var (width, height) = SvgViewportSize(element) ?? (_style.MediaContext.ViewportWidthPx, _style.MediaContext.ViewportHeightPx);
        return (width, height, font.Value);
    }

    private (double Width, double Height)? SvgViewportSize(Element element)
    {
        for (var ancestor = element.ParentElement; ancestor is not null; ancestor = ancestor.ParentElement)
        {
            if (ancestor is not Dom.Svg.SvgSvgElement svg)
            {
                continue;
            }

            if (Dom.Svg.SvgViewport.ViewBox(svg.GetAttribute("viewBox")) is { } viewBox)
            {
                return (viewBox.Width, viewBox.Height);
            }

            if (BoxByElement.TryGetValue(svg, out var box))
            {
                var (_, _, width, height) = InlineSvgHitTest.ContentBox(box);
                return (width, height);
            }

            return Dom.Svg.SvgViewport.Size(element);
        }

        return null;
    }

    public ISvgGeometry? GetSvgGeometry(Element element, Dom.Svg.SvgGeometryQuery query)
    {
        EnsureFresh("getBBox");
        if (InlineSvgScene.OutermostSvg(element) is { OwnerDocument: { } document } svg
            && BoxByElement.TryGetValue(svg, out var svgBox))
        {
            var (x, y, width, height) = InlineSvgHitTest.ContentBox(svgBox);
            if (InlineSvgScene.For(document).Geometry(element, width, height, query) is { } geometry)
            {
                return new SvgGeometry(geometry, ContentToViewport(svgBox, x, y));
            }
        }

        if (query != Dom.Svg.SvgGeometryQuery.Outline || element is not Dom.Svg.SvgGeometryElement shape
            || _style?.Compute(element, context: null, _cascadeCache) is not { } style)
        {
            return null;
        }

        Vector2? viewport = SvgViewportSize(element) is { } size ? new Vector2((float)size.Width, (float)size.Height) : null;
        return InlineSvgScene.UnrenderedOutline(shape, style, viewport) is { } outline
            ? new SvgGeometry(outline, Matrix3x2.Identity)
            : null;
    }

    // The svg box's map as an affine matrix, from its content box origin.
    private Matrix3x2 ContentToViewport(Box box, double contentX, double contentY)
    {
        var map = _geometry.ToViewport(box);
        if (map.TryMapPoint(contentX, contentY, out var ox, out var oy)
            && map.TryMapPoint(contentX + 1, contentY, out var xx, out var xy)
            && map.TryMapPoint(contentX, contentY + 1, out var yx, out var yy))
        {
            return new Matrix3x2((float)(xx - ox), (float)(xy - oy), (float)(yx - ox), (float)(yy - oy), (float)ox, (float)oy);
        }

        return Matrix3x2.CreateTranslation((float)contentX, (float)contentY);
    }

    private sealed class SvgGeometry(SvgElementGeometry geometry, Matrix3x2 svgToViewport) : ISvgGeometry
    {
        public ViewportRect BoundingBox => new(geometry.BoundingBox.X, geometry.BoundingBox.Y, geometry.BoundingBox.Width, geometry.BoundingBox.Height);

        public AffineMatrix Ctm => ToAffine(geometry.UserToNearestViewport);

        public AffineMatrix ScreenCtm => ToAffine(geometry.UserToSvg * svgToViewport);

        public double TotalLength => geometry.TotalLength;

        public (double X, double Y)? PointAtLength(double distance) =>
            geometry.PointAtLength(distance) is { } point ? (point.X, point.Y) : null;

        public bool IsPointInFill(double x, double y) => geometry.IsPointInFill(x, y);

        public bool IsPointInStroke(double x, double y) => geometry.IsPointInStroke(x, y);

        private static AffineMatrix ToAffine(Matrix3x2 m) => new(m.M11, m.M12, m.M21, m.M22, m.M31, m.M32);
    }

    public void GetBoxQuads(Node node, QuadBox edge, Node? relativeTo, List<GeometryQuad> quads)
    {
        EnsureFresh("getBoxQuads");
        BoxMap? target = null;
        if (relativeTo is Element or Text)
        {
            if (FirstBox(relativeTo) is not { } relativeBox)
            {
                return;
            }

            target = _geometry.ToViewport(relativeBox);
        }

        if (node is Document)
        {
            // CSSOM View §11.1: a document's quad is the layout viewport.
            var (width, height) = _scrollState is { } store
                ? (store.Root.ScrollportWidth, store.Root.ScrollportHeight)
                : (_root?.Frame.Width ?? 0, _root?.Frame.Height ?? 0);
            quads.Add(new GeometryQuad(
                MapBack(target, 0, 0), MapBack(target, width, 0), MapBack(target, width, height), MapBack(target, 0, height)));
            return;
        }

        if (FirstBox(node) is not { } box)
        {
            return;
        }

        AppendQuads(box, edge, target, quads);
        if (node is Element element && SplitBoxes.TryGetValue(element, out var pieces))
        {
            foreach (var piece in pieces)
            {
                AppendQuads(piece, edge, target, quads);
            }
        }
    }

    private Box? FirstBox(Node node) => node switch
    {
        Element element => BoxByElement.GetValueOrDefault(element),
        Text text => BoxByText.GetValueOrDefault(text),
        _ => null,
    };

    private void AppendQuads(Box box, QuadBox edge, BoxMap? target, List<GeometryQuad> quads)
    {
        _fragmentScratch.Clear();
        if (box is TextBox text)
        {
            foreach (var fragment in text.Fragments)
            {
                _fragmentScratch.Add(new Rect(fragment.X, fragment.Y, fragment.Width, fragment.Height));
            }
        }
        else
        {
            BoxGeometry.AppendFragments(box, _fragmentScratch);
        }

        var map = _geometry.ToViewport(box);
        for (var i = 0; i < _fragmentScratch.Count; i++)
        {
            var r = EdgeRect(box, _fragmentScratch[i], edge, i, _fragmentScratch.Count);
            quads.Add(new GeometryQuad(
                MapPoint(map, target, r.X, r.Y),
                MapPoint(map, target, r.Right, r.Y),
                MapPoint(map, target, r.Right, r.Bottom),
                MapPoint(map, target, r.X, r.Bottom)));
        }
    }

    private static GeometryPoint MapBack(BoxMap? target, double x, double y)
    {
        target?.TryMapBack(x, y, out x, out y);
        return new GeometryPoint(x, y);
    }

    private static GeometryPoint MapPoint(BoxMap map, BoxMap? target, double x, double y)
    {
        map.TryMapPoint(x, y, out var vx, out var vy);
        if (target is { } relative)
        {
            relative.TryMapBack(vx, vy, out vx, out vy);
        }

        return new GeometryPoint(vx, vy);
    }

    // A fragment's border box moved to another edge. The inline-start edge
    // belongs to the first fragment and the inline-end edge to the last.
    private static Rect EdgeRect(Box box, Rect border, QuadBox edge, int fragmentIndex, int fragmentCount)
    {
        if (box is TextBox || edge is QuadBox.Border or QuadBox.Unknown)
        {
            return border;
        }

        var (left, top, right, bottom) = edge switch
        {
            QuadBox.Margin => (-box.Margin.Left, -box.Margin.Top, -box.Margin.Right, -box.Margin.Bottom),
            QuadBox.Padding => (box.Border.Left, box.Border.Top, box.Border.Right, box.Border.Bottom),
            _ => (box.Border.Left + box.Padding.Left, box.Border.Top + box.Padding.Top,
                box.Border.Right + box.Padding.Right, box.Border.Bottom + box.Padding.Bottom),
        };
        if (box.BlockFragments is { } fragments)
        {
            var clone = box.Style?.Get(PropertyId.BoxDecorationBreak) is CssKeyword { Name: "clone" };
            if (!clone)
            {
                (top, right, bottom, left) = fragments[fragmentIndex].SliceEdges(new Edges(top, right, bottom, left));
            }
        }
        else
        {
            left = fragmentIndex == 0 ? left : 0;
            right = fragmentIndex == fragmentCount - 1 ? right : 0;
        }
        return new Rect(border.X + left, border.Y + top, Math.Max(0, border.Width - left - right), Math.Max(0, border.Height - top - bottom));
    }

    public (bool X, bool Y) RootScrollAxes(Element element)
    {
        EnsureFresh("scrollIntoView");
        for (var box = BoxByElement.GetValueOrDefault(element); box is not null; box = box.ContainingBlockBox)
        {
            if (box.FixedToViewport)
            {
                return box.AnchorLayout is { Anchor: { FixedToViewport: false } } anchor
                    ? (anchor.FollowsX, anchor.FollowsY) : (false, false);
            }
        }
        return (true, true);
    }

    public bool TryGetBoundsInAncestor(Element element, Element ancestor, out ViewportRect bounds)
        => TryGetBoundsInAncestorWith(element, ancestor, _geometry, out bounds);

    public bool TryGetBoundsInAncestorWithoutSticky(Element element, Element ancestor, out ViewportRect bounds)
        => TryGetBoundsInAncestorWith(element, ancestor, _unshiftedGeometry, out bounds);

    private bool TryGetBoundsInAncestorWith(Element element, Element ancestor, BoxGeometry geometry, out ViewportRect bounds)
    {
        EnsureFresh("scrollIntoView");
        bounds = default;
        if (!BoxByElement.TryGetValue(ancestor, out var ancestorBox))
        {
            return false;
        }

        if (!BoxByElement.TryGetValue(element, out var box))
        {
            if (!TryGetSvgChildBounds(element, out var svgBox, out var local) || !IsBelow(svgBox, ancestorBox))
            {
                return false;
            }

            bounds = BoxGeometry.ToViewportRect(geometry.ToAncestor(svgBox, ancestorBox).MapBounds(local));
            return true;
        }

        _rectScratch.Clear();
        if (!AppendBoundsIn(box, ancestorBox, geometry))
        {
            return false;
        }

        if (SplitBoxes.TryGetValue(element, out var pieces))
        {
            foreach (var piece in pieces)
            {
                AppendBoundsIn(piece, ancestorBox, geometry);
            }
        }

        bounds = Union(_rectScratch);
        return true;
    }

    private static bool IsBelow(Box box, Box ancestor)
    {
        var parent = box.Parent;
        while (parent is not null && !ReferenceEquals(parent, ancestor))
        {
            parent = parent.Parent;
        }

        return parent is not null;
    }

    private bool AppendBoundsIn(Box box, Box ancestor, BoxGeometry geometry)
    {
        if (!IsBelow(box, ancestor))
        {
            return false;
        }

        _fragmentScratch.Clear();
        BoxGeometry.AppendFragments(box, _fragmentScratch);
        var map = geometry.ToAncestor(box, ancestor);
        foreach (var fragment in _fragmentScratch)
        {
            _rectScratch.Add(BoxGeometry.ToViewportRect(map.MapBounds(fragment)));
        }

        return true;
    }

    public bool TryConvertPoint(Node from, QuadBox fromBox, Node to, QuadBox toBox, double x, double y, out GeometryPoint point)
    {
        EnsureFresh("convertPointFromNode");
        point = default;
        if (!TryEdgeSpace(from, fromBox, out var fromMap, out var fromX, out var fromY)
            || !TryEdgeSpace(to, toBox, out var toMap, out var toX, out var toY))
        {
            return false;
        }

        var vx = x + fromX;
        var vy = y + fromY;
        fromMap?.TryMapPoint(vx, vy, out vx, out vy);
        toMap?.TryMapBack(vx, vy, out vx, out vy);
        point = new GeometryPoint(vx - toX, vy - toY);
        return true;
    }

    // The map from a node's first-fragment border-box space to the viewport,
    // and the origin of its chosen edge in that space. A document is the
    // viewport itself, so it has no map.
    private bool TryEdgeSpace(Node node, QuadBox edge, out BoxMap? map, out double originX, out double originY)
    {
        map = null;
        originX = 0;
        originY = 0;
        if (node is Document)
        {
            return true;
        }

        if (FirstBox(node) is not { } box)
        {
            return false;
        }

        _fragmentScratch.Clear();
        if (box is TextBox text)
        {
            if (text.Fragments.Count > 0)
            {
                var f = text.Fragments[0];
                _fragmentScratch.Add(new Rect(f.X, f.Y, f.Width, f.Height));
            }
        }
        else
        {
            BoxGeometry.AppendFragments(box, _fragmentScratch);
        }

        if (_fragmentScratch.Count > 0)
        {
            var r = EdgeRect(box, _fragmentScratch[0], edge, 0, _fragmentScratch.Count);
            originX = r.X;
            originY = r.Y;
        }

        map = _geometry.ToViewport(box);
        return true;
    }

    public bool TryMapToBox(Element element, double x, double y, out double localX, out double localY)
    {
        EnsureFresh("offsetX");
        if (BoxByElement.TryGetValue(element, out var box))
        {
            return _geometry.ToViewport(box).TryMapBack(x, y, out localX, out localY);
        }

        localX = 0;
        localY = 0;
        return false;
    }

    // Single-line controls scroll the painted text without scrolling the CSS box.
    internal (Element Control, double ScrollX)? ControlScroll { get; set; }

    public void GetValueClientRects(Element control, int start, int end, List<ViewportRect> rects)
    {
        EnsureFresh("getClientRects");
        if (!BoxByElement.TryGetValue(control, out var box) || box.TextControl is not { } layout
            || layout.ShowsPlaceholder || HtmlFormControls.Value(control).Length == 0)
        {
            return;
        }

        var scrollX = ControlScroll is { } scroll && ReferenceEquals(control, scroll.Control) ? scroll.ScrollX : 0;
        var map = _geometry.ToViewport(layout.Text);
        InputTextGeometry? input = box.ScrollsInput ? InputTextGeometry.For(box, layout) : null;
        if (start == end)
        {
            var caret = layout.Lines.CaretRect(start, Starling.Dom.Editing.CaretAffinity.Downstream);
            var local = new Rect(caret.X - scrollX, caret.Y, 0, caret.Height);
            rects.Add(BoxGeometry.ToViewportRect(map.MapBounds(input?.ToPhysical(local) ?? local)));
            return;
        }

        var fragments = layout.Text.Fragments;
        for (var i = 0; i < fragments.Count; i++)
        {
            var (first, last) = layout.FragmentRange(i);
            if (last <= start || first >= end)
            {
                continue;
            }

            var fragment = fragments[i];
            var line = layout.Lines.Lines[layout.Lines.LineIndexAt(fragment.Y)];
            var left = start <= first ? fragment.X : line.XOf(start);
            var right = end >= last ? fragment.X + fragment.Width : line.SelectionEndX(end);
            var local = ContentArea(layout.Text, fragment, Math.Min(left, right) - fragment.X - scrollX, Math.Abs(right - left));
            rects.Add(BoxGeometry.ToViewportRect(map.MapBounds(input?.ToPhysical(local) ?? local)));
        }
    }

    public string? GetPseudoTransformedText(Text text)
    {
        if (_style is null || !(_style.HasFirstLetterRules || _style.HasFirstLineRules))
        {
            return null;
        }

        EnsureFresh("innerText");
        return BoxByText.TryGetValue(text, out var box) ? box.GetPseudoTransformedText(_style) : null;
    }

    public void GetTextClientRects(Text text, int start, int end, List<ViewportRect> rects)
    {
        EnsureFresh("getClientRects");
        if (start > end || !BoxByText.TryGetValue(text, out var box) || box.Fragments.Count == 0)
        {
            return;
        }

        if (start == end)
        {
            AddCaretRect(text, box, start, rects);
            return;
        }

        // Fragments hold the text after text-transform and white-space processing. Each fragment is
        // matched to the transformed text as caret geometry matches it, then each of its characters to
        // the source character it came from, since a full case mapping renders one source character as more.
        var data = Starling.Layout.Inline.TextTransforms.ApplyToRun(text.Data, box.Style, box, false, _sourceIndexScratch);
        var cursor = 0;
        var fragments = box.Fragments;
        var linePosition = double.NaN;
        var lineIndex = -1;
        var map = _geometry.ToViewport(box);
        for (var i = 0; i < fragments.Count; i++)
        {
            var fragment = fragments[i];
            var (shownStart, shownEnd) = CaretGeometry.Align(data, fragment.Text, ref cursor);
            var first = -1;
            var last = -1;
            for (var k = 0; k < fragment.Text.Length && shownStart < shownEnd; k++)
            {
                var shown = Math.Min(shownStart + k, shownEnd - 1);
                var at = shown < _sourceIndexScratch.Count ? _sourceIndexScratch[shown] : text.Data.Length;
                if (at >= start && at < end)
                {
                    first = first < 0 ? k : first;
                    last = k + 1;
                }
            }

            // CSS Text 3 §4.1.2: a space that ends a line is removed.
            var position = fragment.Sideways ? fragment.X : fragment.Y;
            var wrapsAfter = i + 1 < fragments.Count && (fragment.Sideways ? fragments[i + 1].X : fragments[i + 1].Y) != position;
            if (first < 0 || (wrapsAfter && string.IsNullOrWhiteSpace(fragment.Text)))
            {
                continue;
            }

            var placed = LogicalFragment(fragment);
            var (left, right) = SelectionModel.SubFragmentBounds(placed, first, last);
            var rect = BoxGeometry.ToViewportRect(map.MapBounds(ContentArea(box, fragment, left, right - left)));
            if (lineIndex >= 0 && linePosition.Equals(position))
            {
                var line = rects[lineIndex];
                var l = Math.Min(line.Left, rect.Left);
                var t = Math.Min(line.Top, rect.Top);
                rects[lineIndex] = new ViewportRect(l, t, Math.Max(line.Right, rect.Right) - l, Math.Max(line.Bottom, rect.Bottom) - t);
                continue;
            }

            linePosition = position;
            lineIndex = rects.Count;
            rects.Add(rect);
        }
    }

    // CSSOM View §9 includes a text node "when the boundary-points are identical": a collapsed
    // range gets one zero-width rect at the leading edge of the first rendered character at or
    // after the offset. A collapsed character resolves to the next rendered one, so, as in Chrome,
    // a boundary after the space that wraps a line sits at the start of the next line. Past the last rendered
    // character the rect sits at its trailing edge.
    private void AddCaretRect(Text text, TextBox box, int offset, List<ViewportRect> rects)
    {
        var data = Starling.Layout.Inline.TextTransforms.ApplyToRun(text.Data, box.Style, box, false, _sourceIndexScratch);
        var cursor = 0;
        var fragments = box.Fragments;
        var lastFragment = -1;
        var lastEnd = 0;
        for (var i = 0; i < fragments.Count; i++)
        {
            var fragment = fragments[i];
            var (shownStart, shownEnd) = CaretGeometry.Align(data, fragment.Text, ref cursor);
            for (var k = 0; k < fragment.Text.Length && shownStart < shownEnd; k++)
            {
                var shown = Math.Min(shownStart + k, shownEnd - 1);
                var at = shown < _sourceIndexScratch.Count ? _sourceIndexScratch[shown] : text.Data.Length;
                if (at >= offset)
                {
                    rects.Add(CaretRect(box, fragment, k));
                    return;
                }

                lastFragment = i;
                lastEnd = k + 1;
            }
        }

        if (lastFragment >= 0)
        {
            rects.Add(CaretRect(box, fragments[lastFragment], lastEnd));
        }
    }

    // A zero-width rect at the boundary before the fragment's code unit charOffset.
    private ViewportRect CaretRect(TextBox box, TextFragment fragment, int charOffset)
    {
        var placed = LogicalFragment(fragment);
        var local = ContentArea(box, fragment, SelectionModel.XAt(placed, charOffset), 0);
        return BoxGeometry.ToViewportRect(_geometry.ToViewport(box).MapBounds(local));
    }

    private static BoxHitTester.PlacedFragment LogicalFragment(TextFragment fragment) => fragment.Sideways
        ? new(fragment.Y, fragment.X, fragment.Height, fragment.Width, fragment.Text, fragment.Shaped)
        : new(fragment.X, fragment.Y, fragment.Width, fragment.Height, fragment.Text, fragment.Shaped);

    // Pen coordinates stay in the shaping axis. Project the selected
    // interval and font content area using the same rotation as the glyphs.
    private static Rect ContentArea(TextBox box, TextFragment fragment, double x, double width)
    {
        var offset = box.ContentAreaHeight > 0 ? fragment.Baseline - box.ContentAreaAscent : 0;
        var height = box.ContentAreaHeight > 0 ? box.ContentAreaHeight : fragment.Sideways ? fragment.Width : fragment.Height;
        if (fragment.Counterclockwise)
        {
            return new Rect(fragment.X + offset, fragment.Y + fragment.Height - x - width, height, width);
        }
        return fragment.Sideways
            ? new Rect(fragment.X + fragment.Width - offset - height, fragment.Y + x, height, width)
            : new Rect(fragment.X + x, fragment.Y + offset, width, height);
    }

    // A stale layout counts as moved geometry until a read lays it out again.
    public GeometryVersion GeometryVersion
    {
        get
        {
            var stale = IsLayoutCurrent ? 0 : 1L << 32;
            return new(((long)_layoutGeneration << 33) | stale | (uint)(_document?.LayoutInvalidationVersion ?? 0),
                _scrollState?.OffsetVersion ?? 0);
        }
    }

    // Intersection Observer §3.2.8: the padding area of a root with a content
    // clip, else its border box.
    public bool TryGetIntersectionRootRect(Element root, out ViewportRect rect)
    {
        EnsureFresh("intersection-observer");
        if (!BoxByElement.TryGetValue(root, out var box))
        {
            rect = default;
            return false;
        }

        if (ClipsContent(box, out _, out _))
        {
            rect = _geometry.ToViewport(box, PaddingBox(box));
            return true;
        }

        return TryGetBoundingClientRect(root, out rect);
    }

    // Intersection Observer §3.2.8 "compute the intersection of a target
    // element and the root": the target's bounding box, mapped up its
    // containing block chain and clipped in each container's space.
    public IntersectionGeometry? ComputeIntersection(Element target, Element? root, Starling.Js.Hosting.IntersectionMargin scrollMargin)
    {
        if (!TryGetBoundingClientRect(target, out var targetRect))
        {
            return null;
        }

        Rect rect;
        if (BoxByElement.TryGetValue(target, out var box))
        {
            _fragmentScratch.Clear();
            BoxGeometry.AppendFragments(box, _fragmentScratch);
            rect = LocalBounds(_fragmentScratch);
        }
        else if (!TryGetSvgChildBounds(target, out box, out rect))
        {
            return null;
        }

        Box? rootBox = null;
        if (root is not null && !BoxByElement.TryGetValue(root, out rootBox))
        {
            return null;
        }

        var current = box;
        for (var container = current.ContainingBlockBox; container is not null; container = container.ContainingBlockBox)
        {
            rect = _geometry.ToAncestor(current, container).MapBounds(rect);
            current = container;
            if (ReferenceEquals(container, rootBox))
            {
                break;
            }

            if (ClipsContent(container, out var clipX, out var clipY))
            {
                var clip = PaddingBox(container);
                if (IsScrollContainer(container))
                {
                    var (x, y, width, height) = scrollMargin.Expand(clip.X, clip.Y, clip.Width, clip.Height);
                    clip = new Rect(x, y, width, height);
                }

                if (Clip(rect, clip, clipX, clipY) is not { } clipped)
                {
                    return new IntersectionGeometry(targetRect, null);
                }

                rect = clipped;
            }

            // §3.2.8 also clips by a container's clip-path, by its bounding box.
            if (Starling.Paint.DisplayList.ClipShape.FromStyle(FrameStyle(container), container.Element, new Rect(0, 0, container.Frame.Width, container.Frame.Height),
                    container.Margin, container.Border, container.Padding) is { } clipPath)
            {
                if (Clip(rect, clipPath.BoundingBox, clipX: true, clipY: true) is not { } clipped || clipPath is Starling.Paint.DisplayList.ClipShape.Empty)
                {
                    return new IntersectionGeometry(targetRect, null);
                }

                rect = clipped;
            }
        }

        // An element root must be in the containing block chain.
        if (rootBox is not null && !ReferenceEquals(current, rootBox))
        {
            return null;
        }

        return new IntersectionGeometry(targetRect, BoxGeometry.ToViewportRect(_geometry.ToViewport(current).MapBounds(rect)));
    }

    private static Rect LocalBounds(List<Rect> fragments)
    {
        if (fragments.Count == 0)
        {
            return default;
        }

        double left = double.PositiveInfinity, top = double.PositiveInfinity;
        double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
        foreach (var r in fragments)
        {
            left = Math.Min(left, r.X);
            top = Math.Min(top, r.Y);
            right = Math.Max(right, r.Right);
            bottom = Math.Max(bottom, r.Bottom);
        }

        return new Rect(left, top, right - left, bottom - top);
    }

    // CSS Overflow 3 §3: overflow other than visible and clip makes a scroll container.
    private static bool IsScrollContainer(Box box) =>
        box.Style?.Get(PropertyId.OverflowX) is CssKeyword { Name: not ("visible" or "clip") }
        || box.Style?.Get(PropertyId.OverflowY) is CssKeyword { Name: not ("visible" or "clip") };

    private static bool ClipsContent(Box box, out bool clipX, out bool clipY)
    {
        clipX = box.Style?.Get(PropertyId.OverflowX) is CssKeyword { Name: not "visible" };
        clipY = box.Style?.Get(PropertyId.OverflowY) is CssKeyword { Name: not "visible" };
        return clipX || clipY;
    }

    private static Rect PaddingBox(Box box) => new(
        box.Border.Left,
        box.Border.Top,
        Math.Max(0, box.Frame.Width - box.Border.Horizontal),
        Math.Max(0, box.Frame.Height - box.Border.Vertical));

    /// <summary><paramref name="rect"/> limited to <paramref name="clip"/> on
    /// the clipped axes, or null when nothing remains. Rects that only share
    /// an edge still intersect, with zero area.</summary>
    private static Rect? Clip(Rect rect, Rect clip, bool clipX, bool clipY)
    {
        var left = clipX ? Math.Max(rect.X, clip.X) : rect.X;
        var right = clipX ? Math.Min(rect.Right, clip.Right) : rect.Right;
        var top = clipY ? Math.Max(rect.Y, clip.Y) : rect.Y;
        var bottom = clipY ? Math.Min(rect.Bottom, clip.Bottom) : rect.Bottom;
        return right >= left && bottom >= top ? new Rect(left, top, right - left, bottom - top) : null;
    }

    public bool IsLayoutCurrent =>
        _relayout is null
        || (_laidOut
            && _root?.NeedsAnchorLayout(_scrollState) != true
            && (_document is null || _document.LayoutInvalidationVersion == _laidOutVersion)
            && (_heldInputs is null || TryReuseLayout(_heldInputs())));

    private ComputedStyle? FrameStyle(Box box) => _laidOutInputs.TimeMs is not null && _root is not null && _style is not null
        ? LaidOutPage.FrameStyle(box, _root, _style)
        : box.Style;

    private void ResetAnimationSample()
    {
        _sampledAt = null;
        _moved.Clear();
        _containers.Clear();
    }

    private bool TryReuseLayout(HeldLayoutInputs inputs)
    {
        if (inputs == _laidOutInputs)
        {
            return true;
        }

        if (_root is null || _style is null || inputs.TimeMs is not { } time || _laidOutInputs.TimeMs is null
            || inputs with { TimeMs = _laidOutInputs.TimeMs } != _laidOutInputs)
        {
            return false;
        }

        if (_sampledAt == time)
        {
            return true;
        }

        _moved.Clear();
        var document = _style.AnimationEngine.Document;
        foreach (var element in document.Targets)
        {
            var moves = false;
            foreach (var animation in document.AnimationsTargeting(element))
            {
                if (animation.Effect is not KeyframeEffect { PseudoElement: null } effect)
                {
                    return false;
                }

                foreach (var property in effect.TargetProperties())
                {
                    if (property is not AnimatedProperty.Standard standard || property.AffectsLayout)
                    {
                        return false;
                    }

                    moves |= LayoutSession.MovesBox(standard.Id);
                }
            }

            if (!BoxByElement.TryGetValue(element, out var box))
            {
                continue;
            }

            // CSS Transforms 1 §3: a transform can change a descendant's containing block.
            if (PositionLayout.ContainsFixedDescendants(box, box.Style) != PositionLayout.ContainsFixedDescendants(box, FrameStyle(box)))
            {
                return false;
            }

            if (moves)
            {
                _moved.Add(box);
            }
        }

        if (_moved.Count != 0 && _scrollState is { } scroll)
        {
            var viewport = new Size(scroll.Root.ScrollportWidth, scroll.Root.ScrollportHeight);
            _frameTransforms ??= new TransformInputs(FrameStyle, null);
            ScrollOverflowMeasurer.MeasureMoved(_root, viewport, scroll, _moved, _frameTransforms, _containers);
            scroll.ClampAllEntries();
        }

        _sampledAt = time;
        _layoutGeneration++;
        return true;
    }

    private bool IsLabelFocusRendered(Element element)
    {
        EnsureFresh("label-focus");
        return BoxByElement.TryGetValue(element, out var box)
            && box.Style?.Get(PropertyId.Visibility) is not CssKeyword { Name: "hidden" or "collapse" };
    }

    public bool TryGetBoxSizes(Element element, out BoxSizes sizes)
        => TryGetBoxSizes(element, out sizes, out _);

    public (int Width, int Height)? GetFrameViewportSize(Element frame)
    {
        if (!TryGetFrameViewport(frame, out var rect, out _))
        {
            return null;
        }
        var zoom = FrameStyle(frame)?.EffectiveZoom ?? 1;
        return ((int)Math.Ceiling(rect.Width / zoom), (int)Math.Ceiling(rect.Height / zoom));
    }

    internal ComputedStyle? FrameStyle(Element frame) => BoxByElement.GetValueOrDefault(frame)?.Style;

    internal bool TryGetFrameViewport(Element element, out Rect viewport, out FrameColorScheme scheme)
    {
        if (!TryGetBoxSizes(element, out var sizes, out scheme))
        {
            viewport = default;
            return false;
        }
        viewport = new Rect(0, 0, sizes.ContentWidth, sizes.ContentHeight);
        if (element.LocalName is "object" or "embed" && BoxByElement.TryGetValue(element, out var box) && box is ImageBox image)
        {
            viewport = ReplacedContent.Fit(image, viewport, image.Style);
        }
        return viewport.Width <= int.MaxValue && viewport.Height <= int.MaxValue;
    }

    private bool TryGetBoxSizes(Element element, out BoxSizes sizes, out FrameColorScheme scheme)
    {
        EnsureFresh("resize-observer");
        if (!BoxByElement.TryGetValue(element, out var box))
        {
            sizes = default;
            scheme = default;
            return false;
        }

        scheme = box.Style?.EmbeddedColorScheme ?? default;
        // Resize Observer 1 §3.3.1: a non-replaced inline box has an empty content
        // rect. Atomic inlines share the box kind and have a size.
        if (box.Kind == BoxKind.Inline
            && box.Style?.Get(PropertyId.Display) is not CssKeyword { Name: "inline-block" or "inline-flex" or "inline-grid" or "inline-grid-lanes" })
        {
            sizes = default;
            return true;
        }

        var frame = box.Frame;
        sizes = new BoxSizes(
            BorderWidth: frame.Width,
            BorderHeight: frame.Height,
            ContentWidth: Math.Max(0, frame.Width - box.Border.Horizontal - box.Padding.Horizontal),
            ContentHeight: Math.Max(0, frame.Height - box.Border.Vertical - box.Padding.Vertical),
            PaddingLeft: box.Padding.Left,
            PaddingTop: box.Padding.Top);
        return true;
    }

    public bool TryGetOffsetMetrics(Element element, out OffsetMetrics metrics)
    {
        EnsureFresh("offset-metrics");
        if (!BoxByElement.TryGetValue(element, out var box))
        {
            metrics = default;
            return false;
        }

        // CSSOM View §7: offsetWidth/offsetHeight span every fragment, and
        // offsetLeft/offsetTop locate the first. clientWidth/clientHeight are
        // the padding box, zero for an inline box.
        // Transforms do not change them (CSSOM View §7 "ignoring any transforms").
        _fragmentScratch.Clear();
        BoxGeometry.AppendFragments(box, _fragmentScratch);
        var first = _fragmentScratch.Count > 0 ? _fragmentScratch[0] : default;
        var bounds = OffsetBounds(_fragmentScratch);
        if (SplitBoxes.TryGetValue(element, out var pieces))
        {
            var origin = _geometry.ToLayout(box, 0, 0);
            foreach (var piece in pieces)
            {
                _fragmentScratch.Clear();
                BoxGeometry.AppendFragments(piece, _fragmentScratch);
                var pieceOrigin = _geometry.ToLayout(piece, 0, 0);
                var pieceBounds = OffsetBounds(_fragmentScratch);
                if (pieceBounds.Width == 0 || pieceBounds.Height == 0)
                {
                    continue;
                }

                var shifted = new Rect(pieceBounds.X + pieceOrigin.X - origin.X, pieceBounds.Y + pieceOrigin.Y - origin.Y, pieceBounds.Width, pieceBounds.Height);
                bounds = bounds.Width == 0 || bounds.Height == 0 ? shifted : Union(bounds, shifted);
            }
        }

        var (left, top) = OffsetFromOffsetParent(box, first);
        var inline = box is InlineBox inlineBox && Starling.Layout.Inline.InlineBoxFragments.IsFragmented(inlineBox, out _);
        var frame = box.Frame;
        var border = box.Border;
        var zoom = box.Style?.EffectiveZoom ?? 1;
        metrics = new OffsetMetrics(
            OffsetWidth: bounds.Width / zoom,
            OffsetHeight: bounds.Height / zoom,
            OffsetTop: top / zoom,
            OffsetLeft: left / zoom,
            ClientWidth: inline ? 0 : Math.Max(0, frame.Width - border.Horizontal) / zoom,
            ClientHeight: inline ? 0 : Math.Max(0, frame.Height - border.Vertical) / zoom,
            OffsetParent: OffsetParent(box)?.Element);
        return true;
    }

    // The union of the fragments that have an area, or the first fragment.
    private static Rect OffsetBounds(List<Rect> fragments)
    {
        var bounds = default(Rect);
        var any = false;
        foreach (var r in fragments)
        {
            if (r.Width == 0 || r.Height == 0)
            {
                continue;
            }

            bounds = any ? Union(bounds, r) : r;
            any = true;
        }

        return any || fragments.Count == 0 ? bounds : fragments[0];
    }

    private static Rect Union(Rect a, Rect b)
    {
        var left = Math.Min(a.X, b.X);
        var top = Math.Min(a.Y, b.Y);
        return new Rect(left, top, Math.Max(a.Right, b.Right) - left, Math.Max(a.Bottom, b.Bottom) - top);
    }

    /// <summary>
    /// CSSOM View §7 <c>offsetLeft</c>/<c>offsetTop</c>: the border edge of
    /// the first fragment measured from the offset parent's padding edge, or
    /// from the initial containing block when there is no offset parent, in
    /// the unscrolled layout. Like Chromium, a static <c>body</c> offset parent
    /// is not subtracted and a positioned one is subtracted at its border edge.
    /// </summary>
    private (double Left, double Top) OffsetFromOffsetParent(Box box, Rect firstFragment)
    {
        if (IsElement(box, "body"))
        {
            return (0, 0);
        }

        var edge = _geometry.ToLayout(box, firstFragment.X, firstFragment.Y);
        if (OffsetParent(box) is not { } parent)
        {
            return (edge.X, edge.Y);
        }

        var positioned = IsPositioned(parent);
        if (IsElement(parent, "body") && !positioned)
        {
            return (edge.X, edge.Y);
        }

        var parentEdge = IsElement(parent, "body")
            ? _geometry.ToLayout(parent, 0, 0)
            : _geometry.ToLayout(parent, parent.Border.Left, parent.Border.Top);
        return (edge.X - parentEdge.X, edge.Y - parentEdge.Y);
    }

    /// <summary>CSSOM View §7 <c>offsetParent</c>, over the box tree.</summary>
    private static Box? OffsetParent(Box box)
    {
        if (box.Element is not { } element
            || element.ParentNode is Document
            || IsElement(box, "body")
            || box.Style?.Get(PropertyId.Position) is CssKeyword { Name: "fixed" })
        {
            return null;
        }

        var positioned = IsPositioned(box);
        for (var ancestor = box.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (ancestor.Element is null)
            {
                continue;
            }

            if (IsPositioned(ancestor)
                || (box.Style?.Get(PropertyId.Position) is CssKeyword { Name: "absolute" } && box.ContainingBlockBox == ancestor)
                || IsElement(ancestor, "body")
                || (!positioned && (IsElement(ancestor, "td") || IsElement(ancestor, "th") || IsElement(ancestor, "table"))))
            {
                return ancestor;
            }
        }

        return null;
    }

    private static bool IsPositioned(Box box) =>
        box.Style?.Get(PropertyId.Position) is CssKeyword { Name: not "static" };

    private static bool IsElement(Box box, string localName) =>
        box.Element is { Namespace: Element.HtmlNamespace } element && element.LocalName == localName;

    public bool TryGetScrollMetrics(Element element, out ScrollMetrics metrics)
    {
        if (_scrollState is null)
        {
            metrics = default;
            return false;
        }
        // Same up-to-date rule as the offset metrics: a DOM mutation since the
        // last layout forces a re-layout, which re-measures the store before
        // we read it.
        EnsureFresh("scroll-metrics");
        if (_scrollState.TryGet(element, out var s))
        {
            // clientLeft/clientTop = border widths (CSSOM §7; overlay
            // scrollbars, so no scrollbar term). The store keeps only sizes,
            // so the per-side insets come from the box itself.
            double clientLeft = 0, clientTop = 0;
            if (BoxByElement.TryGetValue(element, out var box))
            {
                clientLeft = box.Border.Left;
                clientTop = box.Border.Top;
                if (box.ScrollsInput)
                {
                    if (box.VerticalInput)
                    {
                        clientTop += box.Padding.Top;
                    }
                    else
                    {
                        clientLeft += box.Padding.Left;
                    }
                }
            }
            metrics = new ScrollMetrics(
                ScrollLeft: s.OffsetX,
                ScrollTop: s.OffsetY,
                ScrollWidth: s.OverflowWidth,
                ScrollHeight: s.OverflowHeight,
                ClientWidth: s.ScrollportWidth,
                ClientHeight: s.ScrollportHeight,
                ClientLeft: clientLeft,
                ClientTop: clientTop);
            return true;
        }
        // CSSOM View exposes overflow dimensions even without a scrolling box.
        if (BoxByElement.TryGetValue(element, out var target) && target.Children.Count > 0 && target is not InlineBox)
        {
            var width = Math.Max(0, target.Frame.Width - target.Border.Horizontal);
            var height = Math.Max(0, target.Frame.Height - target.Border.Vertical);
            var size = ScrollOverflowMeasurer.OverflowSize(target, width, height);
            if (size.Width > width || size.Height > height)
            {
                metrics = new ScrollMetrics(0, 0, size.Width, size.Height, width, height, target.Border.Left, target.Border.Top);
                return true;
            }
        }
        metrics = default;
        return false;
    }

    public ScrollMetrics GetRootScrollMetrics()
    {
        if (_scrollState is null)
        {
            return default;
        }

        EnsureFresh("scroll-metrics");
        var s = _scrollState.Root;
        return new ScrollMetrics(
            ScrollLeft: s.OffsetX,
            ScrollTop: s.OffsetY,
            ScrollWidth: s.OverflowWidth,
            ScrollHeight: s.OverflowHeight,
            ClientWidth: s.ScrollportWidth,
            ClientHeight: s.ScrollportHeight);
    }

    /// <summary>Write side of the JS scroll surface: flush layout if
    /// dirty — the same up-to-date rule the offset metrics use, so the clamp
    /// bound reflects the current DOM — then let the store clamp, store, and
    /// flag the pending scroll event. Never triggers a relayout by itself:
    /// the offset is paint/hit-test state, and the repaint rides the store's
    /// pending-event flag, which the shells' frame pump drains.</summary>
    public void SetScrollOffset(Element element, double x, double y)
        => SetScrollDestination(element, x, y, relative: false);

    /// <summary>Document-scroller variant of <see cref="SetScrollOffset"/>
    /// (window.scrollTo / scrollBy, root-element scrollTop/scrollLeft).</summary>
    public void SetRootScrollOffset(double x, double y)
        => SetScrollDestination(null, x, y, relative: false);

    public void SetScrollDestination(Element? element, double x, double y, bool relative)
    {
        if (_scrollState is null)
        {
            return;
        }

        EnsureFresh("scroll-write");
        if (_root is not null)
        {
            _frameTransforms ??= new TransformInputs(FrameStyle, null);
            if (element is null)
            {
                ScrollSnap.MeasureFor(_root, isRoot: true, _scrollState, _frameTransforms);
            }
            else if (BoxByElement.TryGetValue(element, out var box))
            {
                ScrollSnap.MeasureFor(box, isRoot: false, _scrollState, _frameTransforms);
            }
        }

        _scrollState.WriteDestination(element, x, y, relative);
    }

    public IReadOnlyList<Element> HitTestAll(double x, double y)
    {
        EnsureFresh("elementsFromPoint");
        if (_root is null)
        {
            return [];
        }

        var scroll = _scrollState?.Root ?? default;
        var boxes = BoxHitTester.HitTestAll(_root, x + scroll.OffsetX, y + scroll.OffsetY, scroll.OffsetX, scroll.OffsetY,
            _scrollState is null ? null : _scrollState.GetOffset, _scrollState is null ? null : _scrollState.GetStickyShift,
            FrameStyle);
        var elements = new List<Element>();
        var seen = new HashSet<Element>(ReferenceEqualityComparer.Instance);
        foreach (var hit in boxes)
        {
            for (var box = hit; box is not null; box = box.Parent)
            {
                if (box.Element is { } element)
                {
                    if (seen.Add(element))
                    {
                        foreach (var shape in InlineSvgHitTest.Shapes(box, x, y, FrameStyle, _scrollState))
                        {
                            if (seen.Add(shape))
                            {
                                elements.Add(shape);
                            }
                        }

                        elements.Add(element);
                    }

                    break;
                }
            }
        }

        return elements;
    }

    public Element? HitTest(double x, double y)
    {
        EnsureFresh("elementFromPoint");
        if (_root is null)
        {
            return null;
        }

        // The hit tester works in document space, like the pointer path in PageSession.
        var scroll = _scrollState?.Root ?? default;
        var hit = BoxHitTester.HitTest(_root, x + scroll.OffsetX, y + scroll.OffsetY, scroll.OffsetX, scroll.OffsetY,
            _scrollState is null ? null : _scrollState.GetOffset, _scrollState is null ? null : _scrollState.GetStickyShift,
            FrameStyle, index: null);
        return InlineSvgHitTest.Target(hit.Box, x, y, FrameStyle, _scrollState);
    }

    public Starling.Dom.Editing.ICaretLayout? CaretLayout
    {
        get
        {
            EnsureFresh("selection-modify");
            return _root is null ? null : new CaretGeometry(_root);
        }
    }

    public bool MatchMedia(string query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return false;
        }

        // Media features read the viewport and the device, not the box tree.
        EnsureCascadeFresh("matchMedia");
        if (_style is null)
        {
            return false;
        }

        try { return _style.MatchMedia(query); }
        catch { return false; }
    }

    public string GetComputedProperty(Element element, string propertyName)
        => ComputedProperty(element, propertyName, includeAnimations: true);

    public bool UsesDarkColorScheme(Element element)
    {
        EnsureComputedStyleFresh("canvas:color-scheme");
        return _style?.Compute(element, context: null, _cascadeCache)?.UsesDarkColorScheme == true;
    }

    public double? GetLengthUnit(Element element, string unit)
    {
        if (!CssLengthUnitExtensions.TryParse(unit, out var parsed))
        {
            return null;
        }
        const string trigger = "canvas:length";
        EnsureComputedStyleFresh(trigger);
        if (_style?.Compute(element, context: null, _cascadeCache) is not { } computed)
        {
            return null;
        }
        if (MeasureContainerUnits(trigger))
        {
            computed = _style.Compute(element, context: null, _cascadeCache) ?? computed;
        }
        BoxByElement.TryGetValue(element, out var box);
        computed = FrameStyle(element, computed, box);
        return CssCalcResolver.ResolveToPx(new CssLength(1, parsed), computed.LengthContext);
    }

    public string GetTypedComputedProperty(Element element, string propertyName)
        => ComputedProperty(element, propertyName, includeAnimations: true, typed: true);

    public string GetBaseComputedProperty(Element element, string propertyName)
        => ComputedProperty(element, propertyName, includeAnimations: false);

    // The relayout's box-tree build composes every element's style, which is
    // where CSS animations and transitions observe style changes.
    public void FlushStyle() => EnsureFresh("flushStyle");

    private Layout.Block.IntrinsicSizeObserver? _intrinsicSizes;
    private Layout.Position.PositionFallbackObserver? _positionFallbacks;
    private (int Layout, int Offset)? _intrinsicLayout;

    public void SnapshotIntrinsicSizes()
    {
        if (_document is null)
        {
            return;
        }

        if (_scrollSheetVersion != _document.StyleSheetVersion)
        {
            EnsureCascadeFresh("intrinsic-size");
        }
        var trackPositions = _style?.HasPositionFallbacks == true || _positionFallbacks?.HasChoices == true;
        var trackSizes = _style?.HasIntrinsicSizeObservation == true || _intrinsicSizes?.HasSizes == true;
        if (!trackPositions && !trackSizes)
        {
            return;
        }

        EnsureFresh("intrinsic-size");
        var inputs = (_layoutGeneration, _scrollState?.OffsetVersion ?? 0);
        if (_intrinsicLayout == inputs)
        {
            return;
        }

        _intrinsicLayout = inputs;
        if (trackPositions)
        {
            (_positionFallbacks ??= new()).Snapshot(_style, BoxByElement, GeneratedBoxes);
        }
        if (trackSizes && (_intrinsicSizes ??= new()).Snapshot(BoxByElement, Offscreen))
        {
            _document.InvalidateScrollQueries();
            EnsureFresh("intrinsic-size");
        }

        bool Offscreen(Box box)
        {
            if (_style is null || box.Element?.Contains(_document.FocusedElement) == true)
            {
                return false;
            }

            var bounds = _geometry.ToViewport(box).MapBounds(new Rect(0, 0, box.Frame.Width, box.Frame.Height));
            var viewport = _style.MediaContext;
            return bounds.Right < 0 || bounds.Bottom < 0 || bounds.X > viewport.ViewportWidthPx || bounds.Y > viewport.ViewportHeightPx;
        }
    }

    private int _scrollSheetVersion = -1;
    private (int Layout, int Offset)? _sampledScrollInputs;

    public bool SnapshotScrollQueries()
    {
        if (_document is null || _scrollState is null)
        {
            return false;
        }

        if (_scrollSheetVersion != _document.StyleSheetVersion)
        {
            EnsureCascadeFresh("scroll-state");
            _scrollSheetVersion = _document.StyleSheetVersion;
        }

        if (_style?.HasScrollQueries != true)
        {
            return false;
        }

        EnsureFresh("scroll-state");
        var inputs = (_layoutGeneration, _scrollState.OffsetVersion);
        if (_sampledScrollInputs == inputs)
        {
            return false;
        }

        _sampledScrollInputs = inputs;
        var frame = new Dictionary<Element, ScrollQuerySnapshot>(ReferenceEqualityComparer.Instance);
        foreach (var (element, box) in BoxByElement)
        {
            if (box.Style is not { } style || !QueryContainer.HasType(style, "scroll-state"))
            {
                continue;
            }

            var root = element == _document.DocumentElement;
            var state = _scrollState.Root;
            var scrollable = ScrollEdges.None;
            var scroller = root || _scrollState.TryGet(element, out state);
            if (scroller)
            {
                if (root ? _scrollState.ViewportOverflow.X != ViewportOverflowValue.Hidden
                    : style.Get(PropertyId.OverflowX) is CssKeyword { Name: "auto" or "scroll" })
                {
                    scrollable |= (state.OffsetX > state.RangeX.Min ? ScrollEdges.Left : 0)
                        | (state.OffsetX < state.RangeX.Max ? ScrollEdges.Right : 0);
                }

                if (root ? _scrollState.ViewportOverflow.Y != ViewportOverflowValue.Hidden
                    : style.Get(PropertyId.OverflowY) is CssKeyword { Name: "auto" or "scroll" })
                {
                    scrollable |= (state.OffsetY > state.RangeY.Min ? ScrollEdges.Top : 0)
                        | (state.OffsetY < state.RangeY.Max ? ScrollEdges.Bottom : 0);
                }
            }

            var (x, y) = _scrollState.GetStickyShift(element);
            var stuck = (x > 0 ? ScrollEdges.Left : x < 0 ? ScrollEdges.Right : 0)
                | (y > 0 ? ScrollEdges.Top : y < 0 ? ScrollEdges.Bottom : 0);
            frame[element] = new ScrollQuerySnapshot(scrollable, stuck,
                scroller ? _scrollState.LastRelativeScroll(root ? null : element) : null);
        }

        if (!ScrollQuerySnapshot.Publish(_document, frame))
        {
            return false;
        }

        _document.InvalidateScrollQueries();
        EnsureFresh("scroll-state");
        return true;
    }

    private ComputedStyle FrameStyle(Element element, ComputedStyle computed, Box? box)
    {
        if (element.OwnerDocument is not { } document)
        {
            return computed;
        }

        // A cascade-only read after a selector or stylesheet change
        // can still have boxes from a previous layout.
        var frameBase = box?.Style is { EffectiveZoom: 1 } laidOut && StyleEngine.FontDiffers(laidOut, computed)
            && (_document is null || (_laidOutVersion == document.LayoutInvalidationVersion && _laidOutInputs.Frame == _cascadeFrameInputs))
            ? laidOut : computed;
        var compositor = AnimationTimeline.For(document).Compositor;
        var inheritance = compositor.ObserveStyle(element, computed, _cascadeCache);
        return compositor.SampleWithParent(element, frameBase, inheritance);
    }

    private string ComputedProperty(Element element, string propertyName, bool includeAnimations, bool typed = false)
    {
        if (string.IsNullOrEmpty(propertyName))
        {
            return string.Empty;
        }
        // Include the requested property in the trigger so the tag distinguishes
        // a getComputedStyle(...).visibility read (cascade-only, cheap) from a
        // .width read (layout-forcing, the one we care about).
        var trigger = "getComputedStyle:" + propertyName;
        if (s_cascadeOnlyProperties.Contains(propertyName))
        {
            EnsureComputedStyleFresh(trigger);
        }
        else
        {
            EnsureFresh(trigger);
        }

        if (_style is null)
        {
            return string.Empty;
        }

        try
        {
            // Pass the host's CascadeCache so repeated reads on the same
            // element (or descendants sharing an ancestor chain) reuse the
            // ancestor cascades. Without the cache, getComputedStyle in a
            // hot JS loop re-walks the chain per call.
            var computed = _style.Compute(element, context: null, _cascadeCache);
            if (MeasureContainerUnits(trigger))
            {
                computed = _style.Compute(element, context: null, _cascadeCache);
            }
            if (computed is null)
            {
                return string.Empty;
            }

            // Animations and transitions apply at their cascade origins
            // (CSS Cascade 5 §6.1), so the computed value includes them.
            // An animated font on an ancestor or the root changes the
            // element's font-relative values; its laid-out style holds them
            // for the frame.
            var hasBox = BoxByElement.TryGetValue(element, out var box);
            if (includeAnimations)
            {
                computed = FrameStyle(element, computed, box);
            }

            if (includeAnimations && hasBox && box!.AnchorLayout is { } anchor && anchor.AppliesTo(propertyName))
            {
                computed = anchor.Style;
            }

            if (typed)
            {
                return UsedLineHeight(computed, propertyName, typed: true) ?? computed.GetPropertyValue(propertyName);
            }

            if (includeAnimations && hasBox && (UsedSize(box!, computed, propertyName)
                ?? UsedInset(box!, computed, propertyName)
                ?? UsedBoxEdge(box!, computed, propertyName)
                ?? box!.GridPositioningTracks?.ResolvedTrackList(computed, propertyName)) is { } used)
            {
                return used;
            }

            // CSSOM §9 and SVG 2 §7.8: these elements have a used size without a CSS box.
            if (includeAnimations && propertyName is "width" or "height"
                && element is Dom.Svg.SvgRectElement or Dom.Svg.SvgImageElement or Dom.Svg.SvgForeignObjectElement
                && computed.Get(PropertyId.Display) is not CssKeyword { Name: "none" or "contents" }
                && InlineSvgScene.OutermostSvg(element) is { } svg && BoxByElement.TryGetValue(svg, out var outer))
            {
                var (_, _, width, height) = InlineSvgHitTest.ContentBox(outer);
                if (element is Dom.Svg.SvgImageElement && element.OwnerDocument is { } owner
                    && computed.Get(propertyName == "width" ? PropertyId.Width : PropertyId.Height) is CssKeyword { Name: "auto" }
                    && InlineSvgScene.For(owner).Geometry(element, width, height, Dom.Svg.SvgGeometryQuery.Graphics) is { } image)
                {
                    var bounds = image.BoundingBox;
                    return ComputedStyle.ToCssText(new CssLength(propertyName == "width" ? bounds.Width : bounds.Height, CssLengthUnit.Px));
                }

                var basis = SvgViewportSize(element) ?? (width, height);
                var size = propertyName == "width"
                    ? computed.UsedLengthPx(PropertyId.Width, basis.Width, CssResolutionContext.Default)
                    : computed.UsedLengthPx(PropertyId.Height, basis.Height, CssResolutionContext.Default);
                return ComputedStyle.ToCssText(new CssLength(Math.Max(0, size), CssLengthUnit.Px));
            }

            if (includeAnimations && UsedLineHeight(computed, propertyName) is { } lineHeight)
            {
                return lineHeight;
            }

            var transformBox = hasBox ? BoxTransform.Context(box!, computed) : (TransformContext?)null;
            if (!hasBox && propertyName is "transform" or "transform-origin" && element is Dom.Svg.SvgElement)
            {
                if (computed.Get(PropertyId.TransformBox) is CssKeyword { Name: "fill-box" or "content-box" })
                {
                    if (GetSvgGeometry(element, Dom.Svg.SvgGeometryQuery.Graphics) is { } geometry)
                    {
                        var bounds = geometry.BoundingBox;
                        transformBox = new TransformContext(bounds.Width, bounds.Height);
                    }
                }
                else if (computed.Get(PropertyId.TransformBox) is CssKeyword { Name: "view-box" }
                    && SvgViewportSize(element) is { } viewport)
                {
                    transformBox = new TransformContext(viewport.Width, viewport.Height);
                }
            }

            return computed.GetResolvedPropertyValue(propertyName, ParentBoxStyle(element), transformBox,
                generatesBox: hasBox || (computed.Get(PropertyId.Display) is not CssKeyword { Name: "contents" } && !IsInDisplayNoneSubtree(element, computed)));
        }
        catch
        {
            // The cascade engine can throw for elements detached from the
            // document or for properties it doesn't recognise. The binding
            // surface is required not to throw, so fall back to the
            // unknown-property empty-string return.
            return string.Empty;
        }
    }

    public IReadOnlyCollection<string> GetComputedCustomPropertyNames(Element element)
    {
        EnsureComputedStyleFresh("computedStyleMap");
        if (_style is null)
        {
            return [];
        }

        try
        {
            return [.. _style.Compute(element, context: null, _cascadeCache)?.CustomProperties.Keys ?? []];
        }
        catch
        {
            // Detached elements can make the cascade throw; GetComputedProperty falls back the same way.
            return [];
        }
    }

    // The style of the nearest ancestor that generates a box: a
    // display: contents ancestor's children belong to its parent's box.
    // [Spec] CSSOM 6.7.2: width and height resolve to the used value when they
    // apply to the box. They do not apply to a non-replaced inline box.
    private static string? UsedSize(Box box, ComputedStyle style, string propertyName)
    {
        if (((box.Kind == BoxKind.Text || BoxTreeBuilder.IsNonAtomicInline(box)) && box.GridPositioningTracks is null
                && box is not MarkerBox { Position: MarkerPosition.Outside })
            || !PropertyRegistry.TryGetPropertyId(propertyName, out var property)
            || property is not (PropertyId.Width or PropertyId.Height or PropertyId.InlineSize or PropertyId.BlockSize))
        {
            return null;
        }

        var width = StyleEngine.PhysicalProperty(style, property) == PropertyId.Width;
        var size = width ? box.Frame.Width : box.Frame.Height;
        if (style.Get(PropertyId.BoxSizing) is not CssKeyword { Name: "border-box" })
        {
            size -= width ? box.Padding.Horizontal + box.Border.Horizontal : box.Padding.Vertical + box.Border.Vertical;
        }

        return ComputedStyle.ToCssText(new CssLength(Math.Max(0, size) / style.EffectiveZoom, CssLengthUnit.Px));
    }

    // CSSOM §9: percentage edges resolve against the layout containing block,
    // which can be a grid area rather than the parent box.
    private static string? UsedBoxEdge(Box box, ComputedStyle style, string propertyName)
    {
        if (box.Kind == BoxKind.Text || BoxTreeBuilder.IsNonAtomicInline(box) || !PropertyRegistry.TryGetPropertyId(propertyName, out var side))
        {
            return null;
        }

        side = StyleEngine.PhysicalProperty(style, side);
        var padding = side is PropertyId.PaddingTop or PropertyId.PaddingRight or PropertyId.PaddingBottom or PropertyId.PaddingLeft;
        if (!padding && side is not (PropertyId.MarginTop or PropertyId.MarginRight or PropertyId.MarginBottom or PropertyId.MarginLeft)
            || style.Get(side) is CssLength { Unit: CssLengthUnit.Px }
            || style.Get(PropertyId.Display) is CssKeyword { Name: var display } && display.StartsWith("table-", StringComparison.Ordinal)
                && display != "table-caption" && !(padding && display == "table-cell"))
        {
            return null;
        }

        var used = side switch
        {
            PropertyId.PaddingTop => box.Padding.Top,
            PropertyId.PaddingRight => box.Padding.Right,
            PropertyId.PaddingBottom => box.Padding.Bottom,
            PropertyId.PaddingLeft => box.Padding.Left,
            PropertyId.MarginTop => box.Margin.Top,
            PropertyId.MarginRight => box.Margin.Right,
            PropertyId.MarginBottom => box.Margin.Bottom,
            _ => box.Margin.Left,
        };
        return ComputedStyle.ToCssText(new CssLength(used == 0 ? 0 : used / style.EffectiveZoom, CssLengthUnit.Px));
    }

    // CSSOM §9. In-flow percentages use the content box. An absolute or
    // fixed box uses its positioning containing block's padding box.
    private string? UsedInset(Box box, ComputedStyle style, string propertyName)
    {
        if (style.PositionScheme == PositionScheme.Static || !PropertyRegistry.TryGetPropertyId(propertyName, out var side))
        {
            return null;
        }

        if (side is PropertyId.InsetInlineStart or PropertyId.InsetInlineEnd or PropertyId.InsetBlockStart or PropertyId.InsetBlockEnd)
        {
            side = StyleEngine.PhysicalProperty(style, side);
        }

        if (side is not (PropertyId.Top or PropertyId.Right or PropertyId.Bottom or PropertyId.Left))
        {
            return null;
        }

        var positioned = style.PositionScheme is PositionScheme.Absolute or PositionScheme.Fixed;
        var viewport = new Size(_style!.MediaContext.ViewportWidthPx, _style.MediaContext.ViewportHeightPx);
        var parent = box.ContainingBlockBox;
        var horizontal = side is PropertyId.Left or PropertyId.Right;
        var extent = horizontal ? viewport.Width : viewport.Height;
        if (positioned && box.AnchorLayout is { } anchor)
        {
            if ((horizontal ? anchor.ZeroX : anchor.ZeroY) && style.Get(side) is CssKeyword { Name: "auto" })
            {
                return "0px";
            }
            extent = horizontal ? anchor.ContainingBlock.Width : anchor.ContainingBlock.Height;
        }
        else if (style.PositionScheme == PositionScheme.Sticky)
        {
            var basis = Layout.Position.StickyLayout.PercentageBasis(Layout.Position.StickyLayout.ScrollContainerOf(box), viewport);
            extent = horizontal ? basis.Width : basis.Height;
        }
        else if (parent is not null)
        {
            extent = horizontal ? parent.Frame.Width - parent.Border.Horizontal : parent.Frame.Height - parent.Border.Vertical;
            if (!positioned)
            {
                extent -= horizontal ? parent.Padding.Horizontal : parent.Padding.Vertical;
            }
        }

        var length = Layout.Block.BlockLayout.ResolveLength(style, side, extent, viewport, allowAuto: true);
        if (length is null)
        {
            if (style.PositionScheme == PositionScheme.Sticky)
            {
                return null;
            }

            if (positioned)
            {
                var (x, y) = BoxCoordinates.LayoutOrigin(box);
                if (parent is not null)
                {
                    var (parentX, parentY) = BoxCoordinates.LayoutOrigin(parent);
                    x -= parentX + parent.Border.Left;
                    y -= parentY + parent.Border.Top;
                }

                length = side switch
                {
                    PropertyId.Top => y - box.Margin.Top,
                    PropertyId.Left => x - box.Margin.Left,
                    PropertyId.Bottom => extent - y - box.Frame.Height - box.Margin.Bottom,
                    _ => extent - x - box.Frame.Width - box.Margin.Right,
                };
            }
            else
            {
                var opposite = side switch
                {
                    PropertyId.Top => PropertyId.Bottom,
                    PropertyId.Right => PropertyId.Left,
                    PropertyId.Bottom => PropertyId.Top,
                    _ => PropertyId.Right,
                };
                length = -Layout.Block.BlockLayout.ResolveLength(style, opposite, extent, viewport, allowAuto: true) ?? 0;
            }
        }

        return ComputedStyle.ToCssText(new CssLength(length.Value == 0 ? 0 : length.Value, CssLengthUnit.Px));
    }

    // [Spec] CSSOM 9: line-height resolves to normal or to its used value. A
    // number or a percentage scales the font size.
    private static string? UsedLineHeight(ComputedStyle style, string propertyName, bool typed = false)
    {
        if (!propertyName.Equals("line-height", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        double? factor = style.Get(PropertyId.LineHeight) switch
        {
            // Percentages compute to a length. A unitless multiplier
            // remains a number until the used value is requested.
            CssNumber number when !typed => number.Value,
            CssPercentage percentage => percentage.Value / 100,
            _ => null,
        };
        return factor is { } scale && style.Get(PropertyId.FontSize) is CssLength { Unit: CssLengthUnit.Px } fontSize
            ? ComputedStyle.ToCssText(new CssLength(scale * fontSize.Value, CssLengthUnit.Px))
            : null;
    }

    // True when the element or a flat tree ancestor has display: none. The
    // element and its pseudo-elements then generate no box.
    private bool IsInDisplayNoneSubtree(Element element, ComputedStyle style)
    {
        if (style.Get(PropertyId.Display) is CssKeyword { Name: "none" })
        {
            return true;
        }

        for (var ancestor = FlatTree.InheritanceParent(element); ancestor is not null; ancestor = FlatTree.InheritanceParent(ancestor))
        {
            if (_style!.Compute(ancestor, context: null, _cascadeCache)?.Get(PropertyId.Display) is CssKeyword { Name: "none" })
            {
                return true;
            }
        }

        return false;
    }

    private ComputedStyle? ParentBoxStyle(Element element)
    {
        for (var parent = element.ParentElement; parent is not null; parent = parent.ParentElement)
        {
            var style = _style!.Compute(parent, context: null, _cascadeCache);
            if (style?.Get(PropertyId.Display) is not CssKeyword { Name: "contents" })
            {
                return style;
            }
        }

        return null;
    }

    // The cascade supplies the pseudo-element style. Size queries may first need layout.
    public string GetComputedPseudoProperty(Element element, string pseudoElement, string propertyName)
        => GetComputedPseudoProperty(element, pseudoElement, argument: null, propertyName);

    public string GetComputedPseudoProperty(Element element, string pseudoElement, string? argument, string propertyName)
    {
        if (string.IsNullOrEmpty(propertyName))
        {
            return string.Empty;
        }

        var trigger = "getComputedStyle::" + pseudoElement + ":" + propertyName;
        var kind = PseudoElementHelpers.FromName(pseudoElement);
        // Generated boxes can also be anchored or select a position fallback.
        var sized = kind is PseudoElement.Before or PseudoElement.After or PseudoElement.Marker or PseudoElement.Backdrop
            && PropertyRegistry.TryGetPropertyId(propertyName, out var id)
            && id is PropertyId.Width or PropertyId.Height or PropertyId.InlineSize or PropertyId.BlockSize
                or PropertyId.MinWidth or PropertyId.MinHeight or PropertyId.MaxWidth or PropertyId.MaxHeight
                or PropertyId.Left or PropertyId.Right or PropertyId.Top or PropertyId.Bottom
                or PropertyId.InsetInlineStart or PropertyId.InsetInlineEnd or PropertyId.InsetBlockStart or PropertyId.InsetBlockEnd
                or PropertyId.MarginTop or PropertyId.MarginBottom or PropertyId.MarginLeft or PropertyId.MarginRight
                or PropertyId.MarginInlineStart or PropertyId.MarginInlineEnd or PropertyId.MarginBlockStart or PropertyId.MarginBlockEnd
                or PropertyId.PositionArea or PropertyId.PositionAnchor or PropertyId.AlignSelf or PropertyId.JustifySelf
                or PropertyId.GridTemplateColumns or PropertyId.GridTemplateRows;
        if (sized)
        {
            EnsureFresh(trigger);
        }
        else
        {
            EnsureComputedStyleFresh(trigger);
        }

        if (_style is null)
        {
            return string.Empty;
        }

        try
        {
            var elementStyle = _style.Compute(element, context: null, _cascadeCache);
            var pseudo = _style.ComputePseudoElement(element, kind, elementStyle, baseContext: null, argument);
            if (MeasureContainerUnits(trigger))
            {
                elementStyle = _style.Compute(element, context: null, _cascadeCache);
                pseudo = _style.ComputePseudoElement(element, kind, elementStyle, baseContext: null, argument);
            }
            if (pseudo is not null && element.OwnerDocument is { } document)
            {
                pseudo = AnimationTimeline.For(document).Compositor.SamplePseudoElement(element, kind, pseudo, elementStyle);
            }

            if (pseudo is null)
            {
                return string.Empty;
            }

            // [Spec] CSSOM 9: a pseudo-element with display: none or contents has no used size.
            if (sized && pseudo.Get(PropertyId.Display) is not CssKeyword { Name: "none" or "contents" })
            {
                var box = kind == PseudoElement.Marker && BoxByElement.TryGetValue(element, out var item)
                    ? BoxTreeBuilder.ExistingMarker(item) : GeneratedBoxes.GetValueOrDefault((element, kind));
                if (box?.AnchorLayout is { } layout && layout.AppliesTo(propertyName))
                {
                    pseudo = layout.Style;
                }
                if (box is not null && (UsedSize(box, pseudo, propertyName)
                    ?? UsedInset(box, pseudo, propertyName)
                    ?? UsedBoxEdge(box, pseudo, propertyName)
                    ?? box.GridPositioningTracks?.ResolvedTrackList(pseudo, propertyName)) is { } size)
                {
                    return size;
                }
            }

            var parentBox = elementStyle.Get(PropertyId.Display) is CssKeyword { Name: "contents" }
                ? ParentBoxStyle(element) : elementStyle;
            return UsedLineHeight(pseudo, propertyName)
                ?? pseudo.GetResolvedPropertyValue(propertyName, parentBox, transformBox: null, generatesBox: !IsInDisplayNoneSubtree(element, elementStyle));
        }
        catch
        {
            // Same contract as GetComputedProperty: a binding read never throws.
            return string.Empty;
        }
    }
}
