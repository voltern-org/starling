using Starling.Dom;

// NOTE: this type lives physically in the engine-neutral seam project
// (Starling.Js.Hosting) but keeps its original namespace (Starling.Bindings) so
// both backends and the engine reach it without churn. It depends only on
// Starling.Dom, which the seam already references, so neither JS backend has to
// reference the other's bindings to consult the layout host. See DESIGN.md.
namespace Starling.Bindings;

/// <summary>
/// Pluggable host for layout-readback APIs (<c>getBoundingClientRect</c>,
/// <c>offsetWidth</c>/<c>offsetHeight</c>, <c>getComputedStyle</c>). The
/// engine builds a pre-script layout and injects an implementation through
/// <see cref="Starling.Js.Hosting.ScriptSessionOptions.LayoutHost"/>; the
/// bindings consult it when JS asks for layout dimensions or computed style.
/// When no host is installed the bindings fall through to spec-permitted zeros
/// and empty strings (matches a never-laid-out document).
/// </summary>
/// <remarks>
/// A read that needs layout lays the document out first when a DOM change
/// made the held layout stale. Every rect is a <see cref="ViewportRect"/>.
/// </remarks>
public interface ILayoutHost
{
    /// <summary>Registers font loads required by current text before script reads the font set's ready promise.</summary>
    void RequestFontsForLayout() { }

    /// <summary>CSSOM View <c>getBoundingClientRect</c>: the union of the
    /// element's client rects. Returns <c>false</c> when the element has no
    /// box, as for <c>display: none</c> or a detached element.</summary>
    bool TryGetBoundingClientRect(Element element, out ViewportRect rect);

    /// <summary>The element's bounding rect without the sticky translation.
    /// Default: the painted bounding rect.</summary>
    bool TryGetBoundingClientRectWithoutSticky(Element element, out ViewportRect rect) => TryGetBoundingClientRect(element, out rect);

    /// <summary>CSSOM View <c>getClientRects</c>: appends one border-box rect
    /// per box fragment of <paramref name="element"/>, one per line for a
    /// <c>display: inline</c> box. Appends nothing when the element has no box.
    /// Default: the bounding rect as the only fragment.</summary>
    void GetClientRects(Element element, List<ViewportRect> rects)
    {
        if (TryGetBoundingClientRect(element, out var rect))
        {
            rects.Add(rect);
        }
    }

    /// <summary>Appends one rect per line for the characters of
    /// <paramref name="text"/> in the UTF-16 range
    /// [<paramref name="start"/>, <paramref name="end"/>), in content order.
    /// Each spans the selected glyphs' advance and the font's content area.
    /// When <paramref name="start"/> equals <paramref name="end"/>, appends one
    /// zero-width rect at that boundary. Appends nothing when none of those
    /// characters is rendered. Default:
    /// nothing rendered.</summary>
    void GetTextClientRects(Text text, int start, int end, List<ViewportRect> rects)
    {
    }

    /// <summary>Appends viewport boxes for the control's value, or a caret for equal UTF-16 offsets.</summary>
    void GetValueClientRects(Element control, int start, int end, List<ViewportRect> rects)
    {
    }

    /// <summary>Text before whitespace processing, or null when the element's
    /// text-transform applies throughout. Resolving pseudo-elements can force layout.</summary>
    string? GetPseudoTransformedText(Text text) => null;

    /// <summary>
    /// Geometry Interfaces <c>getBoxQuads</c>: appends one quad per box
    /// fragment of <paramref name="node"/>, an element or a text node, after
    /// every transform. The points are in the border-box space of
    /// <paramref name="relativeTo"/>'s first box, or in the viewport when it
    /// is null or a document. Appends nothing when either node has no box.
    /// Default: the client rects of an element, in the viewport.
    /// </summary>
    void GetBoxQuads(Node node, QuadBox box, Node? relativeTo, List<GeometryQuad> quads)
    {
        if (node is not Element element || relativeTo is Element or Text)
        {
            return;
        }

        var rects = new List<ViewportRect>();
        GetClientRects(element, rects);
        foreach (var r in rects)
        {
            quads.Add(new GeometryQuad(new(r.Left, r.Top), new(r.Right, r.Top), new(r.Right, r.Bottom), new(r.Left, r.Bottom)));
        }
    }

