using System.Collections.Frozen;
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Transforms;
using Starling.Css.Values;
using Starling.Layout;
using Starling.Layout.Box;
using Starling.Layout.Compositor;
using Starling.Layout.Scroll;
using Starling.Layout.Text;
using Starling.Paint.DisplayList;
using DomElement = Starling.Dom.Element;
using DomNode = Starling.Dom.Node;

namespace Starling.Engine;

/// <summary>
/// Derives page interaction from the laid-out box tree rather than pixels.
/// Hover, link activation, drag selection, and text search are
/// recovered by walking the box tree in document-space CSS px and hit-testing
/// pointer coordinates against it.
/// </summary>
/// <remarks>
/// Coordinates are document-space: the same space the page bitmap is rendered
/// in. The caller maps a pointer position inside the scrolled image view into
/// this space (image-local coordinates already are document-space, since the
/// bitmap is sized to the full document).
/// </remarks>
public static class BoxHitTester
{
    /// <summary>
    /// A text fragment with its absolute (document-space) rectangle. The
    /// optional <see cref="Shaped"/> carries the glyph-level pen positions
    /// produced at layout time so the selection model can map a pointer X
    /// onto a character offset inside the fragment without re-shaping.
    /// </summary>
    public readonly record struct PlacedFragment(
        double X, double Y, double Width, double Height, string Text,
        ShapedRun? Shaped = null);

    /// <summary>The result of hit-testing a point against the box tree.</summary>
    /// <param name="Box">The innermost box containing the point, if any.</param>
    /// <param name="LinkAnchor">
    /// The nearest enclosing <c>&lt;a&gt;</c> element, if the point is inside a
    /// hyperlink. Drives both link activation and the <c>:hover</c> re-cascade.
    /// </param>
    public readonly record struct HitResult(Box? Box, DomElement? LinkAnchor)
    {
        public bool IsHit => Box is not null;
    }

    /// <summary>
    /// Finds the innermost box containing (<paramref name="x"/>,
    /// <paramref name="y"/>) and the nearest enclosing link anchor. Returns an
    /// empty result when the point misses every painted box.
    /// </summary>
    public static HitResult HitTest(BlockBox root, double x, double y)
        => HitTest(root, x, y, viewportX: 0, viewportY: 0, scrollOffsets: null);

    /// <summary>
    /// Hit-tests <paramref name="root"/> at the given page-coordinate point.
    /// The walk mirrors the painter so the result matches what the user sees:
    /// <c>position: fixed</c> subtrees are anchored to the viewport
    /// (<paramref name="viewportX"/>, <paramref name="viewportY"/> = the page
    /// scroll offset), and <c>overflow: scroll | auto</c> containers translate
    /// their descendants by their per-element scroll offset from
    /// <paramref name="scrollOffsets"/>. CSS transforms and overflow clips
    /// apply as the painter applies them, and boxes with
    /// <c>visibility: hidden | collapse</c> or <c>pointer-events: none</c> are
    /// skipped while their descendants are still tested. These rules match
    /// <see cref="Starling.Paint.DisplayList.DisplayListBuilder"/> so a click
    /// on a painted pixel lands on the box that painted that pixel.
    /// </summary>
    public static HitResult HitTest(BlockBox root, double x, double y, double viewportX, double viewportY, Func<DomElement, (double X, double Y)>? scrollOffsets)
        => HitTest(root, x, y, viewportX, viewportY, scrollOffsets, stickyShifts: null, static b => b.Style, index: null);

    /// <summary>
    /// Hit-test overload that also mirrors the painter's <c>position: sticky</c>
    /// shift: a sticky box's frame stays at its natural
    /// layout position, and <paramref name="stickyShifts"/> (the scroll store's
    /// <c>GetStickyShift</c>) supplies the paint-time translation, so a click
    /// on the stuck position lands on the sticky element. <paramref name="styleOf"/>
    /// is the style each box paints with in the current frame, the same source
    /// the painter's style override reads, so animated transforms,
    /// <c>visibility</c> and <c>pointer-events</c> hit where they paint.
    /// </summary>
    /// <remarks><paramref name="index"/>, when given, keeps the paint steps this test collects and serves
    /// them to later tests; its key must change whenever the tree, a box's geometry, a scroll offset or
    /// a property <see cref="StackingOrder.ChangesContexts"/> names changes.</remarks>
    public static HitResult HitTest(BlockBox root, double x, double y, double viewportX, double viewportY, Func<DomElement, (double X, double Y)>? scrollOffsets, Func<DomElement, (double X, double Y)>? stickyShifts, Func<Box, ComputedStyle?> styleOf, HitIndex? index)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(styleOf);