    /// <summary>
    /// The bounding box of <paramref name="element"/>'s border-box fragments
    /// in the border-box space of its ancestor <paramref name="ancestor"/>,
    /// after every transform between them and the ancestor's own scroll
    /// offset. The ancestor's transforms do not apply, so the box is in the
    /// units the ancestor scrolls in. Returns <c>false</c> when either has no
    /// box. Default: the offset between their client rects.
    /// </summary>
    bool TryGetBoundsInAncestor(Element element, Element ancestor, out ViewportRect bounds)
    {
        if (TryGetBoundingClientRect(element, out var target) && TryGetBoundingClientRect(ancestor, out var box))
        {
            bounds = new ViewportRect(target.X - box.X, target.Y - box.Y, target.Width, target.Height);
            return true;
        }

        bounds = default;
        return false;
    }

    /// <summary>The element's bounds in its ancestor's space without sticky translation.
    /// Default: the painted bounds in the ancestor.</summary>
    bool TryGetBoundsInAncestorWithoutSticky(Element element, Element ancestor, out ViewportRect bounds)
        => TryGetBoundsInAncestor(element, ancestor, out bounds);

    /// <summary>
    /// Geometry Interfaces <c>convertPointFromNode</c>: maps the point
    /// (<paramref name="x"/>, <paramref name="y"/>), relative to the
    /// <paramref name="fromBox"/> edge of <paramref name="from"/>'s first box
    /// fragment, to the same point relative to the <paramref name="toBox"/>
    /// edge of <paramref name="to"/>'s first box fragment, through every
    /// transform. A document stands for the viewport. Returns <c>false</c>
    /// when an element or text node has no box. Default: <c>false</c>.
    /// </summary>
    bool TryConvertPoint(Node from, QuadBox fromBox, Node to, QuadBox toBox, double x, double y, out GeometryPoint point)
    {
        point = default;
        return false;
    }

    /// <summary>
    /// Maps the viewport point (<paramref name="x"/>, <paramref name="y"/>)
    /// into the border-box space of <paramref name="element"/>'s first box,
    /// undoing every transform. Returns <c>false</c> when the element has no
    /// box or its plane is edge-on at the point. Default: the offset from the
    /// bounding rect's corner.
    /// </summary>
    bool TryMapToBox(Element element, double x, double y, out double localX, out double localY)
    {
        if (TryGetBoundingClientRect(element, out var rect))
        {
            localX = x - rect.X;
            localY = y - rect.Y;
            return true;
        }

        localX = 0;
        localY = 0;
        return false;
    }

    /// <summary>Changes whenever a box may have moved: a new layout, a DOM
    /// change the held layout does not reflect yet, or a scroll offset write.
    /// Observers compare it to skip work when nothing moved.</summary>
    GeometryVersion GeometryVersion { get; }

    /// <summary>Intersection Observer §3.2.8 root intersection rectangle of an
    /// element root: its padding area when it clips its content, else its
    /// border box. Returns <c>false</c> when the element has no box. Default:
    /// the bounding rect.</summary>
    bool TryGetIntersectionRootRect(Element root, out ViewportRect rect) => TryGetBoundingClientRect(root, out rect);

    /// <summary>Intersection Observer §3.2.8 "compute the intersection of a
    /// target element and the root" up to, not including, the root
    /// intersection rectangle: the target's bounding rect clipped by each
    /// content clip in its containing block chain below <paramref name="root"/>,
    /// or below the viewport when <paramref name="root"/> is null. Each scroll
    /// container's clip grows by <paramref name="scrollMargin"/>. Null when
    /// the target has no box or <paramref name="root"/> is not in its
    /// containing block chain. Default: the bounding rect, unclipped.</summary>
    IntersectionGeometry? ComputeIntersection(Element target, Element? root, Starling.Js.Hosting.IntersectionMargin scrollMargin) =>
        TryGetBoundingClientRect(target, out var rect) ? new IntersectionGeometry(rect, rect) : null;

    /// <summary>
    /// [Spec] SVG 2 §8: the geometry of <paramref name="element"/>, an element
    /// inside an inline svg, in the current layout. Null when unavailable.
    /// </summary>
    ISvgGeometry? GetSvgGeometry(Element element, Dom.Svg.SvgGeometryQuery query) => null;

    /// <summary>Metrics modelled on the HTMLElement layout
    /// properties: <c>offsetWidth</c> / <c>offsetHeight</c> include the
    /// border box; <c>offsetTop</c> / <c>offsetLeft</c> are relative to
    /// the offset parent.</summary>
    bool TryGetOffsetMetrics(Element element, out OffsetMetrics metrics);

    /// <summary>Resolved value of <paramref name="propertyName"/> on
    /// <paramref name="element"/>, formatted for CSS-text serialization
    /// (e.g. <c>"16px"</c>, <c>"rgb(0, 0, 0)"</c>). Returns
    /// <c>string.Empty</c> when the property is unknown or the element
    /// has no computed style.</summary>
    string GetComputedProperty(Element element, string propertyName);

    /// <summary>The scheme used to resolve system colors and light-dark().</summary>
    bool UsesDarkColorScheme(Element element) => false;

    /// <summary>The CSS pixels in one length unit at this element, or null without a live style.</summary>
    double? GetLengthUnit(Element element, string unit) => null;

    /// <summary>Computed value for CSS Typed OM, before CSSOM substitutes
    /// used values such as layout dimensions and current colors.</summary>
    string GetTypedComputedProperty(Element element, string propertyName)
        => GetComputedProperty(element, propertyName);

    /// <summary>Computed value of <paramref name="propertyName"/> on
    /// <paramref name="element"/> before animations and transitions apply,
    /// formatted as <see cref="GetComputedProperty"/> formats it. Default:
    /// empty, meaning unknown.</summary>
    string GetBaseComputedProperty(Element element, string propertyName) => string.Empty;

    /// <summary>Applies pending style changes the way a computed-style read
    /// does, which starts, updates and cancels CSS animations and transitions.
    /// Default: nothing to apply.</summary>
    void FlushStyle()
    {
    }

    /// <summary>Sample scroll query containers after animation callbacks and before resize observations.</summary>
    bool SnapshotScrollQueries() => false;

    /// <summary>Record intrinsic sizes after animation callbacks and before resize observations.</summary>
    void SnapshotIntrinsicSizes() { }

    /// <summary>Computed value of <paramref name="propertyName"/> on the
    /// <paramref name="pseudoElement"/> (<c>"before"</c>, <c>"after"</c> or
    /// <c>"marker"</c>) of <paramref name="element"/>, formatted as
    /// <see cref="GetComputedProperty"/> formats it. Default: empty.</summary>
    string GetComputedPseudoProperty(Element element, string pseudoElement, string propertyName) => string.Empty;

    /// <summary>Reads a pseudo-element property with its decoded argument,
    /// such as the name in <c>::highlight(name)</c>.</summary>
    string GetComputedPseudoProperty(Element element, string pseudoElement, string? argument, string propertyName)
        => argument is null ? GetComputedPseudoProperty(element, pseudoElement, propertyName) : string.Empty;

    /// <summary>The names of the custom properties with a computed value on
    /// <paramref name="element"/>, in no particular order. Default: empty.</summary>
    IReadOnlyCollection<string> GetComputedCustomPropertyNames(Element element) => [];

    /// <summary>Scroll metrics for <paramref name="element"/>'s scroll
    /// container, read from the engine session's scroll store:
    /// offsets clamped to the legal range,
    /// scrollport (padding box) and scrollable overflow from the last layout.
    /// Returns <c>false</c> when the element is not a scroll container — the
    /// bindings then fall back to today's zeros / padding-box aliases. The
    /// default implementation reports no scroll state, so hosts that predate
    /// the store keep compiling unchanged.</summary>
    bool TryGetScrollMetrics(Element element, out ScrollMetrics metrics)
    {
        metrics = default;
        return false;
    }

    /// <summary>The document scroller's metrics — backs
    /// <c>window.scrollX/scrollY</c> and the document element's
    /// <c>scrollWidth</c>/<c>scrollHeight</c>. Default: all zeros (a
    /// never-scrolled, never-measured document).</summary>
    ScrollMetrics GetRootScrollMetrics() => default;

    /// <summary>Axes in which scrolling the viewport can move this element.</summary>
    (bool X, bool Y) RootScrollAxes(Element element) => (true, true);