        var query = new HitQuery(x, y, viewportX, viewportY, new TransformInputs(styleOf, scrollOffsets), stickyShifts, AllHits: null) { Index = index };
        return HitStackingContext(root, query, originX: 0, originY: 0, clips: null) is PointerHit.Content { Box: var hit }
            ? new HitResult(hit, FindLinkAnchor(hit))
            : new HitResult(null, null);
    }

    /// <summary>
    /// What a press at the page-coordinate point hits, by the rules of
    /// <see cref="HitTest(BlockBox, double, double, double, double, Func{DomElement, ValueTuple{double, double}}?,
    /// Func{DomElement, ValueTuple{double, double}}?, Func{Box, ComputedStyle?}, HitIndex?)"/>, with the overlay
    /// scrollbars that <paramref name="scrollbars"/> places. A scroll container's bar is hit where it paints topmost,
    /// in paint order and inside the clips around it, and the viewport's bar is hit over all content. Across its axis
    /// a bar is hit in the strip <see cref="ScrollbarGeometry.Bar.HitArea"/> gives. Along it, the thumb is hit, and
    /// the rest of the track only where the track paints. Null when the point hits nothing. <paramref name="viewportWidth"/> and <paramref name="viewportHeight"/>, in CSS px,
    /// place the viewport's bars.
    /// </summary>
    internal static PointerHit? HitTestPointer(BlockBox root, double x, double y, double viewportX, double viewportY,
        double viewportWidth, double viewportHeight, ScrollStateStore scrollbars,
        Func<DomElement, (double X, double Y)>? scrollOffsets, Func<DomElement, (double X, double Y)>? stickyShifts,
        Func<Box, ComputedStyle?> styleOf)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(scrollbars);
        ArgumentNullException.ThrowIfNull(styleOf);

        // [Spec] CSS Scrollbars 1 §2 and §3: the root element's scrollbar-width and scrollbar-color apply to the viewport.
        if (styleOf(root) is { } rootStyle && ScrollbarStyle.ForViewport(rootStyle, scrollbars.ViewportOverflow) is { } viewportBar
            && BarAt(ScrollbarGeometry.Of(new Rect(0, 0, viewportWidth, viewportHeight), scrollbars.Root, viewportBar),
                viewportBar, x - viewportX, y - viewportY, ScrollbarOwner.Viewport.Instance) is { } bar)
        {
            return bar;
        }

        var query = new HitQuery(x, y, viewportX, viewportY, new TransformInputs(styleOf, scrollOffsets), stickyShifts, AllHits: null)
        {
            Scrollbars = scrollbars,
        };
        return HitStackingContext(root, query, originX: 0, originY: 0, clips: null);
    }

    /// <summary>
    /// Every box that is a hit target at the page-coordinate point, topmost
    /// first, by the rules of the single-hit overload. A box can appear more
    /// than once when it paints in more than one step.
    /// </summary>
    public static IReadOnlyList<Box> HitTestAll(BlockBox root, double x, double y, double viewportX, double viewportY, Func<DomElement, (double X, double Y)>? scrollOffsets, Func<DomElement, (double X, double Y)>? stickyShifts, Func<Box, ComputedStyle?> styleOf)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(styleOf);

        var hits = new List<Box>();
        HitStackingContext(root, new HitQuery(x, y, viewportX, viewportY, new TransformInputs(styleOf, scrollOffsets), stickyShifts, hits), originX: 0, originY: 0, clips: null);
        return hits;
    }

    /// <summary>When <see cref="AllHits"/> is set, the walk records every hit
    /// there and continues past the topmost one. <see cref="Scrollbars"/>, when
    /// set, places the scroll containers' bars, which the walk then hits.
    /// <see cref="Plane"/> maps the plane the point is in to page coordinates.</summary>
    private sealed record HitQuery(
        double X,
        double Y,
        double ViewportX,
        double ViewportY,
        TransformInputs Frame,
        Func<DomElement, (double X, double Y)>? StickyShifts,
        List<Box>? AllHits)
    {
        public HitIndex? Index { get; init; }

        public ScrollStateStore? Scrollbars { get; init; }

        public TransformMatrix? Plane { get; init; }
    }

    /// <summary>
    /// The paint steps of each stacking context a hit test collected, with the
    /// bounds a step's own content can be hit in, kept for later hit tests while
    /// the key given to <see cref="KeyTo"/> holds.
    /// </summary>
    public sealed class HitIndex
    {
        private readonly Dictionary<Box, IndexedContext> _contexts = new(ReferenceEqualityComparer.Instance);
        private object? _key;

        /// <summary>Drops the kept steps unless <paramref name="key"/> equals the last key.</summary>
        public void KeyTo(object key)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (!Equals(_key, key))
            {
                _contexts.Clear();
                _key = key;
            }
        }

        /// <summary>Drops the kept steps and the key, releasing the boxes they hold.</summary>
        public void Clear()
        {
            _contexts.Clear();
            _key = null;
        }

        internal IndexedStep[] StepsOf(Box box, double frameX, double frameY, HitFrame? clips, TransformInputs frame)
        {
            if (_contexts.TryGetValue(box, out var kept) && kept.FrameX == frameX && kept.FrameY == frameY && Equals(kept.Clips, clips))
            {
                return kept.Steps;
            }

            var steps = CollectSteps(box, frameX, frameY, clips, frame, bounded: true);
            _contexts[box] = new IndexedContext(frameX, frameY, clips, steps);
            return steps;
        }

        private sealed record IndexedContext(double FrameX, double FrameY, HitFrame? Clips, IndexedStep[] Steps);
    }

    /// <summary>A paint step in the state it is hit in after its escapes. For own content,
    /// <c>Bounds</c> holds every point that can hit it, or is null when not measured.</summary>
    internal readonly record struct IndexedStep(PaintStepKind Kind, Box Box, HitState State, Rect? Bounds);

    private static IndexedStep[] CollectSteps(Box box, double frameX, double frameY, HitFrame? clips, TransformInputs frame, bool bounded)
    {
        var steps = new List<PaintStep<HitState>>();
        StackingOrder.Collect(
            box,
            ContentState(box, frameX, frameY, clips, frame),
            frame.StyleOf,
            (b, state) => EnterChildren(b, state, frame),
            steps);
        var indexed = new IndexedStep[steps.Count];
        for (var i = 0; i < steps.Count; i++)
        {
            var (kind, stepBox, received) = steps[i];
            var state = Escape(stepBox, received);
            indexed[i] = new IndexedStep(kind, stepBox, state,
                bounded && kind is PaintStepKind.OwnContent ? OwnContentBounds(stepBox, state.OriginX + stepBox.Frame.X, state.OriginY + stepBox.Frame.Y) : null);
        }

        return indexed;
    }

    // The border box and text fragments FindOwnContentHit tests.
    private static Rect OwnContentBounds(Box box, double frameX, double frameY)
    {
        var bounds = new Rect(frameX, frameY, box.Frame.Width, box.Frame.Height);
        if (box is TextBox text)
        {
            foreach (var frag in text.Fragments)
            {
                if (frag.Width > 0)
                {
                    bounds = Union(bounds, new Rect(frameX + frag.X, frameY + frag.Y, frag.Width, frag.Height));
                }
            }
        }

        return bounds;
    }

    /// <summary>
    /// Tests the paint steps of a stacking context from the topmost down
    /// (CSS 2.2 Appendix E), then the context box itself, so the box that
    /// painted the pixel under the point wins. <paramref name="query"/> holds
    /// the point in the coordinate space the context's parent paints in, and
    /// <paramref name="clips"/> the overflow clips that apply to the box there.
    /// </summary>
    private static PointerHit? HitStackingContext(Box box, HitQuery query, double originX, double originY, HitFrame? clips)
    {
        double frameX, frameY;
        if (box.FixedToViewport)
        {
            // Mirror the painter: a viewport-fixed box sits at its layout
            // offset from the viewport, whatever scrolls or sticks around it.
            var (layoutX, layoutY) = BoxCoordinates.LayoutOrigin(box);
            frameX = query.ViewportX + layoutX;
            frameY = query.ViewportY + layoutY;
        }
        else
        {
            frameX = originX + box.Frame.X;
            frameY = originY + box.Frame.Y;
        }

        // Mirror the painter's sticky shift: the frame
        // is the natural layout position; the painted position adds the
        // store-computed shift, and so must the hit test.
        if (query.StickyShifts is not null && box.Element is { } stickyEl && BoxCoordinates.IsSticky(query.Frame.StyleOf(box)))
        {
            var shift = query.StickyShifts(stickyEl);
            frameX += shift.X;
            frameY += shift.Y;
        }

        // The painter draws this box and its subtree through its transform, so
        // the point is mapped back onto the box's untransformed plane. A
        // transform that collapses the box to a line or point paints no area.
        // A 3D rendering context root contains its descendants as a
        // transformed box does, so only the clips around it apply.
        if (BoxTransform.EstablishesThreeDContext(box, query.Frame))
        {
            return clips is not null && !ClipContains(clips, query.X, query.Y) ? null : HitThreeDContext(box, query, frameX, frameY);
        }

        if (BoxTransform.TryGetMatrix(box, query.Frame, frameX, frameY) is { } transform)
        {
            // A transformed box contains every descendant, so no descendant
            // escapes the clips around it, and inside its plane none apply.
            if ((clips is not null && !ClipContains(clips, query.X, query.Y))
                || !transform.TryUnprojectPoint(query.X, query.Y, out var localX, out var localY))
            {
                return null;
            }

            query = query with { X = localX, Y = localY, Plane = query.Plane is { } outer ? outer.Multiply(transform) : transform };
            clips = null;
        }

        // CSS Masking 1 §5.1: outside its clip path neither the box nor any
        // descendant is hit, so the point falls through to what is behind.
        if (PaintsOwnBox(box)
            && ClipShape.FromStyle(query.Frame.StyleOf(box), box.Element, new Rect(frameX, frameY, box.Frame.Width, box.Frame.Height), box.Margin, box.Border, box.Padding) is { } clipPath
            && !clipPath.Contains(query.X, query.Y))
        {
            return null;
        }

        return HitContents(box, query, frameX, frameY, clips, planes: null);
    }

    /// <summary>
    /// CSS Transforms 2 §6: the painter draws each plane of a 3D rendering
    /// context back to front by depth, so the plane nearest the viewer at the
    /// point wins. Planes are the root and every box that takes part, each
    /// with its matrix accumulated from the root.
    /// </summary>
    private static PointerHit? HitThreeDContext(Box root, HitQuery query, double frameX, double frameY)
    {
        var frame = query.Frame;
        var planes = new List<(Box Box, double FrameX, double FrameY, TransformMatrix Matrix, IReadOnlyList<ThreeDOverflowClip> Clips)>();
        CollectPlanes(root, frameX, frameY, BoxTransform.TryGetMatrix(root, frame, frameX, frameY) ?? TransformMatrix.Identity, [], frame, planes);

        var participants = new HashSet<Box>(ReferenceEqualityComparer.Instance);
        foreach (var plane in planes)
        {
            participants.Add(plane.Box);
        }

        var candidates = new List<(int Plane, double Depth, double X, double Y)>();
        for (var i = 0; i < planes.Count; i++)
        {
            var (box, _, _, matrix, clips) = planes[i];
            if (!matrix.TryUnprojectPoint(query.X, query.Y, out var localX, out var localY)
                || !InsideClips(clips, matrix, localX, localY))
            {
                continue;
            }

            var w = (matrix.M14 * localX) + (matrix.M24 * localY) + matrix.M44;
            var z = (matrix.M13 * localX) + (matrix.M23 * localY) + matrix.M43;
            candidates.Add((i, z / w, localX, localY));
        }

        // Nearest first. Planes within the painter's coplanar tolerance of
        // the nearest keep paint order, so the one painted later wins.
        candidates.Sort(static (a, b) => b.Depth.CompareTo(a.Depth));
        var start = 0;
        while (start < candidates.Count)
        {
            var end = start + 1;
            while (end < candidates.Count && candidates[start].Depth - candidates[end].Depth <= CoplanarDepth)
            {
                end++;
            }

            candidates.Sort(start, end - start, PaintedLaterFirst);
            for (var i = start; i < end; i++)
            {
                var (index, _, localX, localY) = candidates[i];
                var (box, x, y, matrix, _) = planes[index];
                var plane = query.Plane is { } outer ? outer.Multiply(matrix) : matrix;
                var hit = HitContents(box, query with { X = localX, Y = localY, Plane = plane }, x, y, clips: null, participants);
                if (hit is not null && query.AllHits is null)
                {
                    return hit;
                }
            }

            start = end;
        }

        return null;
    }

    /// <summary>
    /// Adds the plane of <paramref name="box"/>, then depth first the planes
    /// of the boxes that take part through it, in the painter's order.
    /// </summary>
    private static void CollectPlanes(Box box, double frameX, double frameY, TransformMatrix matrix, IReadOnlyList<ThreeDOverflowClip> clips,
        TransformInputs frame, List<(Box Box, double FrameX, double FrameY, TransformMatrix Matrix, IReadOnlyList<ThreeDOverflowClip> Clips)> planes)
    {
        planes.Add((box, frameX, frameY, matrix, clips));
        if (!BoxTransform.UsesPreserveThreeD(box, frame))
        {
            return;
        }

        var style = frame.StyleOf(box)!;

        if (ThreeDOverflowClip.Of(box, style, frameX, frameY, matrix) is { } ownClip)
        {
            clips = [.. clips, ownClip];
        }

        var steps = new List<PaintStep<HitState>>();
        StackingOrder.Collect(
            box,
            ContentState(box, frameX, frameY, clips: null, frame),
            frame.StyleOf,
            (b, state) => EnterChildren(b, state, frame),
            steps);
        foreach (var (kind, stepBox, received) in steps)
        {
            if (kind is not PaintStepKind.StackingContext || !ReferenceEquals(BoxTransform.ThreeDContextParent(stepBox, frame), box))
            {
                continue;
            }

            var state = Escape(stepBox, received);
            var stepX = state.OriginX + stepBox.Frame.X;
            var stepY = state.OriginY + stepBox.Frame.Y;
            var own = BoxTransform.TryGetMatrix(stepBox, frame, stepX, stepY);
            CollectPlanes(stepBox, stepX, stepY, own is { } m ? matrix.Multiply(m) : matrix, clips, frame, planes);
        }
    }

    private static bool InsideClips(IReadOnlyList<ThreeDOverflowClip> clips, in TransformMatrix matrix, double x, double y)
    {
        foreach (var clip in clips)
        {
            if (!clip.Contains(matrix, x, y))
            {
                return false;
            }
        }

        return true;
    }

    // Matches the distance under which the painter treats planes as coplanar.
    private const double CoplanarDepth = 0.01;

    private static readonly Comparer<(int Plane, double Depth, double X, double Y)> PaintedLaterFirst =
        Comparer<(int Plane, double Depth, double X, double Y)>.Create(static (a, b) => b.Plane.CompareTo(a.Plane));

    /// <summary>
    /// Tests the paint steps of <paramref name="box"/>'s stacking context
    /// from the topmost down, then its own content. Steps for boxes in
    /// <paramref name="planes"/> paint as separate planes and are skipped.
    /// </summary>
    private static PointerHit? HitContents(Box box, HitQuery query, double frameX, double frameY, HitFrame? clips, HashSet<Box>? planes)
    {
        // A scroll container that is a stacking context paints its bars over its whole subtree.
        if (HitBars(box, query, frameX, frameY, clips) is { } ownBar)
        {
            return ownBar;
        }

        if (box.Children.Count > 0)
        {
            var steps = query.Index is { } index
                ? index.StepsOf(box, frameX, frameY, clips, query.Frame)
                : CollectSteps(box, frameX, frameY, clips, query.Frame, bounded: false);
            for (var i = steps.Length - 1; i >= 0; i--)
            {
                var (kind, stepBox, state, bounds) = steps[i];
                if (planes is not null && kind is PaintStepKind.StackingContext && planes.Contains(stepBox))
                {
                    continue;
                }

                if (kind is PaintStepKind.CollapsedTableBorders)
                {
                    continue;
                }

                PointerHit? hit;
                if (kind is PaintStepKind.OverflowControls)
                {
                    hit = HitBars(stepBox, query, state.OriginX + stepBox.Frame.X, state.OriginY + stepBox.Frame.Y, state.Clips);
                }
                else if (kind is PaintStepKind.StackingContext)
                {
                    hit = HitStackingContext(stepBox, query, state.OriginX, state.OriginY, state.Clips);
                }
                else if ((bounds is { } area && !Contains(area, query.X, query.Y))
                    || (state.Clips is { } clip && !ClipContains(clip, query.X, query.Y)))
                {
                    continue;
                }
                else
                {
                    hit = HitOwnContent(stepBox, query, state.OriginX + stepBox.Frame.X, state.OriginY + stepBox.Frame.Y);
                }

                if (hit is not null && query.AllHits is null)
                {
                    return hit;
                }
            }
        }

        return clips is not null && !ClipContains(clips, query.X, query.Y) ? null : HitOwnContent(box, query, frameX, frameY);
    }

    private static PointerHit.Content? HitOwnContent(Box box, HitQuery query, double frameX, double frameY)
    {
        if (query.Frame.StyleOf(box) is { } style && BoxTransform.HidesBackface(style) && BoxTransform.IsBackFaceHidden(box, query.Frame))
        {
            return null;
        }

        if (ClipRect(box, frameX, frameY, query.Frame) is { } clip && !clip.Contains(query.X, query.Y))
        {
            return null;
        }

        if (FindOwnContentHit(box, query, frameX, frameY) is not { } hit)
        {
            return null;
        }

        query.AllHits?.Add(hit);
        return new PointerHit.Content(hit);
    }

    // The bars of the scroll container box, at frame (frameX, frameY) inside clips, as the painter places them.
    private static PointerHit.Scrollbar? HitBars(Box box, HitQuery query, double frameX, double frameY, HitFrame? clips)
    {
        if (query.Scrollbars is not { } store || query.AllHits is not null || box.Element is not { } element
            || element.ParentNode is Starling.Dom.Document || query.Frame.StyleOf(box) is not { } style || !IsHitTarget(style)
            || !store.TryGet(element, out var scroll) || ScrollbarStyle.ForElement(style) is not { } bars
            || (clips is not null && !ClipContains(clips, query.X, query.Y)))
        {
            return null;
        }

        var (scrollport, _) = OverflowClipShape.Of(box, style, frameX, frameY);
        return BarAt(ScrollbarGeometry.Of(scrollport, scroll, bars), bars, query.X, query.Y,
            new ScrollbarOwner.ScrollContainer(element, query.Plane));
    }

    private static PointerHit.Scrollbar? BarAt(ScrollbarGeometry geometry, ScrollbarStyle style, double x, double y, ScrollbarOwner owner)
    {
        if (geometry.Horizontal is { } horizontal && Contains(horizontal.HitArea, x, y))
        {
            return Part(owner, ScrollbarAxis.Horizontal, horizontal, style.PaintsHorizontalTrack, x, static rect => (rect.X, rect.Width));
        }

        if (geometry.Vertical is { } vertical && Contains(vertical.HitArea, x, y))
        {
            return Part(owner, ScrollbarAxis.Vertical, vertical, style.PaintsVerticalTrack, y, static rect => (rect.Y, rect.Height));
        }

        return null;

        // Along the axis a press hits only what paints there: the thumb, or a painted track.
        static PointerHit.Scrollbar? Part(ScrollbarOwner owner, ScrollbarAxis axis, ScrollbarGeometry.Bar bar, bool trackPaints,
            double along, Func<Rect, (double Start, double Length)> span)
        {
            var (_, trackLength) = span(bar.Track);
            if (bar.Thumb is not { } thumbRect)
            {
                return trackPaints ? new PointerHit.Scrollbar(owner, axis, ScrollbarPart.TrackBefore, along, ThumbTravel: 0) : null;
            }

            var (thumbStart, thumbLength) = span(thumbRect);
            var part = along < thumbStart ? ScrollbarPart.TrackBefore
                : along >= thumbStart + thumbLength ? ScrollbarPart.TrackAfter
                : ScrollbarPart.Thumb;
            return part is ScrollbarPart.Thumb || trackPaints ? new PointerHit.Scrollbar(owner, axis, part, along, trackLength - thumbLength) : null;
        }
    }

    private static Box? FindOwnContentHit(Box box, HitQuery query, double frameX, double frameY)
    {
        var style = query.Frame.StyleOf(box);
        if (!IsHitTarget(style) || (box.Kind is not BoxKind.Text && IsTableColumn(style)))
        {
            return null;
        }

        // Text fragments are positioned in the enclosing block's content area;
        // a TextBox's own Frame may be zero-sized, so test its fragments too.
        if (box is TextBox tb)
        {
            // Include whitespace fragments so a click on the space between two
            // words inside a link still hits the link, and so drag-selection
            // covers the inter-word gaps instead of skipping over them.
            foreach (var frag in tb.Fragments)
            {
                if (frag.Width <= 0)
                {
                    continue;
                }

                var fx = frameX + frag.X;
                var fy = frameY + frag.Y;
                if (query.X >= fx && query.X < fx + frag.Width && query.Y >= fy && query.Y < fy + frag.Height)
                {
                    return box;
                }
            }
        }

        var tolerance = query.Plane is { IsAffineOnPlane: false } ? TransformedHitTolerance : HitTolerance;
        if (style is not null && box.BlockFragments is { } fragments)
        {
            foreach (var fragment in fragments)
            {
                var bounds = fragment.BorderBox.Translate(frameX, frameY);
                if (InOwnBounds(bounds, query.X, query.Y, tolerance, out var ax, out var ay)
                    && ClipShape.ContainsRounded(bounds, CornerRadii.FromBlockFragment(style, fragment), ax, ay))
                {
                    return box;
                }
            }

            return null;
        }

        var border = new Rect(frameX, frameY, box.Frame.Width, box.Frame.Height);
        if (!InOwnBounds(border, query.X, query.Y, tolerance, out var ownX, out var ownY))
        {
            return null;
        }

        if (box.Kind is BoxKind.Inline || style is null)
        {
            return box;
        }

        // CSS Backgrounds 3 §5.3: the area outside the rounded border edge
        // does not take pointer events for the box.
        return ClipShape.ContainsRounded(border, CornerRadii.FromStyle(style, border.Width, border.Height), ownX, ownY) ? box : null;
    }

    // The boxes the painter clips with their clip path.
    private static bool PaintsOwnBox(Box box)
        => box.Kind is BoxKind.BlockContainer
           || (box.Kind is BoxKind.Inline or BoxKind.Replaced && box.Frame.Width > 0 && box.Frame.Height > 0);

    /// <summary>
    /// Where a box's children are tested: the origin of its content box, and
    /// the overflow clips that apply to them. Both are in the coordinate space
    /// of the current stacking context.
    /// </summary>
    internal readonly record struct HitState(double OriginX, double OriginY, HitFrame? Clips);

    /// <summary>
    /// The overflow clip of an ancestor, intersected with the clips that apply
    /// to that ancestor, and the scroll offset it subtracts from its content.
    /// <see cref="Parent"/> is the chain that applies to <see cref="Box"/>.
    /// </summary>
    /// <see cref="Border"/> rounded by <see cref="Radii"/> is the box's own clip.
    internal sealed record HitFrame(Box? Box, Rect Clip, Rect Border, CornerRadii Radii, double ScrollX, double ScrollY, HitFrame? Parent)
    {
        public ClipShape? FragmentClip { get; init; }
    }

    /// <summary>True when the point is inside every clip of the chain,
    /// including their rounded corners (CSS Overflow 3 §2.4).</summary>
    private static bool ClipContains(HitFrame frame, double x, double y)
    {
        if (!Contains(frame.Clip, x, y))
        {
            return false;
        }

        for (var f = frame; f is not null; f = f.Parent)
        {
            if (f.FragmentClip is { } shape ? !shape.Contains(x, y)
                : !f.Radii.IsZero && !ClipShape.ContainsRounded(f.Border, f.Radii, x, y))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// <paramref name="state"/> without the clips of the ancestors that
    /// <paramref name="box"/> escapes (<see cref="BoxCoordinates.Escapes"/>),
    /// and its origin without their scroll offsets.
    /// </summary>
    private static HitState Escape(Box box, HitState state)
    {
        var (x, y, frame) = state;
        while (frame?.Box is { } ancestor && (box.FixedToViewport || BoxCoordinates.Escapes(box, ancestor)))
        {
            x += frame.ScrollX;
            y += frame.ScrollY;
            frame = frame.Parent;
        }

        return new HitState(x, y, frame);
    }

    private static HitState EnterChildren(Box box, HitState received, TransformInputs frame)
    {
        var state = Escape(box, received);
        var x = state.OriginX + box.Frame.X;
        var y = state.OriginY + box.Frame.Y;
        var clips = state.Clips;
        if (ClipRect(box, x, y, frame) is { } shape)
        {
            var bounds = shape.BoundingBox;
            var clip = clips is null ? bounds : Intersect(clips.Clip, bounds);
            clips = new HitFrame(null, clip, bounds, CornerRadii.None, 0, 0, clips) { FragmentClip = shape };
        }

        return ContentState(box, x, y, clips, frame);
    }

    private static ClipShape? ClipRect(Box box, double x, double y, TransformInputs frame)
        => box.Kind is not BoxKind.AnonymousBlock && frame.StyleOf(box) is { } style && style.Get(PropertyId.Clip) is CssFunctionValue
            ? ClipShape.FromStyle(style, box.Element, new Rect(x, y, box.Frame.Width, box.Frame.Height), box.Margin, box.Border, box.Padding)
            : null;

    /// <summary>
    /// The state for a box's content area. `overflow` other than `visible`
    /// clips descendants to the border box, as the painter's clip does, and
    /// `overflow: scroll | auto` containers translate their children by
    /// (-X, -Y) at paint time, so the children stay clickable where they paint.
    /// The clip is the shape <see cref="OverflowClipShape"/> gives, as painted.
    /// </summary>
    private static HitState ContentState(Box box, double frameX, double frameY, HitFrame? clips, TransformInputs frame)
    {
        var contentX = frameX + box.Border.Left + box.Padding.Left;
        var contentY = frameY + box.Border.Top + box.Padding.Top;
        if (box.Kind is BoxKind.AnonymousBlock || frame.StyleOf(box) is not { } style || !BoxCoordinates.ClipsContents(box, style))
        {
            return new HitState(contentX, contentY, clips);
        }

        var (border, radii) = OverflowClipShape.Of(box, style, frameX, frameY);
        var clip = clips is not null ? Intersect(clips.Clip, border) : border;
        var (scrollX, scrollY) = frame.ScrollOffsets is { } scrollOffsets && box.Element is { } el && BoxCoordinates.ScrollsContents(box, style)
            ? scrollOffsets(el)
            : (0, 0);
        var fragmentClip = OverflowClipShape.ForFragments(box, style, frameX, frameY);
        return new HitState(contentX - scrollX, contentY - scrollY, new HitFrame(box, clip, border, radii, scrollX, scrollY, clips) { FragmentClip = fragmentClip });
    }

    /// <summary>
    /// Whether the box itself can be the target of a pointer event. CSS 2.2
    /// §11.2 `visibility: hidden | collapse` and CSS UI 4 `pointer-events:
    /// none` exclude only this box: both are inherited, so a descendant that
    /// sets `visible` or `auto` is still a target.
    /// </summary>
    private static bool IsHitTarget(ComputedStyle? style)
        => style is null
           || ((style.Get(PropertyId.Visibility) is not CssKeyword visibility
                || visibility.Name.Equals("visible", StringComparison.OrdinalIgnoreCase))
               && !(style.Get(PropertyId.PointerEvents) is CssKeyword pointerEvents
                    && pointerEvents.Name.Equals("none", StringComparison.OrdinalIgnoreCase)));

    // Columns and column groups have a grid area for script geometry, but
    // their area belongs to the cells, rows and table drawn over it.
    private static bool IsTableColumn(ComputedStyle? style)
        => style?.Get(PropertyId.Display) is CssKeyword { Name: "table-column" or "table-column-group" };

    private static bool Contains(Rect rect, double x, double y)
        => x >= rect.X && x < rect.Right && y >= rect.Y && y < rect.Bottom;

    // A transformed point lands within floating-point error of a border's start edge.
    private const double HitTolerance = 1e-7;

    // Transformed quads hit within one pixel of the start edges, as the rasterizer snaps them.
    private const double TransformedHitTolerance = 1.5;

    private static bool InOwnBounds(Rect rect, double x, double y, double tolerance, out double clampedX, out double clampedY)
    {
        clampedX = Math.Max(x, rect.X);
        clampedY = Math.Max(y, rect.Y);
        return x >= rect.X - tolerance && x < rect.Right && y >= rect.Y - tolerance && y < rect.Bottom;
    }

    internal static Rect Intersect(Rect a, Rect b)
    {
        var x = Math.Max(a.X, b.X);
        var y = Math.Max(a.Y, b.Y);
        return new Rect(x, y, Math.Max(0, Math.Min(a.Right, b.Right) - x), Math.Max(0, Math.Min(a.Bottom, b.Bottom) - y));
    }

    /// <summary>Where an element's first box paints, by the rules of the hit test, in document coordinates.</summary>
    /// <param name="BorderBox">The border box, as the bounding box of its transformed corners. An inline box with no
    /// area of its own uses the bounds of its text.</param>
    /// <param name="Visible">The part of <see cref="BorderBox"/> that ancestor overflow clips leave. It can be empty.</param>
    /// <param name="Border">The box's border widths.</param>
    /// <param name="Padding">The box's padding widths.</param>
    /// <param name="ScrollContainers">The scroll containers that hold the box, innermost first.</param>
    /// <param name="FixedToViewport">True when the box or an ancestor is <c>position: fixed</c>.</param>
    public sealed record Placement(Rect BorderBox, Rect Visible, Edges Border, Edges Padding, IReadOnlyList<DomElement> ScrollContainers,
        bool FixedToViewport);

    /// <summary>
    /// Locates the first box of <paramref name="element"/>, or returns null when the element has none. Scroll
    /// offsets, sticky shifts, fixed positioning, transforms and <paramref name="styleOf"/> apply as they do for
    /// <see cref="HitTest(BlockBox, double, double, double, double, Func{DomElement, ValueTuple{double, double}}?,
    /// Func{DomElement, ValueTuple{double, double}}?, Func{Box, ComputedStyle?}, HitIndex?)"/>. Clips apply before transforms,
    /// as rectangles.
    /// </summary>
    public static Placement? Locate(BlockBox root, DomElement element, double viewportX, double viewportY,
        Func<DomElement, (double X, double Y)>? scrollOffsets, Func<DomElement, (double X, double Y)>? stickyShifts,
        Func<Box, ComputedStyle?> styleOf)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(styleOf);
        var chain = new List<Box>();
        if (!FindChain(root, element, chain))
        {
            return null;
        }

        var frame = new TransformInputs(styleOf, scrollOffsets);
        var originX = 0d;
        var originY = 0d;
        HitFrame? clips = null;
        var fixedToViewport = false;

        // Each transform with the clips around it, outermost first. Inside a transformed box no outer clip applies.
        var levels = new List<(TransformMatrix Matrix, HitFrame? Outer)>();
        var target = chain[^1];
        var border = Rect.Empty;
        for (var i = 0; i < chain.Count; i++)
        {
            var box = chain[i];
            double frameX, frameY;
            if (box.FixedToViewport)
            {
                var (layoutX, layoutY) = BoxCoordinates.LayoutOrigin(box);
                frameX = viewportX + layoutX;
                frameY = viewportY + layoutY;
                fixedToViewport = true;
            }
            else
            {
                frameX = originX + box.Frame.X;
                frameY = originY + box.Frame.Y;
            }

            if (stickyShifts is not null && box.Element is { } stickyEl && BoxCoordinates.IsSticky(styleOf(box)))
            {
                var shift = stickyShifts(stickyEl);
                frameX += shift.X;
                frameY += shift.Y;
            }

            if (BoxTransform.TryGetMatrix(box, frame, frameX, frameY) is { } transform)
            {
                levels.Add((transform, clips));
                clips = null;
            }

            if (ReferenceEquals(box, target))
            {
                border = new Rect(frameX, frameY, box.Frame.Width, box.Frame.Height);
                if (border.Width <= 0 || border.Height <= 0)
                {
                    var content = ContentState(box, frameX, frameY, clips: null, frame);
                    border = TextBounds(box, content.OriginX, content.OriginY, frame) ?? border;
                }

                break;
            }

            var next = Escape(chain[i + 1], ContentState(box, frameX, frameY, clips, frame));
            originX = next.OriginX;
            originY = next.OriginY;
            clips = next.Clips;
        }

        var scrollContainers = new List<DomElement>();
        AddScrollContainers(clips, scrollContainers);
        var visible = clips is { } inner ? Intersect(inner.Clip, border) : border;
        for (var i = levels.Count - 1; i >= 0; i--)
        {
            var (matrix, outer) = levels[i];
            border = Bounds(matrix, border);
            visible = Bounds(matrix, visible);
            if (outer is not null)
            {
                visible = Intersect(outer.Clip, visible);
            }

            AddScrollContainers(outer, scrollContainers);
        }

        return new Placement(border, visible, target.Border, target.Padding, scrollContainers, fixedToViewport);

        void AddScrollContainers(HitFrame? from, List<DomElement> into)
        {
            for (var clip = from; clip is not null; clip = clip.Parent)
            {
                if (clip.Box?.Element is { } scroller && styleOf(clip.Box) is { } style && BoxCoordinates.ScrollsOverflow(style))
                {
                    into.Add(scroller);
                }
            }
        }
    }

    // The boxes from the root down to the first box of element.
    private static bool FindChain(Box box, DomElement element, List<Box> chain)
    {
        chain.Add(box);
        if (ReferenceEquals(box.Element, element))
        {
            return true;
        }

        foreach (var child in box.Children)
        {
            if (FindChain(child, element, chain))
            {
                return true;
            }
        }

        chain.RemoveAt(chain.Count - 1);
        return false;
    }

    /// <summary>The union of the text fragments and sized boxes under <paramref name="box"/>, whose frame starts at
    /// (<paramref name="frameX"/>, <paramref name="frameY"/>), before scroll offsets and transforms. Null when
    /// nothing under the box has area.</summary>
    internal static Rect? ContentBounds(Box box, double frameX, double frameY)
        => TextBounds(box, frameX + box.Border.Left + box.Padding.Left, frameY + box.Border.Top + box.Padding.Top,
            TransformInputs.LayoutStyles);

    // The bounds of the text fragments under an inline box whose children are measured from (originX, originY).
    private static Rect? TextBounds(Box box, double originX, double originY, TransformInputs frame)
    {
        Rect? bounds = null;
        foreach (var child in box.Children)
        {
            var frameX = originX + child.Frame.X;
            var frameY = originY + child.Frame.Y;
            Rect? part = null;
            if (child is TextBox text)
            {
                foreach (var fragment in text.Fragments)
                {
                    if (fragment.Width > 0)
                    {
                        part = Union(part, new Rect(frameX + fragment.X, frameY + fragment.Y, fragment.Width, fragment.Height));
                    }
                }
            }
            else if (child.Frame.Width > 0 && child.Frame.Height > 0)
            {
                part = new Rect(frameX, frameY, child.Frame.Width, child.Frame.Height);
            }
            else
            {
                var content = ContentState(child, frameX, frameY, clips: null, frame);
                part = TextBounds(child, content.OriginX, content.OriginY, frame);
            }

            if (part is { } found)
            {
                bounds = Union(bounds, found);
            }
        }

        return bounds;
    }

    private static Rect Union(Rect? a, Rect b)
    {
        if (a is not { } r)
        {
            return b;
        }

        var x = Math.Min(r.X, b.X);
        var y = Math.Min(r.Y, b.Y);
        return new Rect(x, y, Math.Max(r.Right, b.Right) - x, Math.Max(r.Bottom, b.Bottom) - y);
    }

    // The bounding box of the rectangle's projected corners.
    private static Rect Bounds(TransformMatrix m, Rect rect)
    {
        var left = double.PositiveInfinity;
        var top = double.PositiveInfinity;
        var right = double.NegativeInfinity;
        var bottom = double.NegativeInfinity;
        Span<(double X, double Y)> corners = [(rect.X, rect.Y), (rect.Right, rect.Y), (rect.X, rect.Bottom), (rect.Right, rect.Bottom)];
        foreach (var (x, y) in corners)
        {
            var (px, py, w) = m.ProjectPoint(x, y);
            if (w <= 0)
            {
                continue;
            }

            left = Math.Min(left, px);
            top = Math.Min(top, py);
            right = Math.Max(right, px);
            bottom = Math.Max(bottom, py);
        }

        return right >= left && bottom >= top ? new Rect(left, top, right - left, bottom - top) : Rect.Empty;
    }
    /// <summary>
    /// Walks a box's ancestors looking for an enclosing <c>&lt;a&gt;</c>. The
    /// inline formatter flattens span/anchor wrappers for layout but preserves
    /// the parent chain, so the anchor element (and its href) is recoverable
    /// without re-walking the DOM. Returning the element keeps it usable for
    /// the <c>:hover</c> re-cascade via the style engine.
    /// </summary>
    public static DomElement? FindLinkAnchor(Box box)
    {
        ArgumentNullException.ThrowIfNull(box);
        for (var node = (Box?)box; node is not null; node = node.Parent)
        {
            if (node is InlineBox ib && ib.Element is DomElement { LocalName: "a" } a)
            {
                return a;
            }

            if (node.Element is DomElement { LocalName: "a" } el)
            {
                return el;
            }
        }
        return null;
    }

    /// <summary>
    /// Resolves the CSS <c>cursor</c> for <paramref name="hit"/>.
    /// Walks the box tree from the hit upward picking the first computed
    /// <c>cursor</c> that isn't <c>auto</c>; if every ancestor is <c>auto</c>
    /// (the default), falls back to HTML-semantic defaults:
    /// <list type="bullet">
    /// <item><c>&lt;a href&gt;</c> → <see cref="PageCursor.Pointer"/></item>
    /// <item>a form control decides for its content: a button's label → <see cref="PageCursor.Default"/></item>
    /// <item>other text content (a <c>TextBox</c> hit) → <see cref="PageCursor.Text"/></item>
    /// <item>everything else → <see cref="PageCursor.Default"/></item>
    /// </list>
    /// An image cursor resolves to its fallback keyword, and an unknown keyword counts as <c>auto</c>.
    /// </summary>
    public static PageCursor ResolveCursor(HitResult hit)
    {
        if (hit.Box is null)
        {
            return PageCursor.Default;
        }

        // 1) Author-supplied cursor wins. Walk up the box chain (which also
        //    follows the DOM ancestor chain for non-anonymous boxes) and stop
        //    on the first non-auto keyword.
        for (var node = (Box?)hit.Box; node is not null; node = node.Parent)
        {
            if (CursorOf(node.Style?.Get(PropertyId.Cursor)) is { } cursor)
            {
                return cursor;
            }
        }

        // 2) Element-semantic defaults. A link is a pointer, and a form control
        //    decides for its own content, so a button's label keeps the arrow.
        //    Other text is the I-beam.
        if (hit.LinkAnchor is not null)
        {
            return PageCursor.Pointer;
        }

        // A text box has no element of its own, so the walk starts at the nearest box that has one.
        var owner = hit.Box;
        while (owner.Element is null && owner.Parent is { } parent)
        {
            owner = parent;
        }

        for (var n = (DomNode?)owner.Element; n is not null; n = n.ParentNode)
        {
            if (n is not DomElement el)
            {
                continue;
            }

            switch (el.LocalName)
            {
                case "a":
                    if (!string.IsNullOrEmpty(el.GetAttribute("href")))
                    {
                        return PageCursor.Pointer;
                    }

                    break;
                case "button":
                case "select":
                case "option":
                    return PageCursor.Default;
                case "input":
                    var type = (el.GetAttribute("type") ?? "text").ToLowerInvariant();
                    return type is "text" or "search" or "email" or "url" or "tel"
                            or "password" or "number"
                        ? PageCursor.Text
                        : PageCursor.Default;
                case "textarea":
                    return PageCursor.Text;
            }
        }

        return hit.Box is TextBox ? PageCursor.Text : PageCursor.Default;
    }

    // Null for auto and for a keyword Starling does not know. Starling loads no cursor images, so an image list
    // resolves to the keyword that ends it.
    private static PageCursor? CursorOf(CssValue? value) => value switch
    {
        CssKeyword keyword => s_cursors.TryGetValue(keyword.Name, out var cursor) ? cursor : null,
        CssValueList { Values: [.., var last] } => CursorOf(last),
        _ => null,
    };

    private static readonly FrozenDictionary<string, PageCursor> s_cursors = new Dictionary<string, PageCursor>
    {
        ["default"] = PageCursor.Default,
        ["none"] = PageCursor.None,
        ["context-menu"] = PageCursor.ContextMenu,
        ["help"] = PageCursor.Help,
        ["pointer"] = PageCursor.Pointer,
        ["progress"] = PageCursor.Progress,
        ["wait"] = PageCursor.Wait,
        ["cell"] = PageCursor.Cell,
        ["crosshair"] = PageCursor.Crosshair,
        ["text"] = PageCursor.Text,
        ["vertical-text"] = PageCursor.VerticalText,
        ["alias"] = PageCursor.Alias,
        ["copy"] = PageCursor.Copy,
        ["move"] = PageCursor.Move,
        ["no-drop"] = PageCursor.NoDrop,
        ["not-allowed"] = PageCursor.NotAllowed,
        ["grab"] = PageCursor.Grab,
        ["grabbing"] = PageCursor.Grabbing,
        ["all-scroll"] = PageCursor.AllScroll,
        ["col-resize"] = PageCursor.ColResize,
        ["row-resize"] = PageCursor.RowResize,
        ["n-resize"] = PageCursor.NResize,
        ["e-resize"] = PageCursor.EResize,
        ["s-resize"] = PageCursor.SResize,
        ["w-resize"] = PageCursor.WResize,
        ["ne-resize"] = PageCursor.NeResize,
        ["nw-resize"] = PageCursor.NwResize,
        ["se-resize"] = PageCursor.SeResize,
        ["sw-resize"] = PageCursor.SwResize,
        ["ew-resize"] = PageCursor.EwResize,
        ["ns-resize"] = PageCursor.NsResize,
        ["nesw-resize"] = PageCursor.NeswResize,
        ["nwse-resize"] = PageCursor.NwseResize,
        ["zoom-in"] = PageCursor.ZoomIn,
        ["zoom-out"] = PageCursor.ZoomOut,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Collects every non-blank text fragment in the tree with its absolute
    /// document-space rectangle, in document order. Used both for the Cmd-F
    /// find index and for drag-to-select hit-testing.
    /// </summary>
    public static List<PlacedFragment> CollectFragments(BlockBox root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var list = new List<PlacedFragment>();
        Collect(root, originX: 0, originY: 0, list);
        return list;
    }

    private static void Collect(Box box, double originX, double originY, List<PlacedFragment> sink)
    {
        var frameX = originX + box.Frame.X;
        var frameY = originY + box.Frame.Y;

        if (box is TextBox tb)
        {
            // Emit whitespace fragments too so selection painting covers the
            // gaps between words; the caller filters them out where empty text
            // would be wrong (copied-text join, find index).
            foreach (var frag in tb.Fragments)
            {
                if (frag.Width <= 0)
                {
                    continue;
                }

                sink.Add(new PlacedFragment(
                    frameX + frag.X, frameY + frag.Y, frag.Width, frag.Height, frag.Text, frag.Shaped));
            }
            return;
        }

        var contentX = frameX + box.Border.Left + box.Padding.Left;
        var contentY = frameY + box.Border.Top + box.Padding.Top;
        foreach (var child in box.Children)
        {
            Collect(child, contentX, contentY, sink);
        }
    }
}