    /// <summary>Write side of the element scroll surface (the
    /// <c>scrollTop</c>/<c>scrollLeft</c> setters, <c>scrollTo</c>,
    /// <c>scrollBy</c>, <c>scrollIntoView</c>).
    /// Flush layout if dirty (the same
    /// up-to-date rule the offset metrics use), clamp to the legal range,
    /// store, flag the pending scroll event — and never relayout. The repaint
    /// rides the store's pending-event flag, which the shells' frame pump
    /// drains. Writes to a non-scroller clamp to (0,0), CSSOM's no-op.
    /// Default: ignored, so hosts that predate the store keep compiling.</summary>
    void SetScrollOffset(Element element, double x, double y)
    {
    }

    /// <summary>Document-scroller variant of <see cref="SetScrollOffset"/> —
    /// backs <c>window.scrollTo</c>/<c>scrollBy</c> and the root element's
    /// <c>scrollTop</c>/<c>scrollLeft</c> setters. Default: ignored.</summary>
    void SetRootScrollOffset(double x, double y)
    {
    }

    /// <summary>Resolved CSS pixel offsets for scrollTo or scrollBy. Null targets the viewport.</summary>
    void SetScrollDestination(Element? element, double x, double y, bool relative)
    {
        if (element is null)
        {
            SetRootScrollOffset(x, y);
        }
        else
        {
            SetScrollOffset(element, x, y);
        }
    }

    /// <summary>Evaluates a CSS media query string (e.g. <c>"(max-width:
    /// 768px)"</c>) against the document's media context — viewport size,
    /// color scheme, etc. — backing <c>window.matchMedia(q).matches</c>.
    /// Returns <c>false</c> for an unparseable query or when no style context
    /// is available.</summary>
    bool MatchMedia(string query);

    /// <summary>True when the held layout reflects the current DOM, so a read
    /// does not start a layout pass. Hosts without a lazy layout are always
    /// current.</summary>
    bool IsLayoutCurrent => true;

    /// <summary>Border-box and content-box sizes of <paramref name="element"/>'s
    /// box, in CSS px. Returns <c>false</c> when the element has no box.
    /// A non-replaced inline box reports zero sizes. Default: no boxes.</summary>
    bool TryGetBoxSizes(Element element, out BoxSizes sizes)
    {
        sizes = default;
        return false;
    }

    /// <summary>The embedded document's viewport, in CSS pixels. The
    /// default is the frame's content box before object fitting.</summary>
    (int Width, int Height)? GetFrameViewportSize(Element frame)
        => TryGetBoxSizes(frame, out var box)
            ? ((int)Math.Round(box.ContentWidth), (int)Math.Round(box.ContentHeight)) : null;

    /// <summary>
    /// The element whose box is topmost at a viewport point, or null when no
    /// box is there or the host cannot hit-test.
    /// </summary>
    Element? HitTest(double x, double y) => null;

    /// <summary>
    /// The element of every box at a viewport point, topmost first, each
    /// once. Empty when no box is there. Default: empty, as a host that
    /// cannot hit-test finds no box.
    /// </summary>
    IReadOnlyList<Element> HitTestAll(double x, double y) => [];

    /// <summary>Caret geometry for line moves of <c>Selection.modify()</c>, or null when the
    /// host cannot place carets. Default: null.</summary>
    Starling.Dom.Editing.ICaretLayout? CaretLayout => null;

    /// <summary>The host for script in the window of <paramref name="document"/>, which the frame element
    /// <paramref name="frame"/> of this host's document shows. Its viewport follows <see cref="GetFrameViewportSize"/>.
    /// Null when the host lays out no frame documents, or the frame does not show that document.
    /// Default: null.</summary>
    ILayoutHost? ForFrame(Element frame, Document document) => null;
}

/// <summary>Box sizes returned by <see cref="ILayoutHost.TryGetBoxSizes"/>, in
/// CSS px. <c>PaddingLeft</c>/<c>PaddingTop</c> locate the content box inside
/// the padding box.</summary>
public readonly record struct BoxSizes(
    double BorderWidth,
    double BorderHeight,
    double ContentWidth,
    double ContentHeight,
    double PaddingLeft,
    double PaddingTop);

/// <summary>CSSOM View <c>CSSBoxType</c>: the box edge a quad follows.</summary>
public enum QuadBox
{
    Unknown = 0,
    Margin,
    Border,
    Padding,
    Content,
}

/// <summary>A point of a <see cref="GeometryQuad"/>, in CSS px.</summary>
public readonly record struct GeometryPoint(double X, double Y);

/// <summary>Four corners in the order top-left, top-right, bottom-right,
/// bottom-left of the box before transforms.</summary>
public readonly record struct GeometryQuad(GeometryPoint P1, GeometryPoint P2, GeometryPoint P3, GeometryPoint P4);

/// <summary>See <see cref="ILayoutHost.GeometryVersion"/>.</summary>
public readonly record struct GeometryVersion(long Layout, long Scroll);

/// <summary>A target's bounding rect and what of it remains after the clips
/// between it and the intersection root. <see cref="ClippedRect"/> is null
/// when a clip removes all of it; a rect that only touches a clip's edge
/// remains, with zero area.</summary>
public readonly record struct IntersectionGeometry(ViewportRect TargetRect, ViewportRect? ClippedRect);

/// <summary>A rect in CSS px relative to the viewport's top-left corner,
/// the coordinate space of <c>getBoundingClientRect</c> and
/// <c>MouseEvent.clientX</c>. Document scrolling and the scroll offsets of
/// the containers around a box move it.</summary>
public readonly record struct ViewportRect(double X, double Y, double Width, double Height)
{
    public double Top => Y;
    public double Left => X;
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

/// <summary>CSSOM-View-shaped scroll metrics in CSS px:
/// <c>scrollLeft</c>/<c>scrollTop</c> are the clamped offsets,
/// <c>scrollWidth</c>/<c>scrollHeight</c> the scrollable overflow, and
/// <c>clientWidth</c>/<c>clientHeight</c> the scrollport (padding box; no
/// scrollbar inset — scrollbars are overlay style by decision).
/// <c>clientLeft</c>/<c>clientTop</c> are the border-edge → padding-edge
/// insets (CSSOM <c>clientLeft</c>/<c>clientTop</c>); the
/// <c>scrollIntoView</c> walk uses them to locate the scroll origin inside
/// the border box. Defaulted so pre-existing construction sites and fakes
/// keep compiling.</summary>
public readonly record struct ScrollMetrics(
    double ScrollLeft,
    double ScrollTop,
    double ScrollWidth,
    double ScrollHeight,
    double ClientWidth,
    double ClientHeight,
    double ClientLeft = 0,
    double ClientTop = 0);

/// <summary>HTMLElement-shaped offset / client metrics in CSS px. <see cref="OffsetParent"/> is
/// null when the element has no offset parent.</summary>
public readonly record struct OffsetMetrics(
    double OffsetWidth,
    double OffsetHeight,
    double OffsetTop,
    double OffsetLeft,
    double ClientWidth,
    double ClientHeight,
    Element? OffsetParent);

/// <summary>
/// The geometry of an element inside an inline svg. Points and lengths are
/// in the element's user space, before its own transform applies to them
/// through <see cref="Ctm"/>.
/// </summary>
public interface ISvgGeometry
{
    /// <summary>[Spec] SVG 2 §8.10 the object bounding box, in user space.</summary>
    ViewportRect BoundingBox { get; }

    /// <summary>The map from user space to the outer svg's viewport, in CSS px.</summary>
    AffineMatrix Ctm { get; }

    /// <summary>The map from user space to the client viewport, in CSS px.</summary>
    AffineMatrix ScreenCtm { get; }

    /// <summary>The length of the outline; 0 for an element that is not a shape.</summary>
    double TotalLength { get; }

    /// <summary>The outline point <paramref name="distance"/> along it, clamped to the
    /// outline; null when the path has no point.</summary>
    (double X, double Y)? PointAtLength(double distance);

    /// <summary>True when the point is in the fill area by the element's fill rule.</summary>
    bool IsPointInFill(double x, double y);

    /// <summary>True when the point is in the stroke area by the element's stroke width.</summary>
    bool IsPointInStroke(double x, double y);
}

/// <summary>A 2D affine matrix, named as DOMMatrix names its entries.</summary>
public readonly record struct AffineMatrix(double A, double B, double C, double D, double E, double F);
